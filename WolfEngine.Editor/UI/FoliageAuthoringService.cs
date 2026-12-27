using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Edits a terrain's placed foliage, which lives in its terrain asset per tile (<see cref="TerrainAsset.Foliage"/>):
/// brush strokes, following sculpted ground, snapping to the surface and removing a tile's foliage. Every edit records
/// the cells it changed, on whichever tiles they are, as one undo step, and marks those tiles' <c>.foliage</c> files to
/// be saved. See docs/foliage.md.
/// </summary>
internal sealed class FoliageAuthoringService
{
	private readonly TerrainFoliageAssetService _assets;
	private readonly IEditorUndoRedoService _history;
	private readonly IEditorInteractionState _interactionState;
	/// <summary>How far off its surface an instance may be before <see cref="SnapToTerrain"/> moves it.</summary>
	internal const float SnapToleranceMeters = 0.01f;

	private Stroke? _stroke;
	private FoliageInstanceEdit? _instanceEdit;

	public FoliageAuthoringService(
		TerrainFoliageAssetService assets,
		IEditorUndoRedoService history,
		IEditorInteractionState interactionState)
	{
		_assets = assets;
		_history = history;
		_interactionState = interactionState;
	}

	internal bool IsStrokeOn(EditorScene scene, Entity entity) => _stroke?.Scene == scene && _stroke.Entity == entity;

	/// <summary>The terrain asset the current stroke paints, whose foliage it changes.</summary>
	internal Guid? TerrainAssetId => _stroke?.TerrainAssetId;

	internal int InstanceCount => _stroke?.Foliage.InstanceCount ?? 0;

	internal bool BeginStroke(
		EditorScene scene,
		Entity entity,
		FoliageBrushSettings settings,
		IReadOnlyList<FoliagePaletteEntry> palette,
		int? seed = null)
	{
		FinishOpenEdits();
		settings.Validate();

		if (TryGetEditableFoliage(scene, entity, out var target) == false)
		{
			return false;
		}

		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(entity);
		var surface = TerrainRuntimeRegistry.GetOrCreateRuntime(scene.World, entity);
		if (surface.EnsureSampling(terrain) == false) return false;

		_stroke = new Stroke(
			scene,
			entity,
			target.TerrainAssetId,
			target.Terrain.Foliage,
			target.Layout,
			surface,
			settings with { },
			palette.ToArray(),
			seed.HasValue ? new Random(seed.Value) : new Random());

		return true;
	}

	internal FoliageStampResult AppendStamp(Vector2 localPosition, TerrainBrushModifierState modifiers)
	{
		var stroke = _stroke;
		if (stroke is null ||
		    float.IsFinite(localPosition.X) == false ||
		    float.IsFinite(localPosition.Y) == false)
		{
			return default;
		}

		var world = stroke.Scene.World;
		if (world.IsAlive(stroke.Entity) == false || world.HasComponent<TerrainComponent>(stroke.Entity) == false)
		{
			EndStroke();
			return default;
		}

		ref var terrain = ref world.GetComponent<TerrainComponent>(stroke.Entity);
		if (terrain.TerrainAsset.NodeId != stroke.TerrainAssetId ||
		    stroke.Surface.TrySampleLocalSurface(localPosition.X, localPosition.Y, out _, out _) == false)
		{
			return default;
		}

		var brush = new FoliageBrush(stroke.Foliage, stroke.Layout, stroke.Settings, stroke.Palette, stroke.Random);
		var result = modifiers.Invert ? brush.Erase(localPosition) : brush.Paint(localPosition, stroke.Surface);
		return ApplyBrush(stroke, brush, result);
	}

