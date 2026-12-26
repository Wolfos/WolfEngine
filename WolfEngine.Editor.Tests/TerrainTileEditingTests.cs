using System.Numerics;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.ECS;
using WolfEngine.Physics;
using static WolfEngine.Editor.Tests.TerrainAuthoringServiceTests;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Editing a terrain of several tiles: brushes across tile edges, per-tile undo, and adding and removing tiles.
/// See docs/terrain.md.
/// </summary>
[TestFixture]
internal sealed class TerrainTileEditingTests
{
	private const int Samples = 9;
	private const float TileSize = 64.0f;

	private string _directory = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_directory = Path.Combine(Path.GetTempPath(), "wolf-terrain-tile-editing-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_directory);
	}

	[TearDown]
	public void TearDown()
	{
		AssetDatabase.ClearInstanceRegistry();
		if (Directory.Exists(_directory))
		{
			Directory.Delete(_directory, recursive: true);
		}
	}

	[TestCase(TerrainBrushOperation.RaiseLower)]
	[TestCase(TerrainBrushOperation.Flatten)]
	[TestCase(TerrainBrushOperation.Smooth)]
	public void HeightStroke_AcrossTileEdges_KeepsSharedEdgeSamplesIdentical(TerrainBrushOperation operation)
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("grid", [new(0, 0), new(1, 0), new(0, 1), new(1, 1)], NoiseHeight);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var service = CreateService(new RecordingTerrainPersistence(), out _);
		var before = CaptureHeights(terrainAsset);

		// Along the edge between rows 0 and 1, through the corner all four tiles share.
		Stroke(service, scene, operation, new Vector2(4.0f, 30.0f), new Vector2(60.0f, 34.0f), radiusMeters: 20.0f);

