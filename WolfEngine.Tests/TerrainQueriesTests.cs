using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Tests;

/// <summary>Gameplay's terrain queries: world-wide sampling, the version that marks a change, and frames.</summary>
[TestFixture]
public sealed class TerrainQueriesTests
{
	private const int Samples = 5;
	private const float TileSize = 64.0f;
	private const float HeightScale = 10.0f;

	private readonly List<World> _worlds = [];
	private TestAssets _assets = null!;

	[SetUp]
	public void SetUp()
	{
		_assets = new TestAssets();
	}

	[TearDown]
	public void TearDown()
	{
		foreach (var world in _worlds)
		{
			TerrainRuntimeRegistry.RemoveWorld(world);
		}

		_worlds.Clear();
		_assets.Dispose();
	}

	[Test]
	public void TrySample_AnswersWithTheSurfaceOfTheTerrainWhereItStands()
	{
		var world = CreateWorld();
		// Rising 10 m over the tile's 64 m along X.
		var terrain = AddTerrain(world, new Vector3(100.0f, 5.0f, 0.0f), (x, _) => x / (float)(Samples - 1));
		var queries = new TerrainQueries();

		Assert.That(queries.TrySample(world, new Vector3(108.0f, 999.0f, 4.0f), out var sample), Is.True);
		Assert.That(queries.TrySampleHeight(world, new Vector3(108.0f, -50.0f, 4.0f), out var height), Is.True);

		var expectedNormal = Vector3.Normalize(new Vector3(-HeightScale / TileSize, 1.0f, 0.0f));
		Assert.Multiple(() =>
		{
			Assert.That(sample.Terrain, Is.EqualTo(terrain));
			Assert.That(sample.Point.X, Is.EqualTo(108.0f).Within(1e-4f));
			Assert.That(sample.Point.Z, Is.EqualTo(4.0f).Within(1e-4f));
			Assert.That(sample.Height, Is.EqualTo(5.0f + 40.0f / TileSize * HeightScale).Within(1e-3f));
			Assert.That(Vector3.Dot(sample.Normal, expectedNormal), Is.GreaterThan(0.9999f));
			Assert.That(height, Is.EqualTo(sample.Height), "The point's height above the ground doesn't matter.");
			Assert.That(queries.TrySample(world, new Vector3(0.0f, 0.0f, 0.0f), out _), Is.False, "Off the terrain.");
		});
	}

	[Test]
	public void TrySample_TakesTheHighestOverlappingSurfaceAndFallsThroughHoles()
	{
		var world = CreateWorld();
		var low = AddTerrain(world, Vector3.Zero, (_, _) => 0.5f);
		// Over x 0 to 64, overlapping the low one from 0 to 32, with a hole in cell (0, 1): x 0 to 16, z -16 to 0.
		var high = AddTerrain(world, new Vector3(32.0f, 0.0f, 0.0f), (_, _) => 0.8f, hole: (0, 1));
		var queries = new TerrainQueries();

		Assert.That(queries.TrySample(world, new Vector3(-16.0f, 0.0f, 0.0f), out var lowOnly), Is.True);
		Assert.That(queries.TrySample(world, new Vector3(24.0f, 0.0f, 8.0f), out var overlap), Is.True);
		Assert.That(queries.TrySample(world, new Vector3(8.0f, 0.0f, -8.0f), out var throughHole), Is.True);
		Assert.That(queries.TrySample(world, new Vector3(48.0f, 0.0f, 0.0f), out var highOnly), Is.True);

		Assert.Multiple(() =>
		{
			Assert.That(lowOnly.Terrain, Is.EqualTo(low));
			Assert.That(lowOnly.Height, Is.EqualTo(5.0f).Within(1e-3f));
			Assert.That(overlap.Terrain, Is.EqualTo(high), "Where both answer, the higher one is the ground.");
			Assert.That(overlap.Height, Is.EqualTo(8.0f).Within(1e-3f));
			Assert.That(throughHole.Terrain, Is.EqualTo(low), "The high terrain's hole shows the low one.");
			Assert.That(throughHole.Height, Is.EqualTo(5.0f).Within(1e-3f));
			Assert.That(highOnly.Terrain, Is.EqualTo(high));
			Assert.That(highOnly.Height, Is.EqualTo(8.0f).Within(1e-3f));
		});
	}