	internal int PlantRow(EditorScene scene, Entity entity, AssetRef<FoliageType> type, IReadOnlyList<PenPlant> plants)
	{
		if (!BeginStroke(scene, entity, new FoliageBrushSettings(), [new FoliagePaletteEntry(type)]))
			throw new InvalidOperationException("This terrain cannot store foliage.");
		try
		{
			var stroke = _stroke!;
			var brush = new FoliageBrush(stroke.Foliage, stroke.Layout, stroke.Settings, stroke.Palette, stroke.Random);
			var count = brush.PlantRow(plants, stroke.Surface);
			if (count == 0) throw new InvalidOperationException("No valid planting positions on this terrain.");
			ApplyBrush(stroke, brush, new FoliageStampResult(count, 0));
			return count;
		}
		finally { EndStroke(); }
	}

	private static FoliageStampResult ApplyBrush(Stroke stroke, FoliageBrush brush, FoliageStampResult result)
	{
		if (brush.Cells.Count == 0) return result;

		if (brush.AddedTypes.Count > 0)
		{
			stroke.BeforeTypes ??= stroke.Foliage.Types.ToArray();
			foreach (var type in brush.AddedTypes)
			{
				stroke.Foliage.AddType(type);
			}
		}

		foreach (var (key, instances) in brush.Cells)
		{
			if (stroke.BeforeCells.ContainsKey(key) == false)
			{
				stroke.BeforeCells.Add(key, stroke.Foliage.GetCell(key));
			}

			stroke.Foliage.ReplaceCell(key, instances);
		}

		stroke.Foliage.MarkChanged();
		var tiles = brush.Cells.Keys
			.Select(key => key.Tile)
			.Distinct()
			.Order(Comparer<TerrainTileCoordinate>.Create(TerrainTileCoordinate.CompareRowMajor))
			.ToArray();

		return result with { Tiles = tiles };
	}

	internal bool EndStroke()
	{
		var stroke = _stroke;
		_stroke = null;
		if (stroke is null || stroke.BeforeCells.Count == 0) return false;

		var edit = CreateEdit(
			"Foliage Stroke",
			stroke.Foliage,
			stroke.TerrainAssetId,
			stroke.BeforeCells,
			stroke.BeforeTypes);
		_history.BeginCapture(edit.Description);
		_history.CommitCapture(edit);
		_assets.MarkDirty(stroke.TerrainAssetId, edit.Tiles, header: stroke.BeforeTypes is not null);
		_interactionState.MarkSceneDirty();

		return true;
	}

