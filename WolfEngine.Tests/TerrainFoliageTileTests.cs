using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

/// <summary>Placed foliage stored per terrain tile: ownership, ids, files, cooking and migration. See docs/foliage.md.</summary>
public sealed class TerrainFoliageTileTests
{
	private static readonly AssetRef<FoliageType> Beech = new() { NodeId = Guid.Parse("0dbfe5b2-34e4-4f53-ac1e-ec1d414de023") };
	private static readonly AssetRef<FoliageType> Fern = new() { NodeId = Guid.Parse("9224589a-9b58-4d46-bc7c-5eee3d84dd38") };

	private string _directory = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_directory = Path.Combine(Path.GetTempPath(), "wolf-terrain-foliage-" + Guid.NewGuid().ToString("N"));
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
	public void Ownership_AnInstanceOnATileEdgeGoesToTheTileWithTheLargerCoordinate()
	{
		var terrain = CreateTerrain((0, 0), (1, 0), (0, 1), (1, 1));
		var layout = terrain.GetLayout(default);

		Assert.Multiple(() =>
		{
			// Tiles are 64 m and (0, 0) is centred on the origin, so x = 32 is the edge between (0, 0) and (1, 0).
			Assert.That(terrain.Foliage.ResolveTile(layout, new Vector2(32.0f, 0.0f)), Is.EqualTo(new TerrainTileCoordinate(1, 0)));
			Assert.That(terrain.Foliage.ResolveTile(layout, new Vector2(31.999f, 0.0f)), Is.EqualTo(TerrainTileCoordinate.Origin));
			Assert.That(terrain.Foliage.ResolveTile(layout, new Vector2(32.0f, 32.0f)), Is.EqualTo(new TerrainTileCoordinate(1, 1)));

			// On the grid's outer edge the larger tile does not exist, so the one inside the grid takes it.
			Assert.That(terrain.Foliage.ResolveTile(layout, new Vector2(96.0f, 0.0f)), Is.EqualTo(new TerrainTileCoordinate(1, 0)));
			Assert.That(terrain.Foliage.ResolveTile(layout, new Vector2(-32.0f, -32.0f)), Is.EqualTo(TerrainTileCoordinate.Origin));

			// Past every tile, the nearest tile keeps it.
			Assert.That(terrain.Foliage.ResolveTile(layout, new Vector2(300.0f, 70.0f)), Is.EqualTo(new TerrainTileCoordinate(1, 1)));
			Assert.That(terrain.Foliage.ResolveTile(layout, new Vector2(-300.0f, -1.0f)), Is.EqualTo(TerrainTileCoordinate.Origin));
		});
	}