	[Test]
	public void GetVersion_ChangesWhenTheGroundDoesAndOnlyThen()
	{
		var world = CreateWorld();
		var queries = new TerrainQueries();
		var empty = queries.GetVersion(world);
		Assert.That(queries.GetVersion(world), Is.EqualTo(empty), "Asked again with nothing changed.");

		var terrain = AddTerrain(world, Vector3.Zero, (_, _) => 0.5f);
		var added = queries.GetVersion(world);
		Assert.That(added, Is.Not.EqualTo(empty), "A terrain was added.");
		Assert.That(queries.TrySample(world, Vector3.Zero, out _), Is.True);
		Assert.That(queries.GetVersion(world), Is.EqualTo(added), "Sampling changes nothing.");

		// Moved without transforms being resolved: the query follows the entity's current transform.
		world.SetLocalPosition(terrain, new Vector3(0.0f, 2.0f, 0.0f));
		var moved = queries.GetVersion(world);
		Assert.That(moved, Is.Not.EqualTo(added), "The terrain moved.");
		Assert.That(queries.TrySampleHeight(world, Vector3.Zero, out var movedHeight), Is.True);
		Assert.That(movedHeight, Is.EqualTo(7.0f).Within(1e-3f));

		var heights = Enumerable.Repeat(ToHeightSample(0.8f), Samples * Samples).ToArray();
		_assets.Terrains[terrain].GetTile(TerrainTileCoordinate.Origin).WriteHeights(0, 0, Samples, Samples, heights);
		var edited = queries.GetVersion(world);
		Assert.That(edited, Is.Not.EqualTo(moved), "The heights were edited.");
		Assert.That(queries.TrySampleHeight(world, Vector3.Zero, out var editedHeight), Is.True);
		Assert.That(editedHeight, Is.EqualTo(10.0f).Within(1e-3f));

		world.SetEnabled(terrain, false);
		var disabled = queries.GetVersion(world);
		Assert.That(disabled, Is.Not.EqualTo(edited), "The terrain was disabled.");
		Assert.That(queries.TrySample(world, Vector3.Zero, out _), Is.False);

		world.SetEnabled(terrain, true);
		var enabled = queries.GetVersion(world);
		Assert.That(enabled, Is.Not.EqualTo(disabled), "The terrain was enabled again.");

		world.DestroyEntity(terrain);
		Assert.That(queries.GetVersion(world), Is.Not.EqualTo(enabled), "The terrain was destroyed.");
		Assert.That(queries.TrySample(world, Vector3.Zero, out _), Is.False);
	}

	[Test]
	public void GetVersion_ChangesWhenATerrainFinishesLoading()
	{
		var world = CreateWorld();
		var queries = new TerrainQueries();
		var asset = CreateAsset((_, _) => 0.5f);
		var assetId = Guid.NewGuid();
		var entity = world.CreateEntity("Terrain", Matrix4x4.Identity);
		world.AddComponent(entity, CreateComponent(assetId));

		var unloaded = queries.GetVersion(world);
		Assert.That(queries.TrySample(world, Vector3.Zero, out _), Is.False, "Its asset is not loaded.");
		Assert.That(queries.GetVersion(world), Is.EqualTo(unloaded));

		_assets.Add(assetId, asset, entity);

		Assert.That(queries.GetVersion(world), Is.Not.EqualTo(unloaded));
		Assert.That(queries.TrySample(world, Vector3.Zero, out var sample), Is.True);
		Assert.That(sample.Terrain, Is.EqualTo(entity));
	}

	[Test]
	public void WithItsSystem_AWorldIsCheckedOncePerFrame()
	{
		var world = CreateWorld();
		var queries = new TerrainQueries();
		var system = new TerrainQuerySystem(queries);
		var terrain = AddTerrain(world, Vector3.Zero, (_, _) => 0.5f);
		system.Update(0.0f, world);

		Assert.That(queries.TrySampleHeight(world, Vector3.Zero, out var before), Is.True);
		var version = queries.GetVersion(world);
		world.SetLocalPosition(terrain, new Vector3(0.0f, 3.0f, 0.0f));

		Assert.That(queries.TrySampleHeight(world, Vector3.Zero, out var sameFrame), Is.True);
		Assert.That(sameFrame, Is.EqualTo(before), "A change after the frame's first query waits for the next frame.");
		Assert.That(queries.GetVersion(world), Is.EqualTo(version));

		system.Update(0.0f, world);

		Assert.That(queries.TrySampleHeight(world, Vector3.Zero, out var nextFrame), Is.True);
		Assert.That(nextFrame, Is.EqualTo(before + 3.0f).Within(1e-3f));
		Assert.That(queries.GetVersion(world), Is.Not.EqualTo(version));
	}

