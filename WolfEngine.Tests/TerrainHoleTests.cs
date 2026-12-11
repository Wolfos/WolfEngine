using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

/// <summary>Terrain holes: the packed mask, the tile files, and what sampling, chunks and ray tracing make of it.</summary>
public sealed class TerrainHoleTests
{
	private const int Samples = 5;

	private string _directory = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_directory = Path.Combine(Path.GetTempPath(), "wolf-terrain-holes-" + Guid.NewGuid().ToString("N"));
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

	[Test]
	public void Mask_PacksSixteenCellsPerTexelAndRoundTrips()
	{
		const int cellsX = 20;
		const int cellsY = 3;
		var holes = new bool[cellsX * cellsY];
		holes[1 * cellsX + 17] = true;
		holes[2 * cellsX + 0] = true;

		var packed = TerrainHoleMask.Pack(holes, cellsX, cellsY);

		Assert.That(packed.HasValue, Is.True);
		var mask = packed!.Value;
		Assert.That((mask.Width, mask.Height), Is.EqualTo((2, 3)));
		Assert.That(ReadTexel(mask, 1, 1), Is.EqualTo(1 << 1), "Cell 17 is bit 1 of the second texel.");
		Assert.That(ReadTexel(mask, 0, 2), Is.EqualTo(1));
		Assert.That(TerrainHoleMask.IsHole(mask, 17, 1), Is.True);
		Assert.That(TerrainHoleMask.IsHole(mask, 16, 1), Is.False);
		Assert.That(TerrainHoleMask.Unpack(mask, cellsX, cellsY), Is.EqualTo(holes));
		Assert.That(TerrainHoleMask.AnyHoleInRegion(mask, 15, 0, 2, 2), Is.False);
		Assert.That(TerrainHoleMask.AnyHoleInRegion(mask, 15, 0, 3, 2), Is.True);
		Assert.That(TerrainHoleMask.Pack(new bool[cellsX * cellsY], cellsX, cellsY), Is.Null, "A tile without holes has no mask.");
	}

	[Test]
	public void Mask_ResamplesByCellCentre()
	{
		var holes = new bool[2 * 2];
		holes[1] = true;

		var resampled = TerrainHoleMask.Resample(holes, 2, 2, 4, 4);

		Assert.That(resampled[0 * 4 + 2], Is.True);
		Assert.That(resampled[1 * 4 + 3], Is.True);
		Assert.That(resampled[0 * 4 + 1], Is.False);
		Assert.That(resampled[2 * 4 + 2], Is.False);
	}

	[Test]
	public void Tile_SetHolesBumpsItsVersionAndDropsAnEmptyMask()
	{
		var terrain = CreateTerrain();
		var tile = terrain.GetTile(TerrainTileCoordinate.Origin);
		var version = tile.HolesVersion;

		tile.SetHoles(Holes((1, 2)));

		Assert.That(tile.HasHoles, Is.True);
		Assert.That(tile.IsHole(1, 2), Is.True);
		Assert.That(tile.IsHole(2, 1), Is.False);
		Assert.That(tile.HoleMask!.Format, Is.EqualTo(TextureFormat.R16Unorm));
		Assert.That(tile.HolesVersion, Is.GreaterThan(version));

		tile.SetHoles(new bool[4 * 4]);

		Assert.That(tile.HasHoles, Is.False);
		Assert.That(tile.HoleMask, Is.Null);
	}

	[Test]
	public void Files_RoundTripHolesAndReadVersionOneTilesWithout()
	{
		var terrain = CreateTerrain();
		terrain.AddTile(new TerrainTileCoordinate(1, 0));
		terrain.GetTile(TerrainTileCoordinate.Origin).SetHoles(Holes((0, 0), (3, 3)));
		var path = Path.Combine(_directory, "Holes.terrain.json");

		TerrainAssetSerializer.Write(path, terrain);
		var loaded = TerrainAssetSerializer.Read(path, "Holes");

		var origin = loaded.GetTile(TerrainTileCoordinate.Origin);
		Assert.That(origin.IsHole(0, 0), Is.True);
		Assert.That(origin.IsHole(3, 3), Is.True);
		Assert.That(origin.IsHole(1, 0), Is.False);
		Assert.That(loaded.GetTile(new TerrainTileCoordinate(1, 0)).HasHoles, Is.False);

		// A version 1 tile is a version 2 tile without the hole section.
		var tilePath = TerrainAssetSerializer.GetTilePath(path, new TerrainTileCoordinate(1, 0));
		var bytes = File.ReadAllBytes(tilePath);
		var magicLength = bytes.Length - ReadTileBodyLength();
		BitConverter.TryWriteBytes(bytes.AsSpan(magicLength, 4), 1);
		File.WriteAllBytes(tilePath, bytes[..^8]);
		using var stream = File.OpenRead(tilePath);
		var maps = TerrainAssetSerializer.ReadTile(stream, new TerrainTileCoordinate(1, 0), "v1");
		Assert.That(maps.Holes, Is.Null);
		Assert.That(maps.Heights.Width, Is.EqualTo(Samples));
	}

