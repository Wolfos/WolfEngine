using System.Numerics;
using System.Text;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

/// <summary>Tiled terrains: the asset model, its files, migration, and sampling and LOD across tile edges.</summary>
public sealed class TerrainTileTests
{
	private string _directory = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_directory = Path.Combine(Path.GetTempPath(), "wolf-terrain-tiles-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_directory);
	}

	[TearDown]
	public void TearDown()
	{
		if (Directory.Exists(_directory))
		{
			Directory.Delete(_directory, recursive: true);
		}
	}

	[Test]
	public void TileCoordinate_FileStemRoundTripsNegativeCoordinates()
	{
		var coordinate = new TerrainTileCoordinate(3, -2);

		Assert.That(coordinate.FileStem, Is.EqualTo("x3_y-2"));
		Assert.That(TerrainTileCoordinate.TryParse("x3_y-2", out var parsed), Is.True);
		Assert.That(parsed, Is.EqualTo(coordinate));
		Assert.That(TerrainTileCoordinate.TryParse("x-11_y0", out var negative), Is.True);
		Assert.That(negative, Is.EqualTo(new TerrainTileCoordinate(-11, 0)));
		Assert.That(TerrainTileCoordinate.TryParse("3_-2", out _), Is.False);
		Assert.That(TerrainTileCoordinate.TryParse("x3_yb", out _), Is.False);
	}

	[Test]
	public void Layout_MapsLocalPositionsToTilesCentredOnTheOrigin()
	{
		var layout = new TerrainTileLayout(new Vector2(100.0f, 50.0f), 5, 5, 4, 4);

		Assert.That(layout.GetTileAt(new Vector2(0.0f, 0.0f)), Is.EqualTo(TerrainTileCoordinate.Origin));
		Assert.That(layout.GetTileAt(new Vector2(-49.0f, 24.0f)), Is.EqualTo(TerrainTileCoordinate.Origin));
		Assert.That(layout.GetTileAt(new Vector2(51.0f, -26.0f)), Is.EqualTo(new TerrainTileCoordinate(1, -1)));
		Assert.That(layout.GetTileMinCorner(new TerrainTileCoordinate(-2, 3)), Is.EqualTo(new Vector2(-250.0f, 125.0f)));

		Span<TerrainTileCoordinate> candidates = stackalloc TerrainTileCoordinate[4];
		var count = layout.GetTileCandidatesAt(new Vector2(50.0f, 25.0f), candidates, 0.0f);
		Assert.That(count, Is.EqualTo(4));
		Assert.That(candidates.ToArray(), Does.Contain(TerrainTileCoordinate.Origin));
	}

	[Test]
	public void Layout_EdgeSamplesBelongToEveryTileOnTheEdge()
	{
		var layout = new TerrainTileLayout(new Vector2(64.0f), 5, 5, 4, 4);
		Span<(TerrainTileCoordinate Tile, int SampleX, int SampleY)> owners = stackalloc (TerrainTileCoordinate, int, int)[4];

		Assert.That(layout.GetTilesStoringGlobalSample(2, 1, owners), Is.EqualTo(1));
		Assert.That(layout.GetTilesStoringGlobalSample(4, 1, owners), Is.EqualTo(2));
		Assert.That(owners[0], Is.EqualTo((new TerrainTileCoordinate(1, 0), 0, 1)));
		Assert.That(owners[1], Is.EqualTo((new TerrainTileCoordinate(0, 0), 4, 1)));
		Assert.That(layout.GetTilesStoringGlobalSample(-4, -4, owners), Is.EqualTo(4));
		Assert.That(owners[0], Is.EqualTo((new TerrainTileCoordinate(-1, -1), 0, 0)));
		Assert.That(layout.GetTileStoringGlobalLayerTexel(-1, 4), Is.EqualTo((new TerrainTileCoordinate(-1, 1), 3, 0)));
	}

	[Test]
	public void Asset_RejectsTilesOfAnotherResolutionAndDuplicates()
	{
		var terrain = new TerrainAsset("Grid", 5, 5, 4, 4);
		terrain.AddTile(TerrainTileCoordinate.Origin);
		var otherResolution = TerrainAsset.CreateDefault("Other", 9, 9, 4, 4).GetTile(TerrainTileCoordinate.Origin);

		Assert.That(() => terrain.AddTile(TerrainTileCoordinate.Origin), Throws.InvalidOperationException);
		Assert.That(
			() => terrain.AddTile(new TerrainTileCoordinate(1, 0), otherResolution.Heightmap, otherResolution.LayerIndexMap, otherResolution.LayerWeightMap),
			Throws.InvalidOperationException);
	}