	[Test]
	public void WithItsSystem_RemovingAWorldReleasesItsTerrainRuntimesWithoutPhysics()
	{
		var worlds = new WorldManager();
		var queries = new TerrainQueries();
		worlds.AddSystem(new TerrainQuerySystem(queries));
		var world = worlds.CreateWorld(WorldTag.Game);
		_worlds.Add(world);
		var terrain = AddTerrain(world, Vector3.Zero, (_, _) => 0.5f);
		Assert.That(queries.TrySampleHeight(world, Vector3.Zero, out _), Is.True);
		var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(world, terrain);

		Assert.That(worlds.RemoveWorld(world), Is.True);

		Assert.That(
			TerrainRuntimeRegistry.GetOrCreateRuntime(world, terrain),
			Is.Not.SameAs(runtime),
			"The registry no longer holds the removed world's terrain runtime.");
	}

	[Test]
	public void EngineServices_RegisterTheQueriesForGameplay()
	{
		var services = new ServiceCollection();
		global::WolfEngine.WolfEngine.ConfigureServices(services);
		using var provider = services.BuildServiceProvider();

		var terrain = provider.GetRequiredService<ITerrainQueries>();
		var water = provider.GetRequiredService<IWaterQueries>();

		Assert.That(terrain, Is.SameAs(provider.GetRequiredService<TerrainQueries>()), "The one its system advances.");
		Assert.That(water, Is.SameAs(provider.GetRequiredService<WaterQueries>()));
	}

	private World CreateWorld()
	{
		var world = new World(WorldTag.Game);
		_worlds.Add(world);

		return world;
	}

	/// <summary>A one-tile terrain 64 m across centred on <paramref name="position"/>, heights 0 to 1.</summary>
	private Entity AddTerrain(World world, Vector3 position, Func<int, int, float> height, (int X, int Y)? hole = null)
	{
		var asset = CreateAsset(height);
		if (hole is { } cell)
		{
			var holes = new bool[(Samples - 1) * (Samples - 1)];
			holes[cell.Y * (Samples - 1) + cell.X] = true;
			asset.GetTile(TerrainTileCoordinate.Origin).SetHoles(holes);
		}

		var assetId = Guid.NewGuid();
		var entity = world.CreateEntity("Terrain", Matrix4x4.CreateTranslation(position));
		world.AddComponent(entity, CreateComponent(assetId));
		_assets.Add(assetId, asset, entity);

		return entity;
	}

	private static TerrainAsset CreateAsset(Func<int, int, float> height)
	{
		var asset = new TerrainAsset("queries", Samples, Samples, 4, 4)
		{
			TileSizeMeters = new Vector2(TileSize, TileSize),
			HeightScaleMeters = HeightScale
		};
		var tile = asset.AddTile(TerrainTileCoordinate.Origin);
		var heights = new ushort[Samples * Samples];
		for (var y = 0; y < Samples; y++)
		{
			for (var x = 0; x < Samples; x++)
			{
				heights[y * Samples + x] = ToHeightSample(height(x, y));
			}
		}

		tile.WriteHeights(0, 0, Samples, Samples, heights);

		return asset;
	}

	private static TerrainComponent CreateComponent(Guid assetId)
	{
		return new TerrainComponent
		{
			TerrainAsset = new AssetRef<TerrainAsset> { NodeId = assetId },
			ChunkSizeMeters = 32.0f,
			LodCount = 1,
			Lod0ResolutionInQuads = 4,
			RayTracingResolutionInQuads = 4,
			LodDistancesMeters = []
		};
	}

	private static ushort ToHeightSample(float normalized)
	{
		return (ushort)MathF.Round(normalized * ushort.MaxValue);
	}

	private sealed class TestAssets : IAssetInstanceRegistry, IDisposable
	{
		private readonly Dictionary<Guid, object> _assets = new();

		public TestAssets()
		{
			AssetDatabase.SetInstanceRegistry(this);
		}

		/// <summary>Each terrain entity's asset, to edit its heights.</summary>
		public Dictionary<Entity, TerrainAsset> Terrains { get; } = new();

		public void Add(Guid id, TerrainAsset asset, Entity entity)
		{
			_assets[id] = asset;
			Terrains[entity] = asset;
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
