using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Physics.Tests;

[TestFixture]
public sealed class FoliageCollisionTests
{
	private const float FixedDeltaTime = 1.0f / 60.0f;
	private const float TileSize = 64.0f;
	private const float TrunkRadius = 0.5f;
	private const float TrunkHalfHeight = 2.0f;
	private const float TrunkCenterY = 2.5f;

	// The top of an unscaled trunk: its centre, half its cylinder and the cap.
	private const float TrunkTop = TrunkCenterY + TrunkHalfHeight + TrunkRadius;

	private static readonly Vector3 FarAway = new(5000.0f, 0.0f, 5000.0f);

	private TestAssetRegistry _registry = null!;
	private Guid _treeTypeId;
	private Guid _bushTypeId;

	[SetUp]
	public void SetUp()
	{
		_registry = new TestAssetRegistry();
		_treeTypeId = RegisterType(CreatePrefab(withTrunk: true));
		_bushTypeId = RegisterType(CreatePrefab(withTrunk: false));
	}

	[TearDown]
	public void TearDown()
	{
		_registry.Dispose();
	}

	[Test]
	public void Bodies_AppearNearAnObserverAndDisappearAsItLeaves()
	{
		var tree = new Vector3(10.0f, 0.0f, 10.0f);
		var (world, terrain) = CreateTerrainWorld([new FoliageInstance(tree, Quaternion.Identity, 1.0f, 0)]);
		var observer = CreateObserver(world, FarAway, 20.0f);
		using var system = new RigidbodySystem();

		system.PhysicsUpdate(FixedDeltaTime, world);

		Assert.That(FoliageCollision.GetStats(world).BodyCount, Is.Zero);
		Assert.That(RaycastDown(system, world, tree).Point.Y, Is.EqualTo(0.0f).Within(0.05f), "Far from the observer the ray reaches the ground.");

		MoveObserver(world, observer, tree + new Vector3(15.0f, 0.0f, 0.0f));
		system.PhysicsUpdate(FixedDeltaTime, world);

		var stats = FoliageCollision.GetStats(world);
		Assert.That(stats.ObserverCount, Is.EqualTo(1));
		Assert.That(stats.BodyCount, Is.EqualTo(1));
		Assert.That(stats.ShapeCount, Is.EqualTo(1));
		var hit = RaycastDown(system, world, tree);
		Assert.That(hit.Entity, Is.EqualTo(terrain), "Foliage hits report the terrain, as the instance has no entity.");
		Assert.That(hit.Point.Y, Is.EqualTo(TrunkTop).Within(0.05f));

		MoveObserver(world, observer, tree + new Vector3(20.0f + FoliageCollisionStreaming.RemovalMarginMeters * 0.5f, 0.0f, 0.0f));
		system.PhysicsUpdate(FixedDeltaTime, world);

		Assert.That(FoliageCollision.GetStats(world).BodyCount, Is.EqualTo(1), "Within the removal margin the bodies stay.");

		MoveObserver(world, observer, tree + new Vector3(20.0f + FoliageCollisionStreaming.RemovalMarginMeters * 1.5f, 0.0f, 0.0f));
		system.PhysicsUpdate(FixedDeltaTime, world);

		Assert.That(FoliageCollision.GetStats(world).BodyCount, Is.Zero);
		Assert.That(RaycastDown(system, world, tree).Point.Y, Is.EqualTo(0.0f).Within(0.05f));
	}

	[Test]
	public void Bodies_AreRemovedWithTheirObserver()
	{
		var tree = new Vector3(10.0f, 0.0f, 10.0f);
		var (world, _) = CreateTerrainWorld([new FoliageInstance(tree, Quaternion.Identity, 1.0f, 0)]);
		var observer = CreateObserver(world, tree, 20.0f);
		using var system = new RigidbodySystem();
		system.PhysicsUpdate(FixedDeltaTime, world);
		Assert.That(FoliageCollision.GetStats(world).BodyCount, Is.EqualTo(1));

		world.DestroyEntity(observer);
		system.PhysicsUpdate(FixedDeltaTime, world);

		Assert.That(FoliageCollision.GetStats(world).BodyCount, Is.Zero);
	}