	[Test]
	public void Asset_KeepsTilesRowByRowAndBumpsRevisionOnTileSetChanges()
	{
		var terrain = new TerrainAsset("Grid", 5, 5, 4, 4);
		var revision = terrain.Revision;
		terrain.AddTile(new TerrainTileCoordinate(2, 1));
		terrain.AddTile(new TerrainTileCoordinate(-3, -1));
		terrain.AddTile(new TerrainTileCoordinate(0, 1));

		Assert.That(terrain.Revision, Is.GreaterThan(revision));
		Assert.That(
			terrain.Tiles.Select(tile => tile.Coordinate),
			Is.EqualTo(new[] { new TerrainTileCoordinate(-3, -1), new TerrainTileCoordinate(0, 1), new TerrainTileCoordinate(2, 1) }));
		Assert.That(terrain.TryGetTileBounds(out var min, out var max), Is.True);
		Assert.That(min, Is.EqualTo(new TerrainTileCoordinate(-3, -1)));
		Assert.That(max, Is.EqualTo(new TerrainTileCoordinate(2, 1)));

		var beforeRemove = terrain.Revision;
		Assert.That(terrain.RemoveTile(new TerrainTileCoordinate(0, 1)), Is.True);
		Assert.That(terrain.RemoveTile(new TerrainTileCoordinate(0, 1)), Is.False);
		Assert.That(terrain.Revision, Is.GreaterThan(beforeRemove));
		Assert.That(terrain.TileCount, Is.EqualTo(2));
	}