		AssertSharedEdgesIdentical(terrainAsset);
		foreach (var tile in terrainAsset.Tiles)
		{
			Assert.That(ReadAllHeights(tile), Is.Not.EqualTo(before[tile.Coordinate]), $"The stroke reaches tile {tile.Coordinate}.");
		}
	}

	[TestCase(TerrainBrushOperation.RaiseLower)]
	[TestCase(TerrainBrushOperation.Flatten)]
	[TestCase(TerrainBrushOperation.Smooth)]
	public void HeightStroke_OverTwoTiles_MatchesTheSameStrokeOverOneTile(TerrainBrushOperation operation)
	{
		using var registry = new TestAssetRegistry();
		var tiledId = Guid.NewGuid();
		var singleId = Guid.NewGuid();
		var tiled = CreateTiledTerrain("tiled", [new(0, 0), new(1, 0)], NoiseHeight);
		var single = new TerrainAsset("single", (2 * Samples) - 1, Samples, 8, 8)
		{
			TileSizeMeters = new Vector2(2.0f * TileSize, TileSize),
			HeightScaleMeters = 8.0f
		};
		var singleTile = single.AddTile(TerrainTileCoordinate.Origin);
		singleTile.WriteHeights(0, 0, (2 * Samples) - 1, Samples, CreateHeights((2 * Samples) - 1, Samples, NoiseHeight));
		registry.Register(tiledId, tiled);
		registry.Register(singleId, single);
		var tiledScene = CreateScene(tiledId);
		var singleScene = CreateScene(singleId);
		var tiledService = CreateService(new RecordingTerrainPersistence(), out _);
		var singleService = CreateService(new RecordingTerrainPersistence(), out _);

		// The single tile is centred on its entity, so it starts half a tile further left than the two tiles do.
		var offset = new Vector2(TileSize * 0.5f, 0.0f);
		Stroke(tiledService, tiledScene, operation, new Vector2(10.0f, -8.0f), new Vector2(54.0f, 12.0f), radiusMeters: 24.0f);
		Stroke(singleService, singleScene, operation, new Vector2(10.0f, -8.0f) - offset, new Vector2(54.0f, 12.0f) - offset, radiusMeters: 24.0f);

		for (var y = 0; y < Samples; y++)
		{
			for (var x = 0; x < (2 * Samples) - 1; x++)
			{
				var tile = x < Samples ? tiled.GetTile(new(0, 0)) : tiled.GetTile(new(1, 0));
				var tileX = x < Samples ? x : x - (Samples - 1);
				Assert.That(tile.ReadHeight(tileX, y), Is.EqualTo(singleTile.ReadHeight(x, y)), $"Global sample ({x}, {y}).");
			}
		}
	}

	[Test]
	public void Undo_RestoresOnlyTheTilesAStrokeTouched()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("row", [new(0, 0), new(1, 0), new(2, 0)], NoiseHeight);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var persistence = new RecordingTerrainPersistence();
		var service = CreateService(persistence, out var undoRedo);
		var before = CaptureHeights(terrainAsset);
		var farTile = terrainAsset.GetTile(new(2, 0));
		var farHeights = farTile.Heightmap.MipLevels[0].Data;

		// Tile (0, 0) ends at x = 32; a 10 m brush at x = 28 reaches across into tile (1, 0) but not tile (2, 0).
		Stroke(service, scene, TerrainBrushOperation.RaiseLower, new Vector2(28.0f, 0.0f), new Vector2(28.0f, 0.0f), radiusMeters: 10.0f);

		Assert.That(persistence.Recorded, Is.EquivalentTo(new TerrainTileCoordinate[] { new(0, 0), new(1, 0) }));
		Assert.That(undoRedo.Undo(), Is.True);

		Assert.That(persistence.Applied, Is.EquivalentTo(new TerrainTileCoordinate[] { new(0, 0), new(1, 0) }));
		Assert.That(ReadAllHeights(terrainAsset.GetTile(new(0, 0))), Is.EqualTo(before[new(0, 0)]));
		Assert.That(ReadAllHeights(terrainAsset.GetTile(new(1, 0))), Is.EqualTo(before[new(1, 0)]));
		Assert.That(farTile.Heightmap.MipLevels[0].Data, Is.SameAs(farHeights), "The untouched tile is neither copied nor replaced.");
		AssertSharedEdgesIdentical(terrainAsset);
	}

	[Test]
	public void LayerStroke_AcrossTileEdge_PaintsBothTilesAndUndoesBoth()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("layers", [new(0, 0), new(1, 0)], (_, _) => (ushort)0);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var persistence = new RecordingTerrainPersistence();
		var service = CreateService(persistence, out var undoRedo);

		Assert.That(service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(12.0f, 1.0f, 1.0f, 2, null))), Is.True);
		service.AppendStamp(new Vector3(TileSize * 0.5f, 0.0f, 0.0f), 1.0f, new TerrainBrushModifierState(false));
		Assert.That(service.EndStroke(), Is.True);

		// The layer maps are 8 texels across; the edge at x = 32 lies between the last texel of one tile and the first of the next.
		Assert.That(TexelHasLayer(terrainAsset.GetTile(new(0, 0)), 7, 4, 2), Is.True);
		Assert.That(TexelHasLayer(terrainAsset.GetTile(new(1, 0)), 0, 4, 2), Is.True);
		Assert.That(persistence.Recorded, Is.EquivalentTo(new TerrainTileCoordinate[] { new(0, 0), new(1, 0) }));

		Assert.That(undoRedo.Undo(), Is.True);
		Assert.That(TexelHasLayer(terrainAsset.GetTile(new(0, 0)), 7, 4, 2), Is.False);
		Assert.That(TexelHasLayer(terrainAsset.GetTile(new(1, 0)), 0, 4, 2), Is.False);
	}

	[Test]
	public void AddTile_TakesItsSharedEdgesFromItsNeighbours()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("grid", [new(0, 0), new(1, 1), new(2, 0)], NoiseHeight);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var tiles = CreateTileService(new RecordingTerrainPersistence(), out _);

		Assert.That(tiles.AddTile(scene, GetTerrainEntity(scene), new(1, 0)), Is.EqualTo(TerrainTileEditStatus.Done));

		var added = terrainAsset.GetTile(new(1, 0));
		var left = terrainAsset.GetTile(new(0, 0));
		var right = terrainAsset.GetTile(new(2, 0));
		var above = terrainAsset.GetTile(new(1, 1));
		for (var i = 0; i < Samples; i++)
		{
			Assert.That(added.ReadHeight(0, i), Is.EqualTo(left.ReadHeight(Samples - 1, i)));
			Assert.That(added.ReadHeight(Samples - 1, i), Is.EqualTo(right.ReadHeight(0, i)));
			Assert.That(added.ReadHeight(i, Samples - 1), Is.EqualTo(above.ReadHeight(i, 0)));
		}

		AssertSharedEdgesIdentical(terrainAsset);
	}

	[Test]
	public void AddTile_BlendsStraightBetweenTwoOppositeNeighbours()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("gap", [new(-1, 0), new(1, 0)], (globalX, _) => globalX <= 0 ? (ushort)1000 : (ushort)3000);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var tiles = CreateTileService(new RecordingTerrainPersistence(), out _);

		tiles.AddTile(scene, GetTerrainEntity(scene), TerrainTileCoordinate.Origin);

		var added = terrainAsset.GetTile(TerrainTileCoordinate.Origin);
		for (var x = 0; x < Samples; x++)
		{
			var expected = 1000 + (2000 * x / (Samples - 1));
			Assert.That(added.ReadHeight(x, Samples / 2), Is.EqualTo(expected).Within(1));
		}
	}

	[Test]
	public void AddTile_WithoutNeighboursIsFlat()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("island", [TerrainTileCoordinate.Origin], NoiseHeight);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var tiles = CreateTileService(new RecordingTerrainPersistence(), out _);

		tiles.AddTile(scene, GetTerrainEntity(scene), new(5, 5));

		Assert.That(ReadAllHeights(terrainAsset.GetTile(new(5, 5))), Is.All.EqualTo(0));
	}

	[Test]
	public void AddTile_UndoRemovesItAndRedoRestoresIt()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("grow", [TerrainTileCoordinate.Origin], NoiseHeight);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var persistence = new RecordingTerrainPersistence();
		var tiles = CreateTileService(persistence, out var undoRedo);

		tiles.AddTile(scene, GetTerrainEntity(scene), new(1, 0));
		var addedHeights = ReadAllHeights(terrainAsset.GetTile(new(1, 0)));

		Assert.That(tiles.AddTile(scene, GetTerrainEntity(scene), new(1, 0)), Is.EqualTo(TerrainTileEditStatus.TileExists));
		Assert.That(undoRedo.Undo(), Is.True);
		Assert.That(terrainAsset.ContainsTile(new(1, 0)), Is.False);
		Assert.That(persistence.Applied, Is.EqualTo(new TerrainTileCoordinate[] { new(1, 0) }));

		Assert.That(undoRedo.Redo(), Is.True);
		Assert.That(ReadAllHeights(terrainAsset.GetTile(new(1, 0))), Is.EqualTo(addedHeights));
	}

	[Test]
	public void RemoveTile_UndoRestoresItsHeightsAndTheLastTileStays()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("shrink", [new(0, 0), new(1, 0)], NoiseHeight);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var tiles = CreateTileService(new RecordingTerrainPersistence(), out var undoRedo);
		var heights = ReadAllHeights(terrainAsset.GetTile(new(1, 0)));

		Assert.That(tiles.RemoveTile(scene, GetTerrainEntity(scene), new(1, 0)), Is.EqualTo(TerrainTileEditStatus.Done));
		Assert.That(terrainAsset.ContainsTile(new(1, 0)), Is.False);
		Assert.That(tiles.RemoveTile(scene, GetTerrainEntity(scene), new(1, 0)), Is.EqualTo(TerrainTileEditStatus.TileMissing));
		Assert.That(tiles.RemoveTile(scene, GetTerrainEntity(scene), new(0, 0)), Is.EqualTo(TerrainTileEditStatus.LastTile));

		Assert.That(undoRedo.Undo(), Is.True);
		Assert.That(ReadAllHeights(terrainAsset.GetTile(new(1, 0))), Is.EqualTo(heights));
	}

	[Test]
	public void AddingAndRemovingTiles_RoundTripsThroughSaveAndLoad()
	{
		var assetId = Guid.NewGuid();
		var path = Path.Combine(_directory, "Grid.terrain");
		var terrainAsset = CreateTiledTerrain("Grid", [new(0, 0), new(0, 1)], NoiseHeight);
		TerrainAssetSerializer.Write(path, terrainAsset);
		using var registry = new TestAssetRegistry();
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var persistence = TerrainTilePersistenceTests.CreatePersistence(assetId, path);
		var tiles = CreateTileService(persistence, out var undoRedo);

		tiles.AddTile(scene, GetTerrainEntity(scene), new(1, 0));
		tiles.AddTile(scene, GetTerrainEntity(scene), new(-1, -1));
		tiles.RemoveTile(scene, GetTerrainEntity(scene), new(0, 1));
		persistence.SaveDirtyTerrainAssets();

		var loaded = TerrainAssetSerializer.Read(path, "Grid");
		Assert.That(loaded.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(new TerrainTileCoordinate[] { new(-1, -1), new(0, 0), new(1, 0) }));
		foreach (var tile in terrainAsset.Tiles)
		{
			Assert.That(ReadAllHeights(loaded.GetTile(tile.Coordinate)), Is.EqualTo(ReadAllHeights(tile)));
		}

		Assert.That(File.Exists(TerrainAssetSerializer.GetTilePath(path, new(0, 1))), Is.False);
		AssertSharedEdgesIdentical(loaded);

		// Undoing the removal brings the tile back on the next save.
		Assert.That(undoRedo.Undo(), Is.True);
		persistence.SaveDirtyTerrainAssets();
		Assert.That(TerrainAssetSerializer.Read(path, "Grid").ContainsTile(new(0, 1)), Is.True);
	}

	[Test]
	public void AddTile_IsHitByPhysicsQueriesStraightAwayAndUndoTakesItAway()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("collide", [TerrainTileCoordinate.Origin], NoiseHeight);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var tiles = CreateTileService(new RecordingTerrainPersistence(), scene, out var undoRedo);
		using var physics = new RigidbodySystem();
		var newTileCenter = new Vector2(TileSize, 0.0f);

		Assert.That(TryRaycastDown(physics, scene, Vector2.Zero, out _), Is.True, "The first query builds the collider.");
		Assert.That(TryRaycastDown(physics, scene, newTileCenter, out _), Is.False);

		Assert.That(tiles.AddTile(scene, GetTerrainEntity(scene), new(1, 0)), Is.EqualTo(TerrainTileEditStatus.Done));

		Assert.That(TryRaycastDown(physics, scene, newTileCenter, out var hit), Is.True, "The new tile collides before the scene is reloaded.");
		Assert.That(hit.Entity, Is.EqualTo(GetTerrainEntity(scene)));

		Assert.That(undoRedo.Undo(), Is.True);

		Assert.That(TryRaycastDown(physics, scene, newTileCenter, out _), Is.False, "Undo takes the tile's collider away too.");
	}

	[Test]
	public void HeightStroke_RaisesTheColliderWhenItEndsAndUndoLowersIt()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();
		var terrainAsset = CreateTiledTerrain("collide", [new(0, 0), new(1, 0)], (_, _) => 10000);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var persistence = new RecordingTerrainPersistence();
		var interactionState = new EditorInteractionState();
		var undoRedo = CreateUndoRedoForScene(interactionState, persistence, scene);
		var service = new TerrainAuthoringService(undoRedo, interactionState, persistence);
		using var physics = new RigidbodySystem();
		var seam = new Vector2(TileSize * 0.5f, 0.0f);

		Assert.That(TryRaycastDown(physics, scene, seam, out var before), Is.True);

		Stroke(service, scene, TerrainBrushOperation.RaiseLower, seam, seam, radiusMeters: 20.0f);

		Assert.That(TryRaycastDown(physics, scene, seam, out var raised), Is.True);
		Assert.That(raised.Point.Y, Is.GreaterThan(before.Point.Y + 0.01f), "Queries see the stroke's heights once it ends.");

		Assert.That(undoRedo.Undo(), Is.True);

		Assert.That(TryRaycastDown(physics, scene, seam, out var undone), Is.True);
		Assert.That(undone.Point.Y, Is.EqualTo(before.Point.Y).Within(0.001f));
	}

	[TestCase(TerrainBrushOperation.RaiseLower)]
	[TestCase(TerrainBrushOperation.Flatten)]
	[TestCase(TerrainBrushOperation.Smooth)]
	public void HeightStroke_WithBrushFarLargerThanTheTerrain_BuffersOnlyTheTerrain(TerrainBrushOperation operation)
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();

		// 1 cm between samples: a buffer for the whole 2000 m brush would hold 160 billion of them.
		var terrainAsset = CreateTiledTerrain("fine", [new(0, 0), new(1, 0)], NoiseHeight);
		terrainAsset.TileSizeMeters = new Vector2(0.08f, 0.08f);
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var service = CreateService(new RecordingTerrainPersistence(), out _);
		var before = CaptureHeights(terrainAsset);

		Stroke(service, scene, operation, Vector2.Zero, Vector2.Zero, radiusMeters: 2000.0f);

		AssertSharedEdgesIdentical(terrainAsset);
		foreach (var tile in terrainAsset.Tiles)
		{
			Assert.That(ReadAllHeights(tile), Is.Not.EqualTo(before[tile.Coordinate]), $"The stroke reaches tile {tile.Coordinate}.");
		}
	}

	[Test]
	public void LayerStroke_WithBrushFarLargerThanTheTerrain_PaintsEveryTexel()
	{
		using var registry = new TestAssetRegistry();
		var assetId = Guid.NewGuid();

		// Large enough layer maps for the stamp to run on several threads.
		var terrainAsset = new TerrainAsset("layers", Samples, Samples, 256, 256)
		{
			TileSizeMeters = new Vector2(TileSize, TileSize),
			HeightScaleMeters = 8.0f
		};
		terrainAsset.AddTile(new TerrainTileCoordinate(0, 0));
		terrainAsset.AddTile(new TerrainTileCoordinate(1, 0));
		registry.Register(assetId, terrainAsset);
		var scene = CreateScene(assetId);
		var service = CreateService(new RecordingTerrainPersistence(), out _);

		Assert.That(service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(2000.0f, 1.0f, 1.0f, 2, null))), Is.True);
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		Assert.That(service.EndStroke(), Is.True);

		foreach (var tile in terrainAsset.Tiles)
		{
			var unpainted = 0;
			for (var y = 0; y < tile.LayerMapHeight; y++)
			{
				for (var x = 0; x < tile.LayerMapWidth; x++)
				{
					if (TexelHasLayer(tile, x, y, 2) == false)
					{
						unpainted++;
					}
				}
			}

			Assert.That(unpainted, Is.Zero, $"Tile {tile.Coordinate}.");
		}
	}

	private static bool TryRaycastDown(RigidbodySystem physics, EditorScene scene, Vector2 localPosition, out PhysicsRaycastHit hit)
	{
		return physics.TryRaycast(
			scene.World,
			new Vector3(localPosition.X, 100.0f, localPosition.Y),
			new Vector3(0.0f, -200.0f, 0.0f),
			out hit);
	}

	private static ushort NoiseHeight(int globalX, int globalY)
	{
		var hash = (uint)((globalX * 73856093) ^ (globalY * 19349663));
		hash ^= hash >> 13;
		hash *= 0x5bd1e995;
		hash ^= hash >> 15;

		return (ushort)(20000 + (hash % 20000));
	}

	/// <summary>A terrain of 9x9-sample, 64 m tiles whose heights come from one function of the global sample.</summary>
	private static TerrainAsset CreateTiledTerrain(string name, TerrainTileCoordinate[] coordinates, Func<int, int, ushort> height)
	{
		var terrainAsset = new TerrainAsset(name, Samples, Samples, 8, 8)
		{
			TileSizeMeters = new Vector2(TileSize, TileSize),
			HeightScaleMeters = 8.0f
		};
		for (var i = 0; i < coordinates.Length; i++)
		{
			var tile = terrainAsset.AddTile(coordinates[i]);
			var (globalX, globalY) = terrainAsset.GetLayout(Vector2.Zero).GetGlobalSample(coordinates[i], 0, 0);
			tile.WriteHeights(0, 0, Samples, Samples, CreateHeights(Samples, Samples, (x, y) => height(globalX + x, globalY + y)));
		}

		return terrainAsset;
	}

	private static ushort[] CreateHeights(int width, int height, Func<int, int, ushort> value)
	{
		var heights = new ushort[width * height];
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				heights[y * width + x] = value(x, y);
			}
		}

		return heights;
	}

	private static void Stroke(
		ITerrainAuthoringService service,
		EditorScene scene,
		TerrainBrushOperation operation,
		Vector2 start,
		Vector2 end,
		float radiusMeters)
	{
		Assert.That(service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.Heightmap,
				operation,
				new TerrainBrushSettings(radiusMeters, 1.0f, 1.0f, 0, FlattenHeightNormalized: 0.1f))), Is.True);
		for (var i = 0; i <= 8; i++)
		{
			var position = Vector2.Lerp(start, end, i / 8.0f);
			service.AppendStamp(new Vector3(position.X, 0.0f, position.Y), 1.0f, new TerrainBrushModifierState(false));
		}

		Assert.That(service.EndStroke(), Is.True);
	}

	private static Dictionary<TerrainTileCoordinate, ushort[]> CaptureHeights(TerrainAsset terrainAsset)
	{
		return terrainAsset.Tiles.ToDictionary(tile => tile.Coordinate, ReadAllHeights);
	}

	private static ushort[] ReadAllHeights(TerrainTile tile)
	{
		var heights = new ushort[tile.HeightmapWidth * tile.HeightmapHeight];
		tile.ReadHeights(0, 0, tile.HeightmapWidth, tile.HeightmapHeight, heights);

		return heights;
	}

	private static bool TexelHasLayer(TerrainTile tile, int x, int y, byte layer)
	{
		var offset = ((y * tile.LayerMapWidth) + x) * 4;
		var indices = tile.LayerIndexMap.MipLevels[0].Data;
		var weights = tile.LayerWeightMap.MipLevels[0].Data;
		for (var i = 0; i < 4; i++)
		{
			if (indices[offset + i] == layer &&
			    weights[offset + i] > 0)
			{
				return true;
			}
		}

		return false;
	}

	private static void AssertSharedEdgesIdentical(TerrainAsset terrainAsset)
	{
		foreach (var tile in terrainAsset.Tiles)
		{
			var last = Samples - 1;
			if (terrainAsset.TryGetTile(tile.Coordinate.Offset(1, 0), out var right))
			{
				for (var i = 0; i < Samples; i++)
				{
					Assert.That(right.ReadHeight(0, i), Is.EqualTo(tile.ReadHeight(last, i)), $"Edge {tile.Coordinate}-{right.Coordinate}, sample {i}.");
				}
			}

			if (terrainAsset.TryGetTile(tile.Coordinate.Offset(0, 1), out var above))
			{
				for (var i = 0; i < Samples; i++)
				{
					Assert.That(above.ReadHeight(i, 0), Is.EqualTo(tile.ReadHeight(i, last)), $"Edge {tile.Coordinate}-{above.Coordinate}, sample {i}.");
				}
			}
		}
	}

	private static TerrainAuthoringService CreateService(ITerrainAssetPersistenceService persistence, out EditorUndoRedoService undoRedo)
	{
		var interactionState = new EditorInteractionState();
		undoRedo = CreateUndoRedo(interactionState, persistence);

		return new TerrainAuthoringService(undoRedo, interactionState, persistence);
	}

	private static TerrainTileAuthoringService CreateTileService(ITerrainAssetPersistenceService persistence, out EditorUndoRedoService undoRedo)
	{
		var interactionState = new EditorInteractionState();
		undoRedo = CreateUndoRedo(interactionState, persistence);

		return new TerrainTileAuthoringService(undoRedo, interactionState, persistence);
	}

	/// <summary>A tile service whose undo replays into <paramref name="scene"/>, as the editor's current scene.</summary>
	private static TerrainTileAuthoringService CreateTileService(
		ITerrainAssetPersistenceService persistence,
		EditorScene scene,
		out EditorUndoRedoService undoRedo)
	{
		var interactionState = new EditorInteractionState();
		undoRedo = CreateUndoRedoForScene(interactionState, persistence, scene);

		return new TerrainTileAuthoringService(undoRedo, interactionState, persistence);
	}

	/// <summary>An undo service whose current scene is <paramref name="scene"/>.</summary>
	private static EditorUndoRedoService CreateUndoRedoForScene(
		IEditorInteractionState interactionState,
		ITerrainAssetPersistenceService persistence,
		EditorScene scene)
	{
		var sceneWorkspace = Substitute.For<IEditorSceneWorkspace>();
		sceneWorkspace.CurrentScene.Returns(scene);

		return new EditorUndoRedoService(
			sceneWorkspace,
			interactionState,
			Substitute.For<IEditorSceneSnapshotService>(),
			Substitute.For<IEditorAssetSnapshotService>(),
			persistence,
			Substitute.For<IEditorPlaySession>());
	}

	/// <summary>Applies undo snapshots to the terrain and records which tiles were saved and which were put back.</summary>
	private sealed class RecordingTerrainPersistence : ITerrainAssetPersistenceService
	{
		public List<TerrainTileCoordinate> Recorded { get; } = new();

		public List<TerrainTileCoordinate> Applied { get; } = new();

		public void RecordPendingTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
		{
			Recorded.AddRange(snapshots.Select(snapshot => snapshot.Coordinate));
		}

		public void ApplyTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
		{
			Applied.AddRange(snapshots.Select(snapshot => snapshot.Coordinate));
			foreach (var group in snapshots.GroupBy(snapshot => snapshot.AssetId))
			{
				AssetDatabase.GetInstance<TerrainAsset>(group.Key)?.ApplyTileSnapshots(group.Select(snapshot => snapshot.CloneMaps()).ToArray());
			}
		}

		public void RecordPendingTerrainHeader(Guid assetId)
		{
		}

		public void SaveDirtyTerrainAssets()
		{
		}
	}
}