	/// <summary>
	/// Moves the placed foliage over a sculpt stroke's heightmap edits, on every tile it changed, up or down by as much as
	/// the surface under each instance moved, so it stays on the ground and keeps any height it was deliberately set at.
	/// Each instance is visited once, whichever tiles' edits cover it, so one on a shared edge moves once; its height
	/// change is read from an edited tile that contains it, and both tiles of an edge store the same samples. Called by
	/// the terrain stroke, which commits the returned edit together with its own so one undo reverts both.
	/// </summary>
	/// <returns>The foliage edit, or null when no instance moved.</returns>
	internal IEditorUndoRedoEntry? FollowHeightmapEdit(EditorScene scene, Entity entity, IReadOnlyList<TerrainHeightmapTileEdit> edits)
	{
		ArgumentNullException.ThrowIfNull(edits);

		if (edits.Count == 0 ||
		    TryGetEditableFoliage(scene, entity, out var target) == false ||
		    target.Terrain.Foliage.Tiles.Count == 0)
		{
			return null;
		}

		var layout = target.Layout;
		var tileSize = layout.TileSizeMeters;
		var regions = new Dictionary<TerrainTileCoordinate, EditedTileHeights>();
		var unionMin = new Vector2(float.MaxValue);
		var unionMax = new Vector2(float.MinValue);
		foreach (var edit in edits)
		{
			if (edit.Region.IsEmpty ||
			    TryGetHeightTop(edit.Before, out var beforeTop) == false ||
			    TryGetHeightTop(edit.After, out var afterTop) == false ||
			    beforeTop.Width != afterTop.Width ||
			    beforeTop.Height != afterTop.Height)
			{
				continue;
			}

			// A heightmap pixel moves the surface up to one pixel past it, so widen the region by one.
			var region = edit.Region;
			var pixelSize = new Vector2(
				tileSize.X / Math.Max(beforeTop.Width - 1, 1),
				tileSize.Y / Math.Max(beforeTop.Height - 1, 1));
			var tileCorner = layout.GetTileMinCorner(edit.Tile);
			var regionMin = tileCorner + (new Vector2(region.X - 1, region.Y - 1) * pixelSize);
			var regionMax = tileCorner + (new Vector2(region.X + region.Width, region.Y + region.Height) * pixelSize);
			regions[edit.Tile] = new EditedTileHeights(beforeTop, afterTop, regionMin, regionMax, layout.GetTileCenter(edit.Tile));
			unionMin = Vector2.Min(unionMin, regionMin);
			unionMax = Vector2.Max(unionMax, regionMax);
		}

		if (regions.Count == 0) return null;

		var foliage = target.Terrain.Foliage;
		var heightScale = target.HeightScale;
		var beforeCells = new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>();
		var instances = new List<FoliageInstance>();
		Span<TerrainTileCoordinate> candidates = stackalloc TerrainTileCoordinate[4];
		foreach (var (key, cell) in foliage.GetCellsInRegion(layout, unionMin, unionMax).ToArray())
		{
			instances.Clear();
			var changed = false;
			for (var i = 0; i < cell.InstanceCount; i++)
			{
				var instance = cell.GetInstance(i);
				var position = instance.Position;
				var horizontal = new Vector2(position.X, position.Z);
				if (TryFindEditedTile(regions, layout, key.Tile, horizontal, candidates, out var heights))
				{
					var offset = horizontal - heights.TileCenter;
					var beforeHeight = SampleNormalizedHeight(heights.Before, tileSize, offset.X, offset.Y);
					var afterHeight = SampleNormalizedHeight(heights.After, tileSize, offset.X, offset.Y);
					var height = position.Y + ((afterHeight - beforeHeight) * heightScale);
					if (float.IsFinite(height) &&
					    height != position.Y)
					{
						instance = instance with { Position = position with { Y = height } };
						changed = true;
					}
				}

				instances.Add(instance);
			}

			if (changed == false) continue;

			beforeCells.Add(key, cell);
			foliage.ReplaceCell(key, instances);
		}

		if (beforeCells.Count == 0) return null;

		foliage.MarkChanged();
		var foliageEdit = CreateEdit("Foliage Stroke", foliage, target.TerrainAssetId, beforeCells, null);
		_assets.MarkDirty(target.TerrainAssetId, foliageEdit.Tiles, header: false);

		return foliageEdit;
	}

	/// <summary>
	/// The edited tile whose heights an instance stands on: a tile containing it whose edit region covers it, or, for an
	/// instance stored past the grid's edge, the tile storing it when its region does.
	/// </summary>
	private static bool TryFindEditedTile(
		Dictionary<TerrainTileCoordinate, EditedTileHeights> regions,
		TerrainTileLayout layout,
		TerrainTileCoordinate storingTile,
		Vector2 position,
		Span<TerrainTileCoordinate> candidates,
		out EditedTileHeights heights)
	{
		var count = layout.GetTileCandidatesAt(position, candidates);
		for (var i = 0; i < count; i++)
		{
			if (regions.TryGetValue(candidates[i], out heights) &&
			    heights.Contains(position))
			{
				return true;
			}
		}

		return regions.TryGetValue(storingTile, out heights) && heights.Contains(position);
	}