	[Test]
	public void Cook_RoundTripsHoles()
	{
		var terrain = CreateTerrain();
		terrain.AddTile(new TerrainTileCoordinate(0, 1));
		terrain.GetTile(TerrainTileCoordinate.Origin).SetHoles(Holes((2, 1)));

		using var stream = new MemoryStream(TerrainCookedSerializer.Cook(terrain), false);
		var loaded = TerrainCookedSerializer.Read(stream, "Cooked");

		Assert.That(loaded.GetTile(TerrainTileCoordinate.Origin).IsHole(2, 1), Is.True);
		Assert.That(loaded.GetTile(TerrainTileCoordinate.Origin).IsHole(1, 2), Is.False);
		Assert.That(loaded.GetTile(new TerrainTileCoordinate(0, 1)).HasHoles, Is.False);
	}

	[Test]
	public void SnapshotsAndResize_KeepHoles()
	{
		var assetId = Guid.NewGuid();
		var terrain = CreateTerrain();
		var tile = terrain.GetTile(TerrainTileCoordinate.Origin);
		tile.SetHoles(Holes((3, 0)));
		var before = terrain.CaptureTileSnapshot(assetId, TerrainTileCoordinate.Origin);

		tile.SetHoles(new bool[4 * 4]);
		terrain.ApplyTileSnapshots([before]);

		Assert.That(terrain.GetTile(TerrainTileCoordinate.Origin).IsHole(3, 0), Is.True, "Undo restores the holes.");

		terrain.ResizeMaps(9, 9);

		var resized = terrain.GetTile(TerrainTileCoordinate.Origin);
		Assert.That((resized.HoleCellsX, resized.HoleCellsY), Is.EqualTo((8, 8)));
		Assert.That(resized.IsHole(6, 0), Is.True);
		Assert.That(resized.IsHole(7, 1), Is.True);
		Assert.That(resized.IsHole(5, 0), Is.False);
		Assert.That(resized.IsHole(6, 2), Is.False);
	}

	[Test]
	public void Sampling_AndRaycastsFallThroughHoleCells()
	{
		using var registry = new HoleTestAssets();
		var terrain = CreateTerrain();
		terrain.GetTile(TerrainTileCoordinate.Origin).SetHoles(Holes((0, 0)));
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureSampling(CreateComponent(registry.Add(terrain))), Is.True);