	[Test]
	public void TypeWithoutCollider_GetsNoBody()
	{
		var bush = new Vector3(-10.0f, 0.0f, 5.0f);
		var (world, _) = CreateTerrainWorld(
			[new FoliageInstance(bush, Quaternion.Identity, 1.0f, 1)]);
		CreateObserver(world, bush, 30.0f);
		using var system = new RigidbodySystem();

		system.PhysicsUpdate(FixedDeltaTime, world);

		var stats = FoliageCollision.GetStats(world);
		Assert.That(stats.BodyCount, Is.Zero);
		Assert.That(stats.ShapeCount, Is.Zero);
		Assert.That(RaycastDown(system, world, bush).Point.Y, Is.EqualTo(0.0f).Within(0.05f));
		Assert.That(GetShapesAround(world, bush, 5.0f), Is.Empty);
	}

	[Test]
	public void Bodies_SitOnTheirInstancesAcrossTileEdges()
	{
		// Tile (0, 0) spans -32..32 m on X and tile (1, 0) 32..96 m, so these trees straddle the shared edge, and one
		// stands on it, where it belongs to the tile with the larger coordinate.
		var west = new Vector3(31.0f, 0.0f, 4.0f);
		var onEdge = new Vector3(32.0f, 0.0f, 0.0f);
		var east = new Vector3(33.5f, 0.0f, -4.0f);
		var (world, terrain) = CreateTerrainWorld(
			[
				new FoliageInstance(west, Quaternion.Identity, 1.0f, 0),
				new FoliageInstance(onEdge, Quaternion.Identity, 1.0f, 0),
				new FoliageInstance(east, Quaternion.Identity, 1.0f, 0)
			]);
		CreateObserver(world, onEdge, 10.0f);
		using var system = new RigidbodySystem();

		system.PhysicsUpdate(FixedDeltaTime, world);

		var activeTiles = PhysicsWorldRegistry.TryGetWorldState(world, out var state)
			? state.FoliageCollision!.GetActiveCells(terrain).Select(cell => cell.Tile).Distinct().ToArray()
			: [];
		Assert.That(activeTiles, Is.EquivalentTo(new[] { TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0) }));
		Assert.That(FoliageCollision.GetStats(world).ShapeCount, Is.EqualTo(3));
		foreach (var tree in new[] { west, onEdge, east })
		{
			Assert.That(RaycastDown(system, world, tree).Point.Y, Is.EqualTo(TrunkTop).Within(0.05f), $"A trunk stands at {tree}.");
			Assert.That(
				RaycastDown(system, world, tree + new Vector3(0.0f, 0.0f, TrunkRadius + 0.6f)).Point.Y,
				Is.EqualTo(0.0f).Within(0.05f),
				$"Only ground beside the trunk at {tree}.");
		}