	/// <summary>
	/// Puts every placed foliage instance of the terrain, on every tile, on its surface, for foliage placed before the
	/// terrain was shaped or whose heightmap was replaced. Undoable.
	/// </summary>
	/// <returns>How many instances moved.</returns>
	internal int SnapToTerrain(EditorScene scene, Entity entity)
	{
		FinishOpenEdits();

		if (TryGetEditableFoliage(scene, entity, out var target) == false)
		{
			return 0;
		}

		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(entity);
		var surface = TerrainRuntimeRegistry.GetOrCreateRuntime(scene.World, entity);
		if (surface.EnsureSampling(terrain) == false) return 0;

		var foliage = target.Terrain.Foliage;
		var moved = 0;
		var beforeCells = new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>();
		foreach (var tile in foliage.Tiles.ToArray())
		{
			var tileCells = MoveInstances(
				foliage,
				target.Layout,
				tile.Coordinate,
				new Vector2(float.MinValue),
				new Vector2(float.MaxValue),
				position =>
				{
					if (surface.TrySampleLocalSurface(position.X, position.Z, out var surfacePoint, out _) == false)
					{
						return position.Y;
					}

					// Packed heights are quantised across their cell, so an instance already on the surface reads back a little off.
					if (MathF.Abs(surfacePoint.Y - position.Y) <= SnapToleranceMeters)
					{
						return position.Y;
					}

					moved++;

					return surfacePoint.Y;
				});
			foreach (var (key, cell) in tileCells)
			{
				beforeCells.Add(key, cell);
			}
		}

		if (beforeCells.Count == 0) return 0;

		var edit = CreateEdit("Snap Foliage To Terrain", foliage, target.TerrainAssetId, beforeCells, null);
		_history.BeginCapture(edit.Description);
		_history.CommitCapture(edit);
		_assets.MarkDirty(target.TerrainAssetId, edit.Tiles, header: false);
		_interactionState.MarkSceneDirty();

		return moved;
	}

	/// <summary>
	/// Removes one tile's placed foliage, as deleting the tile does, and returns the edit for the caller to commit with
	/// the tile's removal so one undo puts both back. Saving deletes the tile's <c>.foliage</c> file.
	/// </summary>
	/// <returns>The foliage edit, or null when the tile has no foliage or the terrain cannot be edited.</returns>
	public IEditorUndoRedoEntry? RemoveTileFoliage(Guid terrainAssetId, TerrainTileCoordinate tile)
	{
		FinishOpenEdits();

		if (_assets.CanEdit(terrainAssetId) == false ||
		    AssetDatabase.GetInstance<TerrainAsset>(terrainAssetId) is not { } terrain ||
		    terrain.Foliage.TryGetTile(tile, out var tileFoliage) == false)
		{
			return null;
		}

		var beforeCells = new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>();
		foreach (var cell in tileFoliage.Cells)
		{
			beforeCells.Add(new TerrainFoliageCellKey(tile, cell.X, cell.Z), cell);
		}

		terrain.Foliage.RemoveTile(tile);
		var edit = CreateEdit("Remove Tile Foliage", terrain.Foliage, terrainAssetId, beforeCells, null);
		_assets.MarkDirty(terrainAssetId, edit.Tiles, header: false);

		return edit;
	}

	/// <summary>Whether the selected instance's terrain asset is in a mount that can be written.</summary>
	internal bool CanEdit(FoliageInstanceSelection selection) => selection.SplineOwner == Guid.Empty && _assets.CanEdit(selection.TerrainAssetId);

	/// <summary>
	/// Begins moving, turning or scaling one placed instance, committing any stroke or instance edit still open.
	/// <paramref name="description"/> names the undo step.
	/// </summary>
	/// <returns>Null when the terrain cannot be edited or no longer has the instance.</returns>
	internal FoliageInstanceEdit? BeginInstanceEdit(FoliageInstanceSelection selection, string description)
	{
		ArgumentNullException.ThrowIfNull(selection);

		FinishOpenEdits();

		if (selection.SplineOwner != Guid.Empty || TryGetEditableFoliage(selection.Scene, selection.Terrain, out var target) == false ||
		    selection.TryRefresh(selection.Scene, out var current) == false)
		{
			return null;
		}

		_instanceEdit = new FoliageInstanceEdit(
			description,
			target.TerrainAssetId,
			target.Terrain.Foliage,
			target.Layout,
			current.Id,
			RecordInstanceEdit);

		return _instanceEdit;
	}