	[Test]
	public void Files_RoundTripNegativeAndNonContiguousTiles()
	{
		var layerSetId = Guid.NewGuid();
		var terrain = CreateTerrain(
			"Forest",
			[new TerrainTileCoordinate(3, -2), new TerrainTileCoordinate(-1, 0), new TerrainTileCoordinate(0, 0)],
			(x, y) => (ushort)(((x * 7919) + (y * 104729)) & 0xFFFF));
		terrain.TileSizeMeters = new Vector2(1000.0f, 1000.0f);
		terrain.HeightScaleMeters = 600.0f;
		terrain.LayerSet = new AssetRef<TerrainLayerSet> { NodeId = layerSetId };
		PaintLayer(terrain.GetTile(new TerrainTileCoordinate(3, -2)), 2, 1, 3, 200);
		var path = Path.Combine(_directory, "Forest" + TerrainAsset.FileExtension);

		TerrainAssetSerializer.Write(path, terrain);
		var loaded = TerrainAssetSerializer.Read(path, "Forest");

		Assert.That(File.Exists(Path.Combine(_directory, "Forest.tiles", "x3_y-2.terraintile")), Is.True);
		Assert.That(File.Exists(Path.Combine(_directory, "Forest.tiles", "x-1_y0.terraintile")), Is.True);
		Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(path)), Does.Contain("\"x3_y-2\""));
		Assert.That(loaded.TileSizeMeters, Is.EqualTo(new Vector2(1000.0f, 1000.0f)));
		Assert.That(loaded.HeightScaleMeters, Is.EqualTo(600.0f));
		Assert.That(loaded.LayerSet.NodeId, Is.EqualTo(layerSetId));
		Assert.That(loaded.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(terrain.Tiles.Select(tile => tile.Coordinate)));
		for (var i = 0; i < terrain.TileCount; i++)
		{
			AssertSameMaps(terrain.Tiles[i], loaded.Tiles[i]);
		}
	}

	[Test]
	public void Files_RemovingATileDeletesOnlyItsFile()
	{
		var terrain = CreateTerrain("Grid", [TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0)], (_, _) => 100);
		var path = Path.Combine(_directory, "Grid" + TerrainAsset.FileExtension);
		TerrainAssetSerializer.Write(path, terrain);
		var foliagePath = Path.Combine(_directory, "Grid.tiles", "x1_y0.foliage");
		File.WriteAllBytes(foliagePath, [1, 2, 3]);

		terrain.RemoveTile(new TerrainTileCoordinate(1, 0));
		TerrainAssetSerializer.Write(path, terrain);

		Assert.That(File.Exists(TerrainAssetSerializer.GetTilePath(path, new TerrainTileCoordinate(1, 0))), Is.False);
		Assert.That(File.Exists(TerrainAssetSerializer.GetTilePath(path, TerrainTileCoordinate.Origin)), Is.True);
		Assert.That(File.Exists(foliagePath), Is.False, "Writing a whole terrain writes its foliage too, so a tile without foliage keeps no foliage file.");
		Assert.That(TerrainAssetSerializer.Read(path, "Grid").TileCount, Is.EqualTo(1));
	}

	[Test]
	public void Files_InputsHashChangesWhenOnlyATileFileChanges()
	{
		var terrain = CreateTerrain("Grid", [TerrainTileCoordinate.Origin], (_, _) => 100);
		var path = Path.Combine(_directory, "Grid" + TerrainAsset.FileExtension);
		TerrainAssetSerializer.Write(path, terrain);
		var before = TerrainAssetSerializer.ComputeInputsHash(path);

		var tile = terrain.GetTile(TerrainTileCoordinate.Origin);
		tile.WriteHeights(0, 0, 1, 1, [ushort.MaxValue]);
		TerrainAssetSerializer.WriteTile(path, tile);
		File.SetLastWriteTimeUtc(TerrainAssetSerializer.GetTilePath(path, TerrainTileCoordinate.Origin), DateTime.UtcNow.AddMinutes(1));

		Assert.That(TerrainAssetSerializer.ComputeInputsHash(path), Is.Not.EqualTo(before));
	}

	[Test]
	public void Migration_OneHeightmapFileLoadsAsTheOriginTileWithIdenticalMaps()
	{
		var heights = new ushort[9 * 9];
		for (var i = 0; i < heights.Length; i++)
		{
			heights[i] = (ushort)(i * 811);
		}

		var indexMip = new TextureMipData(4, 4, Enumerable.Range(0, 64).Select(value => (byte)(value % 5)).ToArray());
		var weightMip = new TextureMipData(4, 4, Enumerable.Range(0, 64).Select(value => (byte)(value * 3)).ToArray());
		var legacyPath = Path.Combine(_directory, "Legacy" + TerrainAsset.FileExtension);
		File.WriteAllBytes(legacyPath, WriteLegacyTerrain(9, heights, indexMip, weightMip));

		Assert.That(TerrainAssetSerializer.IsLegacyFormat(legacyPath), Is.True);
		var migrated = TerrainAssetSerializer.Read(legacyPath, "Legacy");

		Assert.That(migrated.TileCount, Is.EqualTo(1));
		Assert.That(migrated.HasTileSize, Is.False, "A migrated terrain keeps taking its size from the component.");
		Assert.That(migrated.HeightScaleMeters, Is.Zero);
		var tile = migrated.GetTile(TerrainTileCoordinate.Origin);
		var readBack = new ushort[heights.Length];
		tile.ReadHeights(0, 0, 9, 9, readBack);
		Assert.That(readBack, Is.EqualTo(heights));
		Assert.That(tile.LayerIndexMap.MipLevels[0].Data, Is.EqualTo(indexMip.Data));
		Assert.That(tile.LayerWeightMap.MipLevels[0].Data, Is.EqualTo(weightMip.Data));

		TerrainAssetSerializer.Write(legacyPath, migrated);
		Assert.That(TerrainAssetSerializer.IsLegacyFormat(legacyPath), Is.False);
		var rewritten = TerrainAssetSerializer.Read(legacyPath, "Legacy");
		AssertSameMaps(tile, rewritten.GetTile(TerrainTileCoordinate.Origin));
	}

	[Test]
	public void Migration_SingleTileTerrainSamplesExactlyAsTheOneHeightmapTerrainDid()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Hill", [TerrainTileCoordinate.Origin], (x, y) => (ushort)((x * 3000) + (y * 1700)));
		var component = CreateComponent(registry.Add(terrain), new Vector2(64.0f, 32.0f), 16.0f, 64.0f);
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureSampling(component), Is.True);

		var tile = terrain.GetTile(TerrainTileCoordinate.Origin);
		for (var z = -16.0f; z <= 16.0f; z += 3.7f)
		{
			for (var x = -32.0f; x <= 32.0f; x += 5.3f)
			{
				Assert.That(runtime.TrySampleLocalSurface(x, z, out var point, out _), Is.True);
				Assert.That(point.Y, Is.EqualTo(SampleLikeOneHeightmap(tile, new Vector2(64.0f, 32.0f), 16.0f, x, z)).Within(1e-4f));
			}
		}

		Assert.That(runtime.TrySampleLocalSurface(32.01f, 0.0f, out _, out _), Is.False);
	}

	[Test]
	public void VirtualHeightfield_WritesBothCopiesOfASharedEdge()
	{
		var terrain = CreateTerrain(
			"Grid",
			[TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0), new TerrainTileCoordinate(0, 1), new TerrainTileCoordinate(1, 1)],
			(_, _) => 0);
		var values = Enumerable.Repeat((ushort)4242, 3 * 3).ToArray();

		var touched = terrain.WriteHeightRegion(3, 3, 3, 3, values);

		Assert.That(touched, Has.Count.EqualTo(4), "A write around the shared corner changes all four tiles.");
		Assert.That(terrain.GetTile(TerrainTileCoordinate.Origin).ReadHeight(4, 4), Is.EqualTo(4242));
		Assert.That(terrain.GetTile(new TerrainTileCoordinate(1, 0)).ReadHeight(0, 4), Is.EqualTo(4242));
		Assert.That(terrain.GetTile(new TerrainTileCoordinate(0, 1)).ReadHeight(4, 0), Is.EqualTo(4242));
		Assert.That(terrain.GetTile(new TerrainTileCoordinate(1, 1)).ReadHeight(0, 0), Is.EqualTo(4242));

		var readBack = new ushort[9];
		Assert.That(terrain.ReadHeightRegion(3, 3, 3, 3, readBack), Is.EqualTo(9));
		Assert.That(readBack, Is.EqualTo(values));
		Assert.That(terrain.ReadHeightRegion(100, 100, 1, 1, readBack, missingValue: 7), Is.Zero);
		Assert.That(readBack[0], Is.EqualTo(7));
	}

	[Test]
	public void Sampling_IsContinuousAcrossATileEdge()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain(
			"Grid",
			[TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0)],
			(x, y) => (ushort)(10000 + (x * 1500) + (y * 700)));
		terrain.TileSizeMeters = new Vector2(64.0f, 64.0f);
		terrain.HeightScaleMeters = 32.0f;
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 1.0f, 32.0f);
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureSampling(component), Is.True);

		// Heights rise linearly along X across both tiles, so a query either side of the edge at x = 32 m reads the
		// same plane, and the edge normal, which samples the neighbour, matches the plane's.
		for (var z = -30.0f; z <= 30.0f; z += 7.5f)
		{
			Assert.That(runtime.TrySampleLocalSurface(31.999f, z, out var left, out var leftNormal), Is.True);
			Assert.That(runtime.TrySampleLocalSurface(32.001f, z, out var right, out var rightNormal), Is.True);
			Assert.That(runtime.TrySampleLocalSurface(32.0f, z, out var onEdge, out var edgeNormal), Is.True);
			Assert.That(right.Y - left.Y, Is.EqualTo(0.0f).Within(0.01f));
			Assert.That(onEdge.Y, Is.EqualTo(PlaneHeight(32.0f, z)).Within(1e-3f));
			Assert.That(Vector3.Distance(leftNormal, rightNormal), Is.LessThan(1e-3f));
			Assert.That(Vector3.Distance(edgeNormal, PlaneNormal()), Is.LessThan(1e-3f));
		}

		Assert.That(runtime.LocalAreaMin, Is.EqualTo(new Vector2(-32.0f, -32.0f)));
		Assert.That(runtime.LocalAreaMax, Is.EqualTo(new Vector2(96.0f, 32.0f)));

		static float PlaneHeight(float x, float z)
		{
			// A sample every 16 m: global sample = (local + 32) / 16.
			var gx = (x + 32.0f) / 16.0f;
			var gy = (z + 32.0f) / 16.0f;
			return (10000.0f + gx * 1500.0f + gy * 700.0f) / 65535.0f * 32.0f;
		}

		static Vector3 PlaneNormal()
		{
			var slopeX = 1500.0f / 65535.0f * 32.0f / 16.0f;
			var slopeZ = 700.0f / 65535.0f * 32.0f / 16.0f;
			return Vector3.Normalize(new Vector3(-slopeX, 1.0f, -slopeZ));
		}
	}

	[Test]
	public void Sampling_FindsNonContiguousTilesAndLeavesGapsOpen()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Islands", [new TerrainTileCoordinate(-2, 0), new TerrainTileCoordinate(1, 1)], (_, _) => 32768);
		terrain.TileSizeMeters = new Vector2(10.0f, 10.0f);
		terrain.HeightScaleMeters = 2.0f;
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 1.0f, 10.0f);
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureSampling(component), Is.True);

		Assert.That(runtime.TrySampleLocalSurface(-20.0f, 0.0f, out var first, out _), Is.True);
		Assert.That(runtime.TrySampleLocalSurface(10.0f, 10.0f, out var second, out _), Is.True);
		Assert.That(runtime.TrySampleLocalSurface(0.0f, 0.0f, out _, out _), Is.False);
		Assert.That(first.Y, Is.EqualTo(1.0f).Within(1e-3f));
		Assert.That(second.Y, Is.EqualTo(1.0f).Within(1e-3f));
		Assert.That(runtime.TryRaycast(Matrix4x4.Identity, new Vector3(10.0f, 5.0f, 10.0f), new Vector3(0.0f, -10.0f, 0.0f), out var hit), Is.True);
		Assert.That(hit.Point.Y, Is.EqualTo(1.0f).Within(1e-3f));
		Assert.That(runtime.TryRaycast(Matrix4x4.Identity, new Vector3(0.0f, 5.0f, 0.0f), new Vector3(0.0f, -10.0f, 0.0f), out _), Is.False);
	}

	[Test]
	public void Chunks_UseGlobalCoordinatesAndStayInsideTheirTile()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Grid", [new TerrainTileCoordinate(-1, 0), TerrainTileCoordinate.Origin], (_, _) => 0);
		terrain.TileSizeMeters = new Vector2(64.0f, 64.0f);
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 8.0f, 32.0f);
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		Assert.That(runtime.Chunks, Has.Count.EqualTo(8));
		Assert.That(
			runtime.Chunks.Select(chunk => chunk.ChunkX).Distinct().Order(),
			Is.EqualTo(new[] { -2, -1, 0, 1 }));
		foreach (var chunk in runtime.Chunks)
		{
			var tileMin = runtime.TileLayout.GetTileMinCorner(chunk.Tile);
			var originSize = chunk.InstanceData.ChunkOriginSize;
			Assert.That(originSize.X, Is.GreaterThanOrEqualTo(tileMin.X - 1e-4f));
			Assert.That(originSize.X + originSize.Z, Is.LessThanOrEqualTo(tileMin.X + 64.0f + 1e-4f));
			Assert.That(chunk.ChunkX >> 1, Is.EqualTo(chunk.Tile.X), "Two chunks per tile side, numbered on from the tile's.");
		}
	}

	[Test]
	public void Lod_NeighbourClampReachesAcrossATileEdge()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Grid", [TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0)], (_, _) => 0);
		terrain.TileSizeMeters = new Vector2(64.0f, 64.0f);
		terrain.HeightScaleMeters = 1.0f;
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 1.0f, 32.0f);
		component.LodCount = 5;
		component.LodDistancesMeters = [1.0f, 2.0f, 3.0f, 4.0f];
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		// Chunks of the bottom row sit at x = -16, 16 (tile 0) and 48, 80 (tile 1). A camera over 48 puts that chunk at
		// level 0 and its neighbour across the tile edge, whose near side is 16 m away, at level 4 before the clamp.
		var camera = new Vector3(48.0f, 0.5f, -16.0f);
		var lods = runtime.SelectChunkLods(Matrix4x4.Identity, camera);
		var acrossEdge = FindChunk(runtime, 1, 0);
		var nearCamera = FindChunk(runtime, 2, 0);

		Assert.That(runtime.Chunks[acrossEdge].Tile, Is.EqualTo(TerrainTileCoordinate.Origin));
		Assert.That(runtime.Chunks[nearCamera].Tile, Is.EqualTo(new TerrainTileCoordinate(1, 0)));
		Assert.That(lods[nearCamera], Is.EqualTo(0));
		Assert.That(lods[acrossEdge], Is.EqualTo(1));
		for (var i = 0; i < runtime.Chunks.Count; i++)
		{
			for (var j = 0; j < runtime.Chunks.Count; j++)
			{
				var dx = Math.Abs(runtime.Chunks[i].ChunkX - runtime.Chunks[j].ChunkX);
				var dy = Math.Abs(runtime.Chunks[i].ChunkY - runtime.Chunks[j].ChunkY);
				if (dx + dy == 1)
				{
					Assert.That(Math.Abs(lods[i] - lods[j]), Is.LessThanOrEqualTo(1));
				}
			}
		}
	}

	[Test]
	public void Lod_DistanceIsToTheGroundWhateverTheHeightScale()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Tall", [TerrainTileCoordinate.Origin], (_, _) => 0);
		terrain.TileSizeMeters = new Vector2(512.0f, 512.0f);
		terrain.HeightScaleMeters = 600.0f;
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 1.0f, 64.0f);
		component.LodCount = 3;
		component.LodDistancesMeters = [120.0f, 320.0f];
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		// Over the first column of chunks, so the near side of column n is 64 n - 32 m away.
		var ground = runtime.SelectChunkLods(Matrix4x4.Identity, new Vector3(-224.0f, 2.0f, -224.0f));
		var expected = new[] { 0, 0, 0, 1, 1, 1, 2, 2 };
		for (var column = 0; column < expected.Length; column++)
		{
			Assert.That(ground[FindChunk(runtime, column, 0)], Is.EqualTo(expected[column]), $"Column {column}.");
		}

		// Half the height scale up is far above this ground.
		var high = runtime.SelectChunkLods(Matrix4x4.Identity, new Vector3(-224.0f, 300.0f, -224.0f));
		Assert.That(high[FindChunk(runtime, 0, 0)], Is.EqualTo(1));
	}

	[TestCase(new[] { 0.0f, 10.0f }, new[] { 1.0f, 10.0f })]
	[TestCase(new[] { -5.0f, -5.0f }, new[] { 1.0f, 2.0f })]
	[TestCase(new[] { 50.0f, 10.0f }, new[] { 50.0f, 51.0f })]
	[TestCase(new[] { 50.0f, 50.0f }, new[] { 50.0f, 51.0f })]
	[TestCase(new[] { 50.0f, 50.5f }, new[] { 50.0f, 50.5f })]
	[TestCase(new[] { float.NaN, float.NaN }, new[] { 1.0f, 2.0f })]
	[TestCase(new[] { 50.0f }, new[] { 50.0f, 320.0f })]
	[TestCase(new[] { 500.0f }, new[] { 500.0f, 501.0f })]
	[TestCase(new float[0], new[] { 120.0f, 320.0f })]
	[TestCase(new[] { 5.0f, 10.0f, 15.0f }, new[] { 5.0f, 10.0f })]
	public void LodDistances_AreCorrectedAsLittleAsPossible(float[] entered, float[] expected)
	{
		var component = new TerrainComponent
		{
			LodCount = 3,
			LodDistancesMeters = entered
		};

		Assert.That(component.GetResolvedLodDistancesMeters(), Is.EqualTo(expected));
	}

	[Test]
	public void Lod_DistanceIsInWorldMetres()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Scaled", [TerrainTileCoordinate.Origin], (_, _) => 0);
		terrain.TileSizeMeters = new Vector2(64.0f, 64.0f);
		terrain.HeightScaleMeters = 600.0f;
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 1.0f, 64.0f);
		component.LodCount = 2;
		component.LodDistancesMeters = [10.0f];
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		// Scaled by 2 and moved, the tile spans x = 936 to 1064.
		var world = Matrix4x4.CreateScale(2.0f) * Matrix4x4.CreateTranslation(1000.0f, 50.0f, 0.0f);
		Assert.That(runtime.SelectChunkLods(world, new Vector3(1073.0f, 50.0f, 0.0f))[0], Is.EqualTo(0));
		Assert.That(runtime.SelectChunkLods(world, new Vector3(1075.0f, 50.0f, 0.0f))[0], Is.EqualTo(1));
	}

	[Test]
	public void ChunkSurfaceBounds_FollowTheChunksOwnSamplesAndTheirEdits()
	{
		using var registry = new TerrainTestAssets();
		// Two chunks per side of a 5-sample tile, so the left chunks span columns 0 to 2.
		var terrain = CreateTerrain("Slope", [TerrainTileCoordinate.Origin], (x, _) => (ushort)(x * 6553.5f * 2.0f));
		terrain.TileSizeMeters = new Vector2(64.0f, 64.0f);
		terrain.HeightScaleMeters = 100.0f;
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 1.0f, 32.0f);
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		var left = runtime.Chunks[FindChunk(runtime, 0, 0)];
		var right = runtime.Chunks[FindChunk(runtime, 1, 0)];
		Assert.That(left.LocalSurfaceMin, Is.EqualTo(new Vector3(-32.0f, 0.0f, -32.0f)));
		Assert.That(left.LocalSurfaceMax.X, Is.EqualTo(0.0f).Within(1e-3f));
		Assert.That(left.LocalSurfaceMax.Y, Is.EqualTo(40.0f).Within(0.01f));
		Assert.That(right.LocalSurfaceMin.Y, Is.EqualTo(40.0f).Within(0.01f));
		Assert.That(right.LocalSurfaceMax.Y, Is.EqualTo(80.0f).Within(0.01f));

		terrain.GetTile(TerrainTileCoordinate.Origin).WriteHeights(0, 0, 1, 1, [ushort.MaxValue]);
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		left = runtime.Chunks[FindChunk(runtime, 0, 0)];
		right = runtime.Chunks[FindChunk(runtime, 1, 0)];
		Assert.That(left.LocalSurfaceMax.Y, Is.EqualTo(100.0f).Within(0.01f));
		Assert.That(right.LocalSurfaceMax.Y, Is.EqualTo(80.0f).Within(0.01f));
	}

	[Test]
	public void ChunkSurfaceBounds_FollowTheHeightScale()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Flat", [TerrainTileCoordinate.Origin], (_, _) => ushort.MaxValue);
		var component = CreateComponent(registry.Add(terrain), new Vector2(64.0f), 10.0f, 64.0f);
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureBuilt(component), Is.True);
		Assert.That(runtime.Chunks[0].LocalSurfaceMax.Y, Is.EqualTo(10.0f).Within(1e-3f));

		component.HeightScaleMeters = 30.0f;
		Assert.That(runtime.EnsureBuilt(component), Is.True);
		Assert.That(runtime.Chunks[0].LocalSurfaceMin.Y, Is.EqualTo(30.0f).Within(1e-3f));
		Assert.That(runtime.Chunks[0].LocalSurfaceMax.Y, Is.EqualTo(30.0f).Within(1e-3f));
	}

	[Test]
	public void DrawTileSet_IsReusedUntilATileTextureChanges()
	{
		using var registry = new TerrainTestAssets();
		var terrain = CreateTerrain("Grid", [TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0)], (_, _) => 0);
		terrain.TileSizeMeters = new Vector2(64.0f, 64.0f);
		var component = CreateComponent(registry.Add(terrain), new Vector2(1.0f), 8.0f, 64.0f);
		var runtime = new TerrainRuntimeData();
		var scheduler = Moq.Mock.Of<IRenderResourceScheduler>();
		var material = new Material("__terrain__");
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		var first = new List<TerrainChunkDrawRecord>();
		runtime.CollectChunkDrawRecords(scheduler, material, Vector3.Zero, Matrix4x4.Identity, first);
		var second = new List<TerrainChunkDrawRecord>();
		runtime.CollectChunkDrawRecords(scheduler, material, Vector3.Zero, Matrix4x4.Identity, second);
		terrain.GetTile(new TerrainTileCoordinate(1, 0)).WriteHeights(0, 0, 1, 1, [1000]);
		Assert.That(runtime.EnsureBuilt(component), Is.True);
		var third = new List<TerrainChunkDrawRecord>();
		runtime.CollectChunkDrawRecords(scheduler, material, Vector3.Zero, Matrix4x4.Identity, third);

		var tileSet = first[0].Surface.TileSet;
		Assert.That(tileSet.Tiles, Has.Count.EqualTo(2));
		Assert.That(tileSet.GridMin, Is.EqualTo(TerrainTileCoordinate.Origin));
		Assert.That((tileSet.GridWidth, tileSet.GridHeight), Is.EqualTo((2, 1)));
		Assert.That(first.All(record => ReferenceEquals(record.Surface.TileSet, tileSet)), Is.True);
		Assert.That(second[0].Surface.TileSet, Is.SameAs(tileSet));
		Assert.That(third[0].Surface.TileSet, Is.Not.SameAs(tileSet));
		Assert.That(first.Select(record => record.RayTracingChunk.Tile).Distinct().Count(), Is.EqualTo(2));
	}

	[Test]
	public void Cook_RoundTripsTilesAndBuildsVertexCentredHeightLevels()
	{
		var terrain = CreateTerrain(
			"Cooked",
			[new TerrainTileCoordinate(-1, 2), TerrainTileCoordinate.Origin],
			(x, y) => (ushort)((x * 977) ^ (y * 3301)),
			heightResolution: 33,
			layerResolution: 8);
		terrain.TileSizeMeters = new Vector2(250.0f, 250.0f);
		terrain.HeightScaleMeters = 90.0f;

		var cooked = TerrainCookedSerializer.Cook(terrain);
		using var stream = new MemoryStream(cooked, false);
		var loaded = TerrainCookedSerializer.Read(stream, "Cooked");

		Assert.That(loaded.TileSizeMeters, Is.EqualTo(terrain.TileSizeMeters));
		Assert.That(loaded.HeightScaleMeters, Is.EqualTo(90.0f));
		Assert.That(loaded.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(terrain.Tiles.Select(tile => tile.Coordinate)));
		for (var i = 0; i < terrain.TileCount; i++)
		{
			AssertSameMaps(terrain.Tiles[i], loaded.Tiles[i]);
			Assert.That(loaded.Tiles[i].LayerIndexMap.MipCount, Is.EqualTo(4));
		}

		var levels = TerrainCookedSerializer.BuildHeightLevels(terrain.Tiles[0].Heightmap.MipLevels[0]);
		Assert.That(levels.Select(level => level.Width), Is.EqualTo(new[] { 33, 17 }));
		Assert.That(ReadR16(levels[1], 16, 16), Is.EqualTo(terrain.Tiles[0].ReadHeight(32, 32)), "The corner sample is kept at every level.");
		Assert.That(ReadR16(levels[1], 3, 5), Is.EqualTo(terrain.Tiles[0].ReadHeight(6, 10)));
	}

	[Test]
	public void Snapshots_RestoreRemovedTilesAndRemoveAddedOnes()
	{
		var assetId = Guid.NewGuid();
		var terrain = CreateTerrain("Grid", [TerrainTileCoordinate.Origin], (_, _) => 500);
		var beforeAdd = terrain.CaptureTileSnapshot(assetId, new TerrainTileCoordinate(1, 0));
		var originBefore = terrain.CaptureTileSnapshot(assetId, TerrainTileCoordinate.Origin);

		terrain.AddTile(new TerrainTileCoordinate(1, 0));
		terrain.RemoveTile(TerrainTileCoordinate.Origin);
		terrain.ApplyTileSnapshots([beforeAdd, originBefore]);

		Assert.That(beforeAdd.Exists, Is.False);
		Assert.That(terrain.ContainsTile(new TerrainTileCoordinate(1, 0)), Is.False);
		Assert.That(terrain.ContainsTile(TerrainTileCoordinate.Origin), Is.True);
		Assert.That(terrain.GetTile(TerrainTileCoordinate.Origin).ReadHeight(2, 2), Is.EqualTo(500));
	}

	private static TerrainAsset CreateTerrain(
		string name,
		IReadOnlyList<TerrainTileCoordinate> tiles,
		Func<int, int, ushort> globalHeight,
		int heightResolution = 5,
		int layerResolution = 4)
	{
		var terrain = new TerrainAsset(name, heightResolution, heightResolution, layerResolution, layerResolution);
		var span = heightResolution - 1;
		for (var i = 0; i < tiles.Count; i++)
		{
			var tile = terrain.AddTile(tiles[i]);
			var heights = new ushort[heightResolution * heightResolution];
			for (var y = 0; y < heightResolution; y++)
			{
				for (var x = 0; x < heightResolution; x++)
				{
					heights[y * heightResolution + x] = globalHeight(tiles[i].X * span + x, tiles[i].Y * span + y);
				}
			}

			tile.WriteHeights(0, 0, heightResolution, heightResolution, heights);
		}

		return terrain;
	}

	private static TerrainComponent CreateComponent(Guid terrainAssetId, Vector2 worldSize, float heightScale, float chunkSize)
	{
		return new TerrainComponent
		{
			TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainAssetId },
			WorldSizeMeters = worldSize,
			HeightScaleMeters = heightScale,
			ChunkSizeMeters = chunkSize,
			LodCount = 1,
			Lod0ResolutionInQuads = 4,
			RayTracingResolutionInQuads = 4,
			LodDistancesMeters = []
		};
	}

	private static int FindChunk(TerrainRuntimeData runtime, int chunkX, int chunkY)
	{
		for (var i = 0; i < runtime.Chunks.Count; i++)
		{
			if (runtime.Chunks[i].ChunkX == chunkX &&
			    runtime.Chunks[i].ChunkY == chunkY)
			{
				return i;
			}
		}

		throw new InvalidOperationException($"No chunk ({chunkX}, {chunkY}).");
	}

	private static void PaintLayer(TerrainTile tile, int x, int y, byte layer, byte weight)
	{
		var indices = new byte[] { layer, 0, 0, 0 };
		var weights = new byte[] { weight, (byte)(255 - weight), 0, 0 };
		tile.WriteLayers(x, y, 1, 1, indices, weights);
	}

	/// <summary>Barycentric sampling as a terrain of one heightmap did it, centred on the origin.</summary>
	private static float SampleLikeOneHeightmap(TerrainTile tile, Vector2 worldSize, float heightScale, float localX, float localZ)
	{
		var width = tile.HeightmapWidth;
		var height = tile.HeightmapHeight;
		var sampleX = Math.Clamp(((localX + worldSize.X * 0.5f) / worldSize.X) * (width - 1), 0.0f, width - 1);
		var sampleZ = Math.Clamp(((localZ + worldSize.Y * 0.5f) / worldSize.Y) * (height - 1), 0.0f, height - 1);
		var cellX = Math.Min((int)MathF.Floor(sampleX), width - 2);
		var cellZ = Math.Min((int)MathF.Floor(sampleZ), height - 2);
		var tx = Math.Clamp(sampleX - cellX, 0.0f, 1.0f);
		var tz = Math.Clamp(sampleZ - cellZ, 0.0f, 1.0f);
		float H(int x, int z) => tile.ReadHeight(x, z) / 65535.0f * heightScale;
		if (tx + tz <= 1.0f)
		{
			return H(cellX, cellZ) * (1.0f - tx - tz) + H(cellX, cellZ + 1) * tz + H(cellX + 1, cellZ) * tx;
		}

		return H(cellX + 1, cellZ) * (1.0f - tz) + H(cellX, cellZ + 1) * (1.0f - tx) + H(cellX + 1, cellZ + 1) * (tx + tz - 1.0f);
	}

	private static void AssertSameMaps(TerrainTile expected, TerrainTile actual)
	{
		Assert.That(actual.Coordinate, Is.EqualTo(expected.Coordinate));
		Assert.That(actual.Heightmap.MipLevels[0].Data, Is.EqualTo(expected.Heightmap.MipLevels[0].Data));
		Assert.That(actual.LayerIndexMap.MipLevels[0].Data, Is.EqualTo(expected.LayerIndexMap.MipLevels[0].Data));
		Assert.That(actual.LayerWeightMap.MipLevels[0].Data, Is.EqualTo(expected.LayerWeightMap.MipLevels[0].Data));
		Assert.That(actual.LayerWeightMap.MipCount, Is.EqualTo(expected.LayerWeightMap.MipCount));
	}

	private static ushort ReadR16(TextureMipData mip, int x, int y)
	{
		var offset = ((y * mip.Width) + x) * 2;
		return (ushort)(mip.Data[offset] | (mip.Data[offset + 1] << 8));
	}

	/// <summary>The one-heightmap format terrains were saved in before tiles.</summary>
	private static byte[] WriteLegacyTerrain(int heightResolution, ushort[] heights, TextureMipData indexMip, TextureMipData weightMip)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write("WETR"u8);
		writer.Write(1);
		var heightBytes = new byte[heights.Length * 2];
		for (var i = 0; i < heights.Length; i++)
		{
			heightBytes[i * 2] = (byte)heights[i];
			heightBytes[i * 2 + 1] = (byte)(heights[i] >> 8);
		}

		WriteTexture(TextureFormat.R16Unorm, [new TextureMipData(heightResolution, heightResolution, heightBytes)]);
		var mips = TerrainLayerMapUtility.GenerateLayerMipChain(indexMip, weightMip);
		WriteTexture(TextureFormat.Rgba8Uint, [indexMip, ..mips.Indices.Skip(1)]);
		WriteTexture(TextureFormat.Rgba8Unorm, [weightMip, ..mips.Weights.Skip(1)]);
		writer.Flush();

		return stream.ToArray();

		void WriteTexture(TextureFormat format, TextureMipData[] mipLevels)
		{
			writer.Write(mipLevels[0].Width);
			writer.Write(mipLevels[0].Height);
			writer.Write((byte)0);
			writer.Write((int)format);
			writer.Write(mipLevels.Length);
			for (var i = 0; i < mipLevels.Length; i++)
			{
				writer.Write(mipLevels[i].Width);
				writer.Write(mipLevels[i].Height);
				writer.Write(mipLevels[i].Data.Length);
				writer.Write(mipLevels[i].Data);
			}
		}
	}

	private sealed class TerrainTestAssets : IAssetInstanceRegistry, IDisposable
	{
		private readonly Dictionary<Guid, object> _assets = new();

		public TerrainTestAssets()
		{
			AssetDatabase.SetInstanceRegistry(this);
		}

		public Guid Add(object asset)
		{
			var id = Guid.NewGuid();
			_assets[id] = asset;

			return id;
		}

		public object? GetInstance(Guid assetId, Type expectedType)
		{
			return _assets.TryGetValue(assetId, out var asset) && expectedType.IsInstanceOfType(asset)
				? asset
				: null;
		}

		public void RefreshProject(string projectRootPath, AssetDatabase database)
		{
		}

		public void InvalidateAssets(IEnumerable<Guid> assetIds)
		{
			foreach (var assetId in assetIds)
			{
				_assets.Remove(assetId);
			}
		}

		public void ClearCachedInstances()
		{
		}

		public void Clear()
		{
			_assets.Clear();
		}

		public void Dispose()
		{
			AssetDatabase.ClearInstanceRegistry();
		}
	}
}
