using WolfEngine.Editor.Projects;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>Why adding or removing a terrain tile did nothing.</summary>
internal enum TerrainTileEditStatus
{
	Done,
	NotATerrain,
	TileExists,
	TileMissing,
	LastTile
}

/// <summary>
/// Adds and removes the tiles of a terrain as single undo steps, the way the terrain tool's tile mode does. A new tile
/// takes the samples of the edges it shares with existing tiles from them, so it joins its neighbours without a seam,
/// and blends its interior between those edges. Only the added or removed tile is kept for undo and saved.
/// See docs/terrain.md.
/// </summary>
internal sealed class TerrainTileAuthoringService
{
	private readonly IEditorUndoRedoService _undoRedoService;
	private readonly IEditorInteractionState _interactionState;
	private readonly ITerrainAssetPersistenceService _terrainAssetPersistenceService;
	private readonly FoliageAuthoringService? _foliageAuthoringService;

	/// <param name="foliageAuthoringService">Removes a removed tile's placed foliage in the same undo step; null leaves it.</param>
	public TerrainTileAuthoringService(
		IEditorUndoRedoService undoRedoService,
		IEditorInteractionState interactionState,
		ITerrainAssetPersistenceService terrainAssetPersistenceService,
		FoliageAuthoringService? foliageAuthoringService = null)
	{
		_undoRedoService = undoRedoService ?? throw new ArgumentNullException(nameof(undoRedoService));
		_interactionState = interactionState ?? throw new ArgumentNullException(nameof(interactionState));
		_terrainAssetPersistenceService = terrainAssetPersistenceService ?? throw new ArgumentNullException(nameof(terrainAssetPersistenceService));
		_foliageAuthoringService = foliageAuthoringService;
	}

	/// <summary>Adds a tile whose shared edges match its neighbours'. One undo step.</summary>
	public TerrainTileEditStatus AddTile(EditorScene scene, Entity terrainEntity, TerrainTileCoordinate coordinate)
	{
		ArgumentNullException.ThrowIfNull(scene);

		if (TryResolveTerrain(scene, terrainEntity, out var terrainAsset, out var terrainAssetId, out var layout) == false)
		{
			return TerrainTileEditStatus.NotATerrain;
		}

		if (terrainAsset.ContainsTile(coordinate))
		{
			return TerrainTileEditStatus.TileExists;
		}

		var heights = CreateNeighbourMatchedHeights(terrainAsset, terrainAssetId, layout, coordinate);
		var tile = terrainAsset.AddTile(coordinate);
		tile.WriteHeights(0, 0, layout.HeightmapWidth, layout.HeightmapHeight, heights);
		Commit(
			scene,
			"Add Terrain Tile",
			TerrainTileSnapshot.Absent(terrainAssetId, coordinate),
			tile.CaptureSnapshot(terrainAssetId));

		return TerrainTileEditStatus.Done;
	}

	/// <summary>
	/// Removes a tile and its placed foliage; its neighbours keep their copies of the shared edges. The last tile of a
	/// terrain cannot be removed. One undo step, which puts the foliage back with the tile. Saving deletes the tile's
	/// files, its <c>.foliage</c> file included.
	/// </summary>
	public TerrainTileEditStatus RemoveTile(EditorScene scene, Entity terrainEntity, TerrainTileCoordinate coordinate)
	{
		ArgumentNullException.ThrowIfNull(scene);

		if (TryResolveTerrain(scene, terrainEntity, out var terrainAsset, out var terrainAssetId, out _) == false)
		{
			return TerrainTileEditStatus.NotATerrain;
		}

		if (terrainAsset.TryGetTile(coordinate, out var tile) == false)
		{
			return TerrainTileEditStatus.TileMissing;
		}

		if (terrainAsset.TileCount == 1)
		{
			return TerrainTileEditStatus.LastTile;
		}

		var before = tile.CaptureSnapshot(terrainAssetId);
		var foliageEdit = _foliageAuthoringService?.RemoveTileFoliage(terrainAssetId, coordinate);
		terrainAsset.RemoveTile(coordinate);
		Commit(
			scene,
			"Remove Terrain Tile",
			before,
			TerrainTileSnapshot.Absent(terrainAssetId, coordinate),
			foliageEdit);

		return TerrainTileEditStatus.Done;
	}