	private void RecordInstanceEdit(FoliageInstanceEdit edit)
	{
		var cells = CreateEdit(edit.Description, edit.Foliage, edit.TerrainAssetId, edit.BeforeCells, null);
		var entry = new FoliageInstanceEditUndoRedoEntry(cells, edit.TerrainAssetId, edit.StartId, edit.Id);
		_history.BeginCapture(entry.Description);
		_history.CommitCapture(entry);
		_assets.MarkDirty(edit.TerrainAssetId, cells.Tiles, header: false);
		_interactionState.MarkSceneDirty();
	}

	private void FinishOpenEdits()
	{
		EndStroke();
		_instanceEdit?.Commit();
		_instanceEdit = null;
	}

	/// <summary>
	/// The terrain's foliage when the terrain asset can be edited, migrating foliage from an old foliage asset first. A
	/// migration is marked to be saved, and the scene dirty, so saving completes it.
	/// </summary>
	private bool TryGetEditableFoliage(EditorScene scene, Entity entity, out FoliageTarget target)
	{
		target = default;
		if (scene.World.IsAlive(entity) == false ||
		    scene.World.HasComponent<TerrainComponent>(entity) == false)
		{
			return false;
		}

		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(entity);
		var terrainAssetId = terrain.TerrainAsset.NodeId;
		if (terrain.TerrainAsset.IsValid == false ||
		    _assets.CanEdit(terrainAssetId) == false ||
		    terrain.TerrainAsset.Asset is not { TileCount: > 0 } terrainAsset ||
		    terrain.TryResolveTileLayout(out var layout) == false)
		{
			return false;
		}

		if (TerrainFoliageMigration.TryMigrate(terrain) ||
		    (terrainAsset.Foliage.HasUnsavedMigration && _assets.IsDirty(terrainAssetId) == false))
		{
			_assets.MarkAllDirty(terrainAssetId, terrainAsset);
			_interactionState.MarkSceneDirty();
		}

		target = new FoliageTarget(terrainAssetId, terrainAsset, layout, terrain.GetResolvedHeightScale());

		return true;
	}

	/// <summary>
	/// Gives every instance one tile stores in its cells over a local XZ rectangle the height <paramref name="getHeight"/>
	/// returns for its position, rewriting only the cells where one changed.
	/// </summary>
	/// <returns>The changed cells as they were before.</returns>
	private static Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?> MoveInstances(
		TerrainFoliageData foliage,
		TerrainTileLayout layout,
		TerrainTileCoordinate tile,
		Vector2 regionMin,
		Vector2 regionMax,
		Func<Vector3, float> getHeight)
	{
		var beforeCells = new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>();
		if (foliage.TryGetTile(tile, out var tileFoliage) == false)
		{
			return beforeCells;
		}

		var cells = SelectCells(foliage, layout, tileFoliage, regionMin, regionMax);
		var instances = new List<FoliageInstance>();
		foreach (var cell in cells)
		{
			instances.Clear();
			var changed = false;
			for (var i = 0; i < cell.InstanceCount; i++)
			{
				var instance = cell.GetInstance(i);
				var position = instance.Position;
				if (position.X >= regionMin.X &&
				    position.X <= regionMax.X &&
				    position.Z >= regionMin.Y &&
				    position.Z <= regionMax.Y)
				{
					var height = getHeight(position);
					if (float.IsFinite(height) && height != position.Y)
					{
						instance = instance with { Position = position with { Y = height } };
						changed = true;
					}
				}

				instances.Add(instance);
			}

			if (changed == false) continue;

			var key = new TerrainFoliageCellKey(tile, cell.X, cell.Z);
			beforeCells.Add(key, cell);
			foliage.ReplaceCell(key, instances);
		}

		if (beforeCells.Count > 0)
		{
			foliage.MarkChanged();
		}

		return beforeCells;
	}

