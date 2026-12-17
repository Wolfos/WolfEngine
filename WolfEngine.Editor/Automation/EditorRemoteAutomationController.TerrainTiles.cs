using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Editor.UI;

namespace WolfEngine.Editor.Automation;

/// <summary>One tile of a terrain as automation reports it.</summary>
/// <param name="HeightChecksum">A hash of the tile's height samples, to tell which tiles an edit or undo changed.</param>
/// <param name="LayerChecksum">A hash of the tile's top layer-map texels.</param>
/// <param name="MinHeight">The lowest height sample, from 0 to 65535.</param>
/// <param name="MaxHeight">The highest height sample, from 0 to 65535.</param>
internal sealed record TerrainTileStateEntry(
	int X,
	int Y,
	string HeightChecksum,
	string LayerChecksum,
	int MinHeight,
	int MaxHeight);

/// <summary>A terrain's tiles and whether the edges neighbouring tiles share hold identical samples.</summary>
/// <param name="SharedEdges">Pairs of existing tiles that share an edge.</param>
/// <param name="SharedEdgeMismatches">Shared edge samples whose two copies differ; 0 for a seamless terrain.</param>
/// <param name="MaxSharedEdgeDifference">The largest difference between the two copies of a shared sample.</param>
/// <param name="PreviewTiles">Tiles the terrain draws from an unfinished stroke's preview.</param>
internal sealed record TerrainTilesStateResult(
	Guid TerrainEntityId,
	Guid TerrainAssetId,
	float TileSizeX,
	float TileSizeZ,
	float HeightScale,
	int HeightmapResolution,
	int LayerMapResolution,
	IReadOnlyList<TerrainTileStateEntry> Tiles,
	int SharedEdges,
	int SharedEdgeMismatches,
	int MaxSharedEdgeDifference,
	int PreviewTiles);

/// <param name="Status">Done, or why nothing changed: TileExists, TileMissing, LastTile or NotATerrain.</param>
internal sealed record TerrainTileEditResult(string Status, int X, int Y, TerrainTilesStateResult State);

/// <param name="Stamps">Stamps applied along the line.</param>
/// <param name="ChangedTiles">Tiles whose heights or layers the stroke changed, as "x3_y-2".</param>
internal sealed record TerrainStrokeResult(
	string Tool,
	int Stamps,
	IReadOnlyList<string> ChangedTiles,
	TerrainTilesStateResult State);

internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>The terrain's tiles, their checksums and a check of every shared edge.</summary>
	public Task<TerrainTilesStateResult> GetTerrainTilesAsync(string? terrainEntityId, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _sceneWorkspace.CurrentScene;
			var (entity, persistentId) = ResolveTerrainEntity(scene, terrainEntityId);

			return DescribeTerrainTiles(scene, entity, persistentId);
		}, cancellationToken);

	/// <summary>Adds a tile through the terrain tool's tile mode, as one undo step.</summary>
	public Task<TerrainTileEditResult> AddTerrainTileAsync(string? terrainEntityId, int x, int y, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = GetEditableTerrainScene();
			var (entity, persistentId) = ResolveTerrainEntity(scene, terrainEntityId);
			var status = _terrainTileAuthoringService.AddTile(scene, entity, new TerrainTileCoordinate(x, y));

			return new TerrainTileEditResult(status.ToString(), x, y, DescribeTerrainTiles(scene, entity, persistentId));
		}, cancellationToken);

	/// <summary>Removes a tile through the terrain tool's tile mode, as one undo step.</summary>
	public Task<TerrainTileEditResult> RemoveTerrainTileAsync(string? terrainEntityId, int x, int y, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = GetEditableTerrainScene();
			var (entity, persistentId) = ResolveTerrainEntity(scene, terrainEntityId);
			var status = _terrainTileAuthoringService.RemoveTile(scene, entity, new TerrainTileCoordinate(x, y));

			return new TerrainTileEditResult(status.ToString(), x, y, DescribeTerrainTiles(scene, entity, persistentId));
		}, cancellationToken);

	/// <summary>
	/// Drags one brush stroke in a straight line through the terrain authoring service, a stamp every
	/// <paramref name="spacingMeters"/>, as the terrain tool does while the mouse is held: one undo step.
	/// </summary>
	public Task<TerrainStrokeResult> StrokeTerrainAsync(
		string? terrainEntityId,
		string tool,
		Vector2 start,
		Vector2 end,
		float radiusMeters,
		float strength,
		float falloff,
		int layerIndex,
		float spacingMeters,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			ValidateFinite(start.X, "startX");
			ValidateFinite(start.Y, "startZ");
			ValidateFinite(end.X, "endX");
			ValidateFinite(end.Y, "endZ");
			ValidateFinite(radiusMeters, nameof(radiusMeters));
			ValidateFinite(strength, nameof(strength));
			ValidateFinite(falloff, nameof(falloff));
			ValidateFinite(spacingMeters, nameof(spacingMeters));
			if (radiusMeters <= 0.0f) throw new InvalidOperationException("radius_meters must be positive.");
			if (strength < 0.0f || strength > 1.0f) throw new InvalidOperationException("strength must be between 0 and 1.");
			if (falloff <= 0.0f) throw new InvalidOperationException("falloff must be positive.");

			var (surfaceTarget, operation, invert) = ParseStrokeTool(tool);
			var scene = GetEditableTerrainScene();
			var (entity, persistentId) = ResolveTerrainEntity(scene, terrainEntityId);
			var before = DescribeTerrainTiles(scene, entity, persistentId);
			var request = new TerrainBrushStrokeRequest(
				surfaceTarget,
				operation,
				new TerrainBrushSettings(radiusMeters, strength, falloff, layerIndex, null));
			if (_terrainAuthoringService.BeginStroke(scene, entity, request) == false)
			{
				throw new InvalidOperationException($"Could not begin a {tool} stroke on terrain entity '{persistentId:D}'.");
			}

			var spacing = spacingMeters > 0.0f ? spacingMeters : radiusMeters * 0.25f;
			var stamps = Math.Clamp((int)MathF.Ceiling(Vector2.Distance(start, end) / spacing), 0, 4096) + 1;
			try
			{
				for (var i = 0; i < stamps; i++)
				{
					var position = stamps == 1
						? start
						: Vector2.Lerp(start, end, i / (float)(stamps - 1));
					_terrainAuthoringService.AppendStamp(
						new Vector3(position.X, 0.0f, position.Y),
						1.0f,
						new TerrainBrushModifierState(invert));
				}

				if (_terrainAuthoringService.EndStroke() == false)
				{
					throw new InvalidOperationException($"Could not end the {tool} stroke on terrain entity '{persistentId:D}'.");
				}
			}
			catch
			{
				_terrainAuthoringService.CancelStroke();
				throw;
			}

			var after = DescribeTerrainTiles(scene, entity, persistentId);

			return new TerrainStrokeResult(tool, stamps, FindChangedTiles(before, after), after);
		}, cancellationToken);

	/// <summary>
	/// Selects a terrain and switches the scene view to one of its terrain tools, as the toolbar does, so a window
	/// capture shows that tool's overlay, such as the tile grid.
	/// </summary>
	public Task<string> SetTerrainToolAsync(string? terrainEntityId, string tool, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (Enum.TryParse<TerrainTool>(tool, ignoreCase: true, out var terrainTool) == false)
			{
				throw new InvalidOperationException(
					$"Unknown terrain tool '{tool}'. Use one of: {string.Join(", ", Enum.GetNames<TerrainTool>())}.");
			}

			var scene = _sceneWorkspace.CurrentScene;
			var (entity, persistentId) = ResolveTerrainEntity(scene, terrainEntityId);
			EditorGui.ClearEntitySelection();
			EditorGui.AddEntitySelection(entity, scene.World, requestFocus: false);
			if (_windows.Get(EditorWindowIds.Scene).Window is not SceneWindow sceneWindow)
			{
				throw new InvalidOperationException("The scene window is not available.");
			}

			sceneWindow.SelectTerrainTool(terrainTool);

			return $"Selected terrain '{persistentId:D}' with the {terrainTool} tool.";
		}, cancellationToken);

	private EditorScene GetEditableTerrainScene()
	{
		if (_playSession.State != EditorPlayState.Edit)
		{
			throw new InvalidOperationException("Terrain authoring is only available outside Play mode.");
		}

		return _sceneWorkspace.CurrentScene;
	}

	private static (TerrainAuthoringSurfaceTarget Target, TerrainBrushOperation Operation, bool Invert) ParseStrokeTool(string tool)
	{
		return tool.ToLowerInvariant() switch
		{
			"raise" => (TerrainAuthoringSurfaceTarget.Heightmap, TerrainBrushOperation.RaiseLower, false),
			"lower" => (TerrainAuthoringSurfaceTarget.Heightmap, TerrainBrushOperation.RaiseLower, true),
			"flatten" => (TerrainAuthoringSurfaceTarget.Heightmap, TerrainBrushOperation.Flatten, false),
			"smooth" => (TerrainAuthoringSurfaceTarget.Heightmap, TerrainBrushOperation.Smooth, false),
			"paint" => (TerrainAuthoringSurfaceTarget.LayerMaps, TerrainBrushOperation.PaintLayer, false),
			"erase" => (TerrainAuthoringSurfaceTarget.LayerMaps, TerrainBrushOperation.PaintLayer, true),
			_ => throw new InvalidOperationException($"Unknown stroke tool '{tool}'. Use raise, lower, flatten, smooth, paint or erase.")
		};
	}

	private static IReadOnlyList<string> FindChangedTiles(TerrainTilesStateResult before, TerrainTilesStateResult after)
	{
		var beforeByCoordinate = before.Tiles.ToDictionary(tile => (tile.X, tile.Y));
		var changed = new List<string>();
		for (var i = 0; i < after.Tiles.Count; i++)
		{
			var tile = after.Tiles[i];
			if (beforeByCoordinate.TryGetValue((tile.X, tile.Y), out var previous) == false ||
			    previous.HeightChecksum != tile.HeightChecksum ||
			    previous.LayerChecksum != tile.LayerChecksum)
			{
				changed.Add(new TerrainTileCoordinate(tile.X, tile.Y).FileStem);
			}
		}

		return changed;
	}

	private static TerrainTilesStateResult DescribeTerrainTiles(EditorScene scene, Entity entity, Guid persistentId)
	{
		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(entity);
		if (terrain.TerrainAsset.Asset is not { } terrainAsset ||
		    terrain.TryResolveTileLayout(out var layout) == false)
		{
			throw new InvalidOperationException($"Terrain entity '{persistentId:D}' has no terrain asset.");
		}

		var tiles = new List<TerrainTileStateEntry>(terrainAsset.TileCount);
		for (var i = 0; i < terrainAsset.Tiles.Count; i++)
		{
			var tile = terrainAsset.Tiles[i];
			var heights = tile.Heightmap.MipLevels[0].Data;
			var minHeight = int.MaxValue;
			var maxHeight = int.MinValue;
			for (var offset = 0; offset + 1 < heights.Length; offset += 2)
			{
				var value = heights[offset] | (heights[offset + 1] << 8);
				minHeight = Math.Min(minHeight, value);
				maxHeight = Math.Max(maxHeight, value);
			}

			tiles.Add(new TerrainTileStateEntry(
				tile.Coordinate.X,
				tile.Coordinate.Y,
				Checksum(heights),
				Checksum(tile.LayerIndexMap.MipLevels[0].Data, tile.LayerWeightMap.MipLevels[0].Data),
				minHeight,
				maxHeight));
		}

		var (sharedEdges, mismatches, maxDifference) = CompareSharedEdges(terrainAsset, layout);

		return new TerrainTilesStateResult(
			persistentId,
			terrain.TerrainAsset.NodeId,
			layout.TileSizeMeters.X,
			layout.TileSizeMeters.Y,
			terrain.GetResolvedHeightScale(),
			layout.HeightmapWidth,
			layout.LayerMapWidth,
			tiles,
			sharedEdges,
			mismatches,
			maxDifference,
			terrain.AuthoringPreviewHeightmaps?.Count ?? 0);
	}

	/// <summary>Compares the two copies of every edge that neighbouring tiles share, along X and along Z.</summary>
	private static (int SharedEdges, int Mismatches, int MaxDifference) CompareSharedEdges(TerrainAsset terrainAsset, TerrainTileLayout layout)
	{
		var sharedEdges = 0;
		var mismatches = 0;
		var maxDifference = 0;
		var lastX = layout.HeightmapWidth - 1;
		var lastY = layout.HeightmapHeight - 1;
		for (var i = 0; i < terrainAsset.Tiles.Count; i++)
		{
			var tile = terrainAsset.Tiles[i];
			if (terrainAsset.TryGetTile(tile.Coordinate.Offset(1, 0), out var right))
			{
				sharedEdges++;
				for (var y = 0; y <= lastY; y++)
				{
					Compare(tile.ReadHeight(lastX, y), right.ReadHeight(0, y));
				}
			}

			if (terrainAsset.TryGetTile(tile.Coordinate.Offset(0, 1), out var above))
			{
				sharedEdges++;
				for (var x = 0; x <= lastX; x++)
				{
					Compare(tile.ReadHeight(x, lastY), above.ReadHeight(x, 0));
				}
			}
		}

		return (sharedEdges, mismatches, maxDifference);

		void Compare(ushort first, ushort second)
		{
			var difference = Math.Abs(first - second);
			if (difference == 0)
			{
				return;
			}

			mismatches++;
			maxDifference = Math.Max(maxDifference, difference);
		}
	}

	/// <summary>A 64-bit FNV-1a hash of the given bytes, as hex.</summary>
	private static string Checksum(params byte[][] buffers)
	{
		var hash = 14695981039346656037UL;
		for (var i = 0; i < buffers.Length; i++)
		{
			var buffer = buffers[i];
			for (var j = 0; j < buffer.Length; j++)
			{
				hash ^= buffer[j];
				hash *= 1099511628211UL;
			}
		}

		return hash.ToString("x16");
	}
}