	/// <summary>
	/// Heights for a tile that does not exist yet, row by row: every sample an existing tile also stores (the edges and
	/// corners it shares with its neighbours) is copied, and each other sample blends the known edge samples in its row
	/// and column, and any known corners, weighted by the inverse of their distance. Between two opposite known edges that
	/// is a straight-line blend; from one known edge it carries that edge's profile across. A tile with no neighbours is
	/// flat at zero.
	/// </summary>
	internal static ushort[] CreateNeighbourMatchedHeights(
		TerrainAsset terrainAsset,
		Guid terrainAssetId,
		TerrainTileLayout layout,
		TerrainTileCoordinate coordinate)
	{
		var width = layout.HeightmapWidth;
		var height = layout.HeightmapHeight;
		var (globalX, globalY) = layout.GetGlobalSample(coordinate, 0, 0);
		var known = new int[width * height];
		new TerrainStrokeHeightfield(terrainAsset, terrainAssetId, layout).Read(globalX, globalY, width, height, known);

		var left = IsColumnKnown(known, width, height, 0);
		var right = IsColumnKnown(known, width, height, width - 1);
		var bottom = IsRowKnown(known, width, 0);
		var top = IsRowKnown(known, width, height - 1);
		var corners = new List<(int X, int Y, int Value)>(4);
		AddCornerIfIsolated(known, width, 0, 0, left || bottom, corners);
		AddCornerIfIsolated(known, width, width - 1, 0, right || bottom, corners);
		AddCornerIfIsolated(known, width, 0, height - 1, left || top, corners);
		AddCornerIfIsolated(known, width, width - 1, height - 1, right || top, corners);

		var heights = new ushort[width * height];
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var index = y * width + x;
				if (known[index] != TerrainStrokeHeightfield.Missing)
				{
					heights[index] = (ushort)known[index];
					continue;
				}

				var weightedSum = 0.0;
				var weightSum = 0.0;
				if (left)
				{
					Accumulate(known[y * width], x, ref weightedSum, ref weightSum);
				}

				if (right)
				{
					Accumulate(known[y * width + width - 1], width - 1 - x, ref weightedSum, ref weightSum);
				}

				if (bottom)
				{
					Accumulate(known[x], y, ref weightedSum, ref weightSum);
				}

				if (top)
				{
					Accumulate(known[(height - 1) * width + x], height - 1 - y, ref weightedSum, ref weightSum);
				}

				for (var i = 0; i < corners.Count; i++)
				{
					var corner = corners[i];
					var distance = Math.Sqrt(((x - corner.X) * (x - corner.X)) + ((y - corner.Y) * (y - corner.Y)));
					Accumulate(corner.Value, distance, ref weightedSum, ref weightSum);
				}

				heights[index] = weightSum <= 0.0
					? (ushort)0
					: (ushort)Math.Clamp((int)Math.Round(weightedSum / weightSum), 0, ushort.MaxValue);
			}
		}

		return heights;
	}

	private static void Accumulate(int value, double distance, ref double weightedSum, ref double weightSum)
	{
		var weight = 1.0 / Math.Max(distance, 1e-6);
		weightedSum += value * weight;
		weightSum += weight;
	}

	private static bool IsColumnKnown(int[] known, int width, int height, int column)
	{
		for (var y = 0; y < height; y++)
		{
			if (known[y * width + column] == TerrainStrokeHeightfield.Missing)
			{
				return false;
			}
		}

		return true;
	}

	private static bool IsRowKnown(int[] known, int width, int row)
	{
		for (var x = 0; x < width; x++)
		{
			if (known[row * width + x] == TerrainStrokeHeightfield.Missing)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>A corner a diagonal neighbour fixes while neither edge through it is known.</summary>
	private static void AddCornerIfIsolated(int[] known, int width, int x, int y, bool onKnownEdge, List<(int X, int Y, int Value)> corners)
	{
		var value = known[y * width + x];
		if (onKnownEdge ||
		    value == TerrainStrokeHeightfield.Missing)
		{
			return;
		}

		corners.Add((x, y, value));
	}

	/// <summary>
	/// Records the edit for saving and undo, and refreshes the terrain's collider so the tile tool and brushes pick the
	/// new tile set straight away.
	/// </summary>
	/// <param name="foliageEdit">The tile's foliage removal, committed in the same undo step; null for none.</param>
	private void Commit(
		EditorScene scene,
		string description,
		TerrainTileSnapshot before,
		TerrainTileSnapshot after,
		IEditorUndoRedoEntry? foliageEdit = null)
	{
		_terrainAssetPersistenceService.RecordPendingTerrainTileStates([after]);
		_undoRedoService.BeginCapture(description);
		IEditorUndoRedoEntry edit = new TerrainAssetEditUndoRedoEntry(description, [before], [after]);
		if (foliageEdit is not null)
		{
			edit = new CompositeUndoRedoEntry(description, [edit, foliageEdit]);
		}

		_undoRedoService.CommitCapture(edit);
		_interactionState.MarkSceneDirty();
		TerrainColliderRefresh.MarkTerrainAssetChanged(scene.World, after.AssetId);
	}

	private static bool TryResolveTerrain(
		EditorScene scene,
		Entity terrainEntity,
		out TerrainAsset terrainAsset,
		out Guid terrainAssetId,
		out TerrainTileLayout layout)
	{
		terrainAsset = null!;
		terrainAssetId = Guid.Empty;
		layout = default;
		var world = scene.World;
		if (world.IsAlive(terrainEntity) == false ||
		    world.HasComponent<TerrainComponent>(terrainEntity) == false)
		{
			return false;
		}

		ref var terrain = ref world.GetComponent<TerrainComponent>(terrainEntity);
		if (terrain.TerrainAsset.Asset is not { } asset ||
		    terrain.TerrainAsset.NodeId == Guid.Empty ||
		    terrain.TryResolveTileLayout(out layout) == false)
		{
			return false;
		}

		terrainAsset = asset;
		terrainAssetId = terrain.TerrainAsset.NodeId;

		return true;
	}
}