	/// <summary>The tile's cells over a rectangle, or all of them for a rectangle too large to turn into cell coordinates.</summary>
	private static TerrainFoliageCell[] SelectCells(
		TerrainFoliageData foliage,
		TerrainTileLayout layout,
		TerrainTileFoliage tile,
		Vector2 regionMin,
		Vector2 regionMax)
	{
		if (regionMin.X <= float.MinValue ||
		    regionMax.X >= float.MaxValue)
		{
			return tile.Cells.ToArray();
		}

		var (minX, minZ) = foliage.GetCellCoordinates(layout, tile.Coordinate, regionMin);
		var (maxX, maxZ) = foliage.GetCellCoordinates(layout, tile.Coordinate, regionMax);

		return tile.GetCellsInRange(minX, minZ, maxX, maxZ).ToArray();
	}

	private FoliageEditUndoRedoEntry CreateEdit(
		string description,
		TerrainFoliageData foliage,
		Guid terrainAssetId,
		IReadOnlyDictionary<TerrainFoliageCellKey, TerrainFoliageCell?> beforeCells,
		AssetRef<FoliageType>[]? beforeTypes)
	{
		var afterCells = beforeCells.Keys.ToDictionary(key => key, foliage.GetCell);
		var before = new FoliageSnapshot(new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>(beforeCells), beforeTypes);
		var after = new FoliageSnapshot(afterCells, beforeTypes is null ? null : foliage.Types.ToArray());

		return new FoliageEditUndoRedoEntry(_assets, description, terrainAssetId, before, after);
	}

	private static bool TryGetHeightTop(Texture texture, out TextureMipData top)
	{
		top = default;
		if (texture.Format != TextureFormat.R16Unorm || texture.MipLevels.Length == 0) return false;

		top = texture.MipLevels[0];

		return top.Width >= 2 && top.Height >= 2 && top.Data.Length >= top.Width * top.Height * 2;
	}

	/// <summary>
	/// Height of a tile's R16 heightmap at a position relative to the tile's centre, from 0 to 1, interpolated over the
	/// same triangles <see cref="TerrainRuntimeData"/> samples the surface on.
	/// </summary>
	private static float SampleNormalizedHeight(TextureMipData top, Vector2 worldSize, float localX, float localZ)
	{
		var sampleX = Math.Clamp(((localX / worldSize.X) + 0.5f) * (top.Width - 1), 0.0f, top.Width - 1);
		var sampleZ = Math.Clamp(((localZ / worldSize.Y) + 0.5f) * (top.Height - 1), 0.0f, top.Height - 1);
		var cellX = Math.Min((int)MathF.Floor(sampleX), top.Width - 2);
		var cellZ = Math.Min((int)MathF.Floor(sampleZ), top.Height - 2);
		var tx = Math.Clamp(sampleX - cellX, 0.0f, 1.0f);
		var tz = Math.Clamp(sampleZ - cellZ, 0.0f, 1.0f);

		var h00 = ReadHeight(top, cellX, cellZ);
		var h10 = ReadHeight(top, cellX + 1, cellZ);
		var h01 = ReadHeight(top, cellX, cellZ + 1);
		var h11 = ReadHeight(top, cellX + 1, cellZ + 1);
		if (tx + tz <= 1.0f)
		{
			return (h00 * (1.0f - tx - tz)) + (h01 * tz) + (h10 * tx);
		}

		return (h10 * (1.0f - tz)) + (h01 * (1.0f - tx)) + (h11 * (tx + tz - 1.0f));
	}

	private static float ReadHeight(TextureMipData top, int x, int z)
	{
		var offset = ((z * top.Width) + x) * 2;

		return (top.Data[offset] | (top.Data[offset + 1] << 8)) / 65535.0f;
	}

	/// <summary>One edited tile's heights before and after, and the local XZ rectangle its edit can have moved.</summary>
	private readonly record struct EditedTileHeights(
		TextureMipData Before,
		TextureMipData After,
		Vector2 RegionMin,
		Vector2 RegionMax,
		Vector2 TileCenter)
	{
		public bool Contains(Vector2 position) =>
			position.X >= RegionMin.X &&
			position.X <= RegionMax.X &&
			position.Y >= RegionMin.Y &&
			position.Y <= RegionMax.Y;
	}