	[Test]
	public void AddInstances_PutsEachInstanceInItsTilesCellAndCellsRestartAtTheTileCorner()
	{
		var terrain = CreateTerrain((0, 0), (1, 0));
		var layout = terrain.GetLayout(default);
		terrain.Foliage.CellSizeMeters = 16.0f;
		terrain.Foliage.AddType(Beech);

		var touched = terrain.Foliage.AddInstances(layout, [Placed(-31.0f, -31.0f), Placed(31.0f, 0.0f), Placed(32.0f, 0.0f), Placed(33.0f, 5.0f)]);

		Assert.That(touched, Is.EqualTo(new[] { TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0) }));
		Assert.That(terrain.Foliage.Tiles.Select(tile => tile.InstanceCount), Is.EqualTo(new[] { 2, 2 }));
		Assert.That(terrain.Foliage.GetCell(new TerrainFoliageCellKey(TerrainTileCoordinate.Origin, 0, 0))!.InstanceCount, Is.EqualTo(1));
		Assert.That(terrain.Foliage.GetCell(new TerrainFoliageCellKey(TerrainTileCoordinate.Origin, 3, 2))!.InstanceCount, Is.EqualTo(1));
		Assert.That(terrain.Foliage.GetCell(new TerrainFoliageCellKey(new TerrainTileCoordinate(1, 0), 0, 2))!.InstanceCount, Is.EqualTo(2));
	}

	[Test]
	public void Files_KeepEveryInstanceIdAndTheirPackedBytesAcrossSaveAndLoad()
	{
		var terrain = CreateTerrain((0, 0), (1, 0), (-1, 2));
		var layout = terrain.GetLayout(default);
		terrain.Foliage.AddType(Beech);
		terrain.Foliage.AddType(Fern);
		terrain.Foliage.AddInstances(layout, CreateScatter(400, seed: 5, layout, terrain));
		var path = Path.Combine(_directory, "Hills.terrain");

		TerrainAssetSerializer.Write(path, terrain);
		var loaded = TerrainAssetSerializer.Read(path, "Hills");

		Assert.That(File.Exists(TerrainFoliageSerializer.GetFoliagePath(path, new TerrainTileCoordinate(1, 0))), Is.True);
		Assert.That(loaded.Foliage.Types, Is.EqualTo(new[] { Beech, Fern }));
		Assert.That(loaded.Foliage.CellSizeMeters, Is.EqualTo(terrain.Foliage.CellSizeMeters));
		AssertSameIds(terrain.Foliage, loaded.Foliage);

		var header = TerrainAssetSerializer.ReadHeader(path);
		Assert.That(header.FoliageTypeIds, Is.EqualTo(new[] { Beech.NodeId, Fern.NodeId }));
	}

	[Test]
	public void Files_ATerrainWithoutFoliageWritesNoFoliageFilesAndRemovedFoliageLosesItsFile()
	{
		var terrain = CreateTerrain((0, 0), (1, 0));
		var layout = terrain.GetLayout(default);
		var path = Path.Combine(_directory, "Hills.terrain");
		TerrainAssetSerializer.Write(path, terrain);

		Assert.That(Directory.GetFiles(TerrainAssetSerializer.GetTilesDirectory(path), "*.foliage"), Is.Empty);
		Assert.That(File.ReadAllText(path), Does.Not.Contain("Foliage"));

		terrain.Foliage.AddType(Beech);
		terrain.Foliage.AddInstances(layout, [Placed(0.0f, 0.0f), Placed(40.0f, 0.0f)]);
		TerrainAssetSerializer.Write(path, terrain);
		terrain.Foliage.RemoveTile(new TerrainTileCoordinate(1, 0));
		TerrainAssetSerializer.Write(path, terrain);

		Assert.That(File.Exists(TerrainFoliageSerializer.GetFoliagePath(path, TerrainTileCoordinate.Origin)), Is.True);
		Assert.That(File.Exists(TerrainFoliageSerializer.GetFoliagePath(path, new TerrainTileCoordinate(1, 0))), Is.False);
	}

	[Test]
	public void Files_InputsHashChangesWhenOnlyAFoliageFileChanges()
	{
		var terrain = CreateTerrain((0, 0));
		var layout = terrain.GetLayout(default);
		terrain.Foliage.AddType(Beech);
		terrain.Foliage.AddInstances(layout, [Placed(0.0f, 0.0f)]);
		var path = Path.Combine(_directory, "Hills.terrain");
		TerrainAssetSerializer.Write(path, terrain);
		var before = TerrainAssetSerializer.ComputeInputsHash(path);

		terrain.Foliage.AddInstances(layout, [Placed(5.0f, 0.0f)]);
		TerrainFoliageSerializer.WriteTile(path, terrain.Foliage, TerrainTileCoordinate.Origin);

		Assert.That(TerrainAssetSerializer.ComputeInputsHash(path), Is.Not.EqualTo(before));
	}

	[Test]
	public void Cook_KeepsTypesCellsAndIds()
	{
		var terrain = CreateTerrain((0, 0), (0, -1));
		var layout = terrain.GetLayout(default);
		terrain.Foliage.AddType(Fern);
		terrain.Foliage.AddInstances(layout, CreateScatter(120, seed: 9, layout, terrain).Select(instance => instance with { TypeIndex = 0 }).ToArray());

		using var stream = new MemoryStream(TerrainCookedSerializer.Cook(terrain));
		var cooked = TerrainCookedSerializer.Read(stream, "Hills");

		Assert.That(cooked.Foliage.Types, Is.EqualTo(new[] { Fern }));
		AssertSameIds(terrain.Foliage, cooked.Foliage);
	}

	[Test]
	public void RemoveType_DropsItsInstancesAndRenumbersLaterTypes()
	{
		var terrain = CreateTerrain((0, 0), (1, 0));
		var layout = terrain.GetLayout(default);
		terrain.Foliage.AddType(Beech);
		terrain.Foliage.AddType(Fern);
		terrain.Foliage.AddInstances(layout, [Placed(0.0f, 0.0f, 0), Placed(1.0f, 0.0f, 1), Placed(40.0f, 0.0f, 1)]);

		var touched = terrain.Foliage.RemoveType(0);

		Assert.That(touched, Is.EqualTo(new[] { TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0) }));
		Assert.That(terrain.Foliage.Types, Is.EqualTo(new[] { Fern }));
		Assert.That(AllInstances(terrain.Foliage).Select(instance => instance.TypeIndex), Is.EqualTo(new[] { 0, 0 }));
		Assert.That(() => terrain.Foliage.SetTypes([]), Throws.InvalidOperationException);
	}

	[Test]
	public void Migration_AlignedCellsMoveWithIdenticalBytesInTheirOrder()
	{
		// 512 m tiles with 64 m cells: the tile's corner is four cells from the centre, so every old cell is a tile cell.
		var terrain = CreateTerrain(512.0f, (0, 0));
		var legacy = CreateLegacy(512.0f, count: 600, seed: 21, outsideCount: 4);

		Assert.That(TerrainFoliageMigration.Migrate(terrain, legacy, terrain.GetLayout(default)), Is.True);

		Assert.That(terrain.Foliage.Types, Is.EqualTo(legacy.Types));
		Assert.That(terrain.Foliage.CellSizeMeters, Is.EqualTo(legacy.CellSizeMeters));
		Assert.That(terrain.Foliage.InstanceCount, Is.EqualTo(legacy.InstanceCount));
		foreach (var legacyCell in legacy.Cells)
		{
			var cell = terrain.Foliage.GetCell(new TerrainFoliageCellKey(TerrainTileCoordinate.Origin, legacyCell.X + 4, legacyCell.Z + 4));
			Assert.That(cell, Is.Not.Null, $"cell ({legacyCell.X}, {legacyCell.Z})");
			Assert.That(cell!.Instances, Is.EqualTo(legacyCell.Instances));
			Assert.That(cell.BoundsMin, Is.EqualTo(legacyCell.BoundsMin));
			Assert.That(cell.BoundsMax, Is.EqualTo(legacyCell.BoundsMax));
		}

		Assert.That(TerrainFoliageMigration.Migrate(terrain, legacy, terrain.GetLayout(default)), Is.False, "a terrain with foliage is not migrated again");
	}

	[Test]
	public void Migration_UnalignedCellsKeepEveryInstanceWithinAMillimetre()
	{
		var terrain = CreateTerrain(500.0f, (0, 0));
		var legacy = CreateLegacy(500.0f, count: 600, seed: 22, outsideCount: 3);

		Assert.That(TerrainFoliageMigration.Migrate(terrain, legacy, terrain.GetLayout(default)), Is.True);

		var expected = legacy.Cells.SelectMany(cell => Enumerable.Range(0, cell.InstanceCount).Select(cell.GetInstance)).ToList();
		var actual = AllInstances(terrain.Foliage).ToList();
		Assert.That(actual, Has.Count.EqualTo(expected.Count));
		foreach (var instance in expected)
		{
			var match = actual.MinBy(candidate => Vector3.DistanceSquared(candidate.Position, instance.Position));
			Assert.That(Vector3.Distance(match.Position, instance.Position), Is.LessThan(0.001f));
			Assert.That(match.Rotation, Is.EqualTo(instance.Rotation));
			Assert.That(match.HeightScale, Is.EqualTo(instance.HeightScale));
			Assert.That(match.WidthScale, Is.EqualTo(instance.WidthScale));
			Assert.That(match.TypeIndex, Is.EqualTo(instance.TypeIndex));
		}
	}

	[Test]
	public void Migration_FromAComponentReferenceRunsOnceAndRoundTripsThroughFiles()
	{
		var terrain = CreateTerrain(512.0f, (0, 0));
		var legacy = CreateLegacy(512.0f, count: 200, seed: 23, outsideCount: 0);
		var registry = new TestRegistry();
		var terrainId = registry.Add(terrain);
		var legacyId = registry.Add(legacy);
		AssetDatabase.SetInstanceRegistry(registry);
		try
		{
			var component = new TerrainComponent
			{
				TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainId },
				Foliage = new AssetRef<TerrainFoliage> { NodeId = legacyId },
				WorldSizeMeters = new Vector2(512.0f)
			};

			Assert.That(TerrainFoliageMigration.TryMigrate(component), Is.True);
			Assert.That(terrain.Foliage.HasUnsavedMigration, Is.True);
			Assert.That(TerrainFoliageMigration.TryMigrate(component), Is.False);

			var path = Path.Combine(_directory, "Hills.terrain");
			TerrainAssetSerializer.Write(path, terrain);
			var loaded = TerrainAssetSerializer.Read(path, "Hills");
			AssertSameIds(terrain.Foliage, loaded.Foliage);
		}
		finally
		{
			AssetDatabase.ClearInstanceRegistry();
		}
	}

	[Test]
	public void Runtime_DrawsEveryTileAndDropsFoliageOfARemovedTile()
	{
		var terrain = CreateTerrain((0, 0), (1, 0));
		var layout = terrain.GetLayout(default);
		terrain.Foliage.AddType(Beech);
		terrain.Foliage.AddInstances(layout, [Placed(0.0f, 0.0f), Placed(40.0f, 0.0f), Placed(41.0f, 0.0f)]);
		var cache = new FoliageRuntimeCache();
		AssetDatabase.SetInstanceRegistry(new TestRegistry());
		try
		{
			var runtime = cache.Resolve(terrain, renderGraph: null);
			Assert.That(runtime!.InstanceCount, Is.EqualTo(3));
			Assert.That(cache.Resolve(terrain, renderGraph: null), Is.SameAs(runtime), "an unchanged terrain keeps its runtime");

			terrain.RemoveTile(new TerrainTileCoordinate(1, 0));
			Assert.That(cache.Resolve(terrain, renderGraph: null)!.InstanceCount, Is.EqualTo(1));
		}
		finally
		{
			AssetDatabase.ClearInstanceRegistry();
		}
	}

	private static void AssertSameIds(TerrainFoliageData expected, TerrainFoliageData actual)
	{
		Assert.That(actual.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(expected.Tiles.Select(tile => tile.Coordinate)));
		Assert.That(actual.InstanceCount, Is.EqualTo(expected.InstanceCount));
		foreach (var tile in expected.Tiles)
		{
			foreach (var cell in tile.Cells)
			{
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var id = new FoliageInstanceId(tile.Coordinate, cell.X, cell.Z, i);
					Assert.That(actual.GetInstance(id), Is.EqualTo(expected.GetInstance(id)), id.ToString());
				}

				Assert.That(actual.GetCell(new TerrainFoliageCellKey(tile.Coordinate, cell.X, cell.Z))!.Instances, Is.EqualTo(cell.Instances));
			}
		}
	}

	private static IEnumerable<FoliageInstance> AllInstances(TerrainFoliageData foliage) =>
		foliage.Tiles.SelectMany(tile => tile.Cells).SelectMany(cell => Enumerable.Range(0, cell.InstanceCount).Select(cell.GetInstance));

	private static FoliageInstance[] CreateScatter(int count, int seed, TerrainTileLayout layout, TerrainAsset terrain)
	{
		var random = new Random(seed);
		var instances = new FoliageInstance[count];
		for (var i = 0; i < count; i++)
		{
			var tile = terrain.Tiles[random.Next(terrain.Tiles.Count)].Coordinate;
			var corner = layout.GetTileMinCorner(tile);
			var position = new Vector3(
				corner.X + random.NextSingle() * layout.TileSizeMeters.X,
				random.NextSingle() * 10.0f,
				corner.Y + random.NextSingle() * layout.TileSizeMeters.Y);
			instances[i] = new FoliageInstance(
				position,
				Quaternion.CreateFromAxisAngle(Vector3.UnitY, random.NextSingle() * MathF.Tau),
				0.5f + random.NextSingle(),
				random.Next(2),
				0.5f + random.NextSingle());
		}

		return instances;
	}

	/// <summary>An old foliage asset over a terrain of the given size, with some instances past its edge.</summary>
	private static TerrainFoliage CreateLegacy(float size, int count, int seed, int outsideCount)
	{
		var legacy = new TerrainFoliage();
		legacy.Types.Add(Beech);
		legacy.Types.Add(Fern);
		var random = new Random(seed);
		var instances = new List<FoliageInstance>();
		for (var i = 0; i < count + outsideCount; i++)
		{
			var reach = i < count ? size * 0.5f : size * 0.6f;
			instances.Add(new FoliageInstance(
				new Vector3((random.NextSingle() * 2.0f - 1.0f) * reach, random.NextSingle() * 20.0f, (random.NextSingle() * 2.0f - 1.0f) * reach),
				Quaternion.CreateFromAxisAngle(Vector3.UnitY, random.NextSingle() * MathF.Tau),
				0.5f + random.NextSingle(),
				random.Next(2),
				0.5f + random.NextSingle()));
		}

		legacy.SetInstances(instances);

		return legacy;
	}

	private static TerrainAsset CreateTerrain(params (int X, int Y)[] tiles)
	{
		return CreateTerrain(64.0f, tiles);
	}

	private static TerrainAsset CreateTerrain(float tileSize, params (int X, int Y)[] tiles)
	{
		var terrain = new TerrainAsset("Hills", 17, 17, 16, 16)
		{
			TileSizeMeters = new Vector2(tileSize),
			HeightScaleMeters = 32.0f
		};
		foreach (var (x, y) in tiles)
		{
			terrain.AddTile(new TerrainTileCoordinate(x, y));
		}

		return terrain;
	}

	private static FoliageInstance Placed(float x, float z, int type = 0) =>
		new(new Vector3(x, 0.0f, z), Quaternion.Identity, 1.0f, type);

	private sealed class TestRegistry : IAssetInstanceRegistry
	{
		private readonly Dictionary<Guid, object> _instances = new();

		public Guid Add(object instance)
		{
			var id = Guid.NewGuid();
			_instances.Add(id, instance);

			return id;
		}

		public object? GetInstance(Guid assetId, Type expectedType)
		{
			return _instances.TryGetValue(assetId, out var instance) && expectedType.IsInstanceOfType(instance)
				? instance
				: null;
		}

		public void RefreshProject(string projectRootPath, AssetDatabase database)
		{
		}

		public void InvalidateAssets(IEnumerable<Guid> assetIds)
		{
		}

		public void ClearCachedInstances()
		{
		}

		public void Clear()
		{
		}
	}
}