		// Across the edge, a ray along X meets the western trunk's side first.
		Assert.That(
			system.TryRaycast(world, new Vector3(20.0f, 1.0f, 4.0f), new Vector3(20.0f, 0.0f, 0.0f), out var sideHit),
			Is.True);
		Assert.That(sideHit.Point.X, Is.EqualTo(west.X - TrunkRadius).Within(0.05f));
	}

	[Test]
	public void CapsuleSweep_StopsAtATrunk()
	{
		var tree = new Vector3(0.0f, 0.0f, 0.0f);
		var (world, terrain) = CreateTerrainWorld([new FoliageInstance(tree, Quaternion.Identity, 1.0f, 0)]);
		CreateObserver(world, tree, 20.0f);
		using var system = new RigidbodySystem();
		system.PhysicsUpdate(FixedDeltaTime, world);

		var character = new CapsuleCollider { Radius = 0.4f, HalfHeight = 0.5f };
		var start = new Vector3(-5.0f, 1.5f, 0.0f);
		var swept = system.TryCastCapsule(
			world,
			start,
			Quaternion.Identity,
			character,
			new Vector3(10.0f, 0.0f, 0.0f),
			out var hit);

		Assert.That(swept, Is.True);
		Assert.That(hit.Entity, Is.EqualTo(terrain));
		var stopX = start.X + hit.Fraction * 10.0f;
		Assert.That(stopX, Is.EqualTo(tree.X - TrunkRadius - character.Radius).Within(0.05f));
		Assert.That(hit.Normal.X, Is.LessThan(-0.9f));
	}

	[Test]
	public void ScaledInstance_ScalesItsTrunkAlongTheTypeAxes()
	{
		var tree = new Vector3(5.0f, 0.0f, -5.0f);
		const float width = 2.0f;
		const float height = 0.5f;
		var (world, _) = CreateTerrainWorld(
			[new FoliageInstance(tree, Quaternion.CreateFromYawPitchRoll(1.0f, 0.0f, 0.0f), height, 0, width)]);
		CreateObserver(world, tree, 20.0f);
		using var system = new RigidbodySystem();

		system.PhysicsUpdate(FixedDeltaTime, world);

		var expectedTop = TrunkCenterY * height + TrunkHalfHeight * height + TrunkRadius * width;
		Assert.That(RaycastDown(system, world, tree).Point.Y, Is.EqualTo(expectedTop).Within(0.05f));
		Assert.That(
			system.TryRaycast(world, tree + new Vector3(-10.0f, 0.3f, 0.0f), new Vector3(20.0f, 0.0f, 0.0f), out var sideHit),
			Is.True);
		Assert.That(sideHit.Point.X, Is.EqualTo(tree.X - TrunkRadius * width).Within(0.05f));
	}

	[Test]
	public void EditedCell_RebuildsItsBodies()
	{
		var tree = new Vector3(10.0f, 0.0f, 10.0f);
		var moved = new Vector3(14.0f, 0.0f, 10.0f);
		var (world, terrain) = CreateTerrainWorld([new FoliageInstance(tree, Quaternion.Identity, 1.0f, 0)]);
		CreateObserver(world, tree, 20.0f);
		using var system = new RigidbodySystem();
		system.PhysicsUpdate(FixedDeltaTime, world);
		Assert.That(RaycastDown(system, world, tree).Point.Y, Is.EqualTo(TrunkTop).Within(0.05f));

		var terrainAsset = world.GetComponent<TerrainComponent>(terrain).TerrainAsset.Asset!;
		var layout = terrainAsset.GetLayout(new Vector2(TileSize));
		terrainAsset.Foliage.SetInstances(layout, [new FoliageInstance(moved, Quaternion.Identity, 1.0f, 0)]);
		terrainAsset.Foliage.MarkChanged();
		system.PhysicsUpdate(FixedDeltaTime, world);

		Assert.That(RaycastDown(system, world, tree).Point.Y, Is.EqualTo(0.0f).Within(0.05f));
		Assert.That(RaycastDown(system, world, moved).Point.Y, Is.EqualTo(TrunkTop).Within(0.05f));
		Assert.That(FoliageCollision.GetStats(world).BodyCount, Is.EqualTo(1));
	}

	[Test]
	public void GetShapesInRegion_ReadsShapesWithoutObservers()
	{
		var tree = new Vector3(-20.0f, 0.0f, 12.0f);
		var bush = new Vector3(-18.0f, 0.0f, 12.0f);
		var farTree = new Vector3(20.0f, 0.0f, -20.0f);
		var (world, terrain) = CreateTerrainWorld(
			[
				new FoliageInstance(tree, Quaternion.Identity, 1.5f, 0),
				new FoliageInstance(bush, Quaternion.Identity, 1.0f, 1),
				new FoliageInstance(farTree, Quaternion.Identity, 1.0f, 0)
			]);

		var shapes = GetShapesAround(world, tree, 4.0f);

		Assert.That(shapes, Has.Count.EqualTo(1));
		var shape = shapes[0];
		Assert.That(shape.Terrain, Is.EqualTo(terrain));
		Assert.That(shape.Kind, Is.EqualTo(FoliageCollisionShapeKind.Capsule));
		Assert.That(shape.Instance.Tile, Is.EqualTo(TerrainTileCoordinate.Origin));
		var terrainAsset = world.GetComponent<TerrainComponent>(terrain).TerrainAsset.Asset!;
		Assert.That(terrainAsset.Foliage.GetInstance(shape.Instance).Position.X, Is.EqualTo(tree.X).Within(0.01f));
		Assert.That(Vector3.Distance(shape.Position, tree + new Vector3(0.0f, TrunkCenterY * 1.5f, 0.0f)), Is.LessThan(0.01f));
		Assert.That(shape.Radius, Is.EqualTo(TrunkRadius * 1.5f).Within(0.001f));
		Assert.That(shape.HalfHeight, Is.EqualTo(TrunkHalfHeight * 1.5f).Within(0.001f));
		Assert.That(FoliageCollision.GetStats(world).BodyCount, Is.Zero, "Reading shapes creates no bodies.");
	}

	private (World World, Entity Terrain) CreateTerrainWorld(IReadOnlyList<FoliageInstance> instances)
	{
		var terrainAsset = new TerrainAsset("foliage-terrain", 5, 5, 4, 4)
		{
			TileSizeMeters = new Vector2(TileSize),
			HeightScaleMeters = 10.0f
		};
		terrainAsset.AddTile(TerrainTileCoordinate.Origin);
		terrainAsset.AddTile(new TerrainTileCoordinate(1, 0));
		terrainAsset.Foliage.CellSizeMeters = 16.0f;
		terrainAsset.Foliage.SetTypes(
			[
				new AssetRef<FoliageType> { NodeId = _treeTypeId },
				new AssetRef<FoliageType> { NodeId = _bushTypeId }
			]);
		terrainAsset.Foliage.AddInstances(terrainAsset.GetLayout(new Vector2(TileSize)), instances);
		terrainAsset.Foliage.MarkChanged();
		var terrainId = Guid.NewGuid();
		_registry.Register(terrainId, terrainAsset);

		var world = new World(WorldTag.Game);
		var terrain = world.CreateEntity("Terrain", Matrix4x4.Identity);
		world.AddComponent(terrain, new TerrainComponent
		{
			TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainId },
			WorldSizeMeters = new Vector2(TileSize),
			HeightScaleMeters = 10.0f,
			ChunkSizeMeters = TileSize,
			LodCount = 1,
			Lod0ResolutionInQuads = 4,
			LodDistancesMeters = []
		});
		new TransformSystem().PreRender(0.0f, world);

		return (world, terrain);
	}

	private static Entity CreateObserver(World world, Vector3 position, float radius)
	{
		var observer = world.CreateEntity("Observer", Matrix4x4.CreateTranslation(position));
		world.AddComponent(observer, new PhysicsObserver { Radius = radius });
		new TransformSystem().PreRender(0.0f, world);

		return observer;
	}

	private static void MoveObserver(World world, Entity observer, Vector3 position)
	{
		world.SetLocalPosition(observer, position);
		new TransformSystem().PreRender(0.0f, world);
	}

	private static PhysicsRaycastHit RaycastDown(RigidbodySystem system, World world, Vector3 position)
	{
		var origin = new Vector3(position.X, 20.0f, position.Z);
		Assert.That(system.TryRaycast(world, origin, new Vector3(0.0f, -40.0f, 0.0f), out var hit), Is.True, $"Nothing below {origin}.");

		return hit;
	}

	private static List<FoliageCollisionShape> GetShapesAround(World world, Vector3 position, float halfSize)
	{
		var shapes = new List<FoliageCollisionShape>();
		FoliageCollision.GetShapesInRegion(
			world,
			position - new Vector3(halfSize, 1.0f, halfSize),
			position + new Vector3(halfSize, 10.0f, halfSize),
			shapes);

		return shapes;
	}

	private Guid RegisterType(Prefab prefab)
	{
		_registry.Register(prefab.AssetId, prefab);
		var typeId = Guid.NewGuid();
		_registry.Register(typeId, new FoliageType { Prefab = new AssetRef<Prefab> { NodeId = prefab.AssetId } });

		return typeId;
	}

	/// <summary>A tree prefab with a capsule trunk on its root, or a bush prefab with no collider.</summary>
	private static Prefab CreatePrefab(bool withTrunk)
	{
		var rootId = Guid.NewGuid();
		var root = new EntityDocument
		{
			EntityId = rootId,
			HasName = true,
			Name = withTrunk ? "Tree" : "Bush",
			LocalTransform = Matrix4x4.Identity
		};
		if (withTrunk)
		{
			root.Components.Add(new ComponentDocument
			{
				Type = typeof(CapsuleCollider).AssemblyQualifiedName!,
				TypeId = typeof(CapsuleCollider).AssemblyQualifiedName!,
				Data = JsonSerializer.SerializeToElement(new JsonObject
				{
					["Radius"] = TrunkRadius,
					["HalfHeight"] = TrunkHalfHeight,
					["Center"] = new JsonObject { ["X"] = 0.0f, ["Y"] = TrunkCenterY, ["Z"] = 0.0f }
				})
			});
		}

		var document = new PrefabDocument
		{
			RootEntityId = rootId,
			Entities = [root]
		};

		return Prefab.Create(Guid.NewGuid(), document, component => Type.GetType(component.Type));
	}

	private sealed class TestAssetRegistry : IAssetInstanceRegistry, IDisposable
	{
		private readonly Dictionary<Guid, object> _assets = new();

		public TestAssetRegistry()
		{
			AssetDatabase.SetInstanceRegistry(this);
		}

		public void Register(Guid assetId, object asset)
		{
			_assets[assetId] = asset;
		}

		public object? GetInstance(Guid assetId, Type expectedType)
		{
			return _assets.TryGetValue(assetId, out var asset) && expectedType.IsInstanceOfType(asset) ? asset : null;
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
			_assets.Clear();
		}

		public void Dispose()
		{
			AssetDatabase.ClearInstanceRegistry();
		}
	}
}