	private readonly record struct FoliageTarget(
		Guid TerrainAssetId,
		TerrainAsset Terrain,
		TerrainTileLayout Layout,
		float HeightScale);

	private sealed class Stroke(
		EditorScene scene,
		Entity entity,
		Guid terrainAssetId,
		TerrainFoliageData foliage,
		TerrainTileLayout layout,
		TerrainRuntimeData surface,
		FoliageBrushSettings settings,
		FoliagePaletteEntry[] palette,
		Random random)
	{
		public EditorScene Scene { get; } = scene;
		public Entity Entity { get; } = entity;
		public Guid TerrainAssetId { get; } = terrainAssetId;
		public TerrainFoliageData Foliage { get; } = foliage;
		public TerrainTileLayout Layout { get; } = layout;
		public TerrainRuntimeData Surface { get; } = surface;
		public FoliageBrushSettings Settings { get; } = settings;
		public FoliagePaletteEntry[] Palette { get; } = palette;
		public Random Random { get; } = random;
		public Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?> BeforeCells { get; } = new();
		public AssetRef<FoliageType>[]? BeforeTypes { get; set; }
	}
}

/// <summary>One tile's heightmap before and after a sculpt stroke, and the samples the stroke changed.</summary>
internal readonly record struct TerrainHeightmapTileEdit(
	TerrainTileCoordinate Tile,
	Texture Before,
	Texture After,
	TerrainHeightmapDirtyRegion Region);

/// <summary>
/// Cells of a terrain's foliage, on any of its tiles, as they were or became, and the type list when the edit changed
/// it. Cells are immutable, so holding them is a copy. A null cell means the cell was empty.
/// </summary>
internal sealed record FoliageSnapshot(
	IReadOnlyDictionary<TerrainFoliageCellKey, TerrainFoliageCell?> Cells,
	AssetRef<FoliageType>[]? Types)
{
	/// <summary>
	/// Restores the cells, then the type list: undoing an edit that added types must take its instances away before the
	/// list shrinks, and redoing it lets them name types the list only then gains.
	/// </summary>
	public void Apply(TerrainFoliageData foliage)
	{
		foreach (var (key, cell) in Cells)
		{
			foliage.RestoreCell(key, cell);
		}

		if (Types is not null)
		{
			foliage.SetTypes(Types);
		}

		foliage.MarkChanged();
	}
}

/// <summary>One undo step of placed foliage edits on one terrain asset, whichever tiles they touched.</summary>
internal sealed class FoliageEditUndoRedoEntry(
	TerrainFoliageAssetService assets,
	string description,
	Guid terrainAssetId,
	FoliageSnapshot before,
	FoliageSnapshot after) : IEditorUndoRedoEntry
{
	public string Description { get; } = description;

	public EditorUndoRedoScope Scope => EditorUndoRedoScope.Asset;

	/// <summary>The tiles whose foliage the edit changed.</summary>
	public IReadOnlyList<TerrainTileCoordinate> Tiles { get; } = before.Cells.Keys.Select(key => key.Tile).Distinct().ToArray();

	public void Undo(EditorUndoRedoContext context)
	{
		Apply(context, before);
	}

	public void Redo(EditorUndoRedoContext context)
	{
		Apply(context, after);
	}

	private void Apply(EditorUndoRedoContext context, FoliageSnapshot snapshot)
	{
		var terrain = AssetDatabase.GetInstance<TerrainAsset>(terrainAssetId)
			?? throw new InvalidOperationException($"Terrain asset '{terrainAssetId:D}' was not found.");

		snapshot.Apply(terrain.Foliage);
		assets.MarkDirty(terrainAssetId, Tiles, header: snapshot.Types is not null);
		context.InteractionState.MarkSceneDirty();
	}
}