		// Cell (0, 0) spans x and z from -32 to -16.
		Assert.That(runtime.TrySampleLocalSurface(-24.0f, -24.0f, out _, out _), Is.False);
		Assert.That(runtime.TrySampleLocalSurface(-8.0f, -24.0f, out var solid, out _), Is.True);
		Assert.That(solid.Y, Is.EqualTo(5.0f).Within(1e-3f));
		Assert.That(runtime.TryRaycast(Matrix4x4.Identity, new Vector3(-24.0f, 50.0f, -24.0f), new Vector3(0.0f, -100.0f, 0.0f), out _), Is.False);
		Assert.That(runtime.TryRaycast(Matrix4x4.Identity, new Vector3(-8.0f, 50.0f, -24.0f), new Vector3(0.0f, -100.0f, 0.0f), out var hit), Is.True);
		Assert.That(hit.Point.Y, Is.EqualTo(5.0f).Within(1e-3f));
	}

	[Test]
	public void Chunks_OverHolesDrawAlphaTestedAndCutTheirRayTracingQuads()
	{
		using var registry = new HoleTestAssets();
		var terrain = CreateTerrain();
		var component = CreateComponent(registry.Add(terrain));
		var runtime = new TerrainRuntimeData();
		Assert.That(runtime.EnsureBuilt(component), Is.True);
		Assert.That(runtime.Chunks.Any(chunk => chunk.InstanceData.HasHoles), Is.False);
		var versionBefore = runtime.RuntimeVersion;

		terrain.GetTile(TerrainTileCoordinate.Origin).SetHoles(Holes((0, 0)));
		Assert.That(runtime.EnsureBuilt(component), Is.True);

		Assert.That(runtime.RuntimeVersion, Is.GreaterThan(versionBefore), "Colliders rebuild when holes change.");
		var records = new List<TerrainChunkDrawRecord>();
		runtime.CollectChunkDrawRecords(Moq.Mock.Of<IRenderResourceScheduler>(), new Material("__terrain__"), Vector3.Zero, Matrix4x4.Identity, records);
		var holed = records.Single(record => record.InstanceData.HasHoles);
		Assert.That(holed.ChunkIndex, Is.EqualTo(FindChunk(runtime, 0, 0)));
		Assert.That(records.Count(record => record.RayTracingChunk.HoleQuads is not null), Is.EqualTo(1));
		Assert.That(holed.Surface.TileSet.Tiles[0].HoleMask, Is.SameAs(terrain.GetTile(TerrainTileCoordinate.Origin).HoleMask));

		// Chunk (0, 0) spans cells 0 to 1 with four ray-tracing quads a side, two to a cell.
		var quads = holed.RayTracingChunk.HoleQuads!;
		Assert.That(quads.ResolutionInQuads, Is.EqualTo(4));
		Assert.That(quads.Quads.ToArray().Count(isHole => isHole), Is.EqualTo(4));
		Assert.That(quads.IsHole(0, 0) && quads.IsHole(1, 1), Is.True);
		Assert.That(quads.IsHole(2, 0) || quads.IsHole(0, 2), Is.False);

		Assert.That(GpuDrawClassification.ResolveTerrainChunkBucketId(GpuDrawBucketId.Opaque, holed.InstanceData), Is.EqualTo(GpuDrawBucketId.AlphaTest));
		var solid = records.First(record => record.InstanceData.HasHoles == false);
		Assert.That(GpuDrawClassification.ResolveTerrainChunkBucketId(GpuDrawBucketId.Opaque, solid.InstanceData), Is.EqualTo(GpuDrawBucketId.Opaque));
		Assert.That(
			GpuDrawExecutionLanes.TryGetDefinition(
				new GpuDrawExecutionKey(GpuDrawKind.Terrain, GpuDrawBucketId.AlphaTest, GpuDrawSidedness.SingleSided, false, false),
				out var lane),
			Is.True);
		Assert.That(lane.PreprocessorDefine, Is.EqualTo("WOLF_ALPHA_CLIP"));
	}

	[Test]
	public void TileRow_CarriesTheHoleMaskInTheSpareLayerFields()
	{
		var row = GpuTerrainLayerUpdateData.ForTile(1, 2, 3, 4, 5, 6, 0, true, holeMaskHandle: 77, hasHoles: true);
		var plain = GpuTerrainLayerUpdateData.ForTile(1, 2, 3, 4, 5, 6, 0, true);

		Assert.That(row.AutoMaterial, Is.EqualTo(77u), "terrain_height_sampling.slang reads autoMaterial as holeMaskHandle.");
		Assert.That(row.UseMinimumSlope, Is.EqualTo(1u), "and useMinimumSlope as hasHoles.");
		Assert.That(plain.UseMinimumSlope, Is.Zero);
	}

	[Test]
	public void RayTracingIndices_CollapseHoleQuadsAndKeepTheirPrimitiveIndices()
	{
		var holes = new bool[2 * 2];
		holes[1] = true;
		var mask = TerrainHoleMask.Pack(holes, 2, 2)!.Value;
		var quads = TerrainChunkHoleQuads.Create(mask, 2, 2, new Vector4(1.0f, 1.0f, 0.0f, 0.0f), 2)!;

		var indices = RayTracingSceneResources.BuildTerrainIndices(2, quads);
		var solid = RayTracingSceneResources.BuildTerrainIndices(2, null);

		Assert.That(indices, Has.Length.EqualTo(solid.Length));
		Assert.That(indices[6..12].Distinct().Count(), Is.EqualTo(1), "Quad (1, 0) is two degenerate triangles.");
		Assert.That(indices[..6], Is.EqualTo(solid[..6]));
		Assert.That(indices[12..], Is.EqualTo(solid[12..]));
	}

	private static TerrainAsset CreateTerrain()
	{
		var terrain = new TerrainAsset("holes", Samples, Samples, 4, 4);
		terrain.TileSizeMeters = new Vector2(64.0f, 64.0f);
		terrain.HeightScaleMeters = 10.0f;
		var tile = terrain.AddTile(TerrainTileCoordinate.Origin);
		tile.WriteHeights(0, 0, Samples, Samples, Enumerable.Repeat((ushort)32768, Samples * Samples).ToArray());

		return terrain;
	}

	private static TerrainComponent CreateComponent(Guid terrainAssetId)
	{
		return new TerrainComponent
		{
			TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainAssetId },
			WorldSizeMeters = Vector2.One,
			HeightScaleMeters = 1.0f,
			ChunkSizeMeters = 32.0f,
			LodCount = 1,
			Lod0ResolutionInQuads = 4,
			RayTracingResolutionInQuads = 4,
			LodDistancesMeters = []
		};
	}

	private static bool[] Holes(params (int X, int Y)[] cells)
	{
		var holes = new bool[(Samples - 1) * (Samples - 1)];
		foreach (var (x, y) in cells)
		{
			holes[y * (Samples - 1) + x] = true;
		}

		return holes;
	}

	private static int ReadTexel(TextureMipData mask, int x, int y)
	{
		var offset = (y * mask.Width + x) * 2;
		return mask.Data[offset] | (mask.Data[offset + 1] << 8);
	}

	/// <summary>Bytes after the magic in a tile of <see cref="Samples"/> samples and 4 layer texels with no holes.</summary>
	private static int ReadTileBodyLength()
	{
		return 4 + 8 + 8 + Samples * Samples * 2 + 8 + 4 * 4 * 4 * 2 + 8;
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

	private sealed class HoleTestAssets : IAssetInstanceRegistry, IDisposable
	{
		private readonly Dictionary<Guid, object> _assets = new();

		public HoleTestAssets()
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
