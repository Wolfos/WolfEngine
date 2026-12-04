using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Rendering;
using static WolfEngine.Physics.Tests.PhysicsTestScene;

namespace WolfEngine.Physics.Tests;

[TestFixture]
public sealed class PhysicsQueryTests
{
	private World _world = null!;
	private RigidbodySystem _system = null!;

	[SetUp]
	public void SetUp()
	{
		_world = new World(WorldTag.Game);
		_system = new RigidbodySystem();
	}

	[TearDown]
	public void TearDown()
	{
		_system.OnWorldRemoved(_world);
		_system.Dispose();
		AssetDatabase.ClearInstanceRegistry();
	}

	[Test]
	public void TrySphereCast_ReturnsTheFirstColliderWithItsDistance()
	{
		var near = CreateStaticBox(_world, "Near", new Vector3(5.0f, 0.0f, 0.0f), new Vector3(0.5f));
		CreateStaticBox(_world, "Far", new Vector3(10.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);

		var hitSomething = _system.TrySphereCast(_world, Vector3.Zero, 0.5f, new Vector3(2.0f, 0.0f, 0.0f), 20.0f, out var hit);

		Assert.Multiple(() =>
		{
			Assert.That(hitSomething, Is.True);
			Assert.That(hit.Entity, Is.EqualTo(near));
			Assert.That(hit.Distance, Is.EqualTo(4.0f).Within(0.02f), "The sphere's front reaches the face at x = 4.5 after 4 meters.");
			Assert.That(hit.Fraction, Is.EqualTo(0.2f).Within(0.002f));
			Assert.That(hit.Point.X, Is.EqualTo(4.5f).Within(0.02f));
			Assert.That(hit.Normal.X, Is.LessThan(-0.99f));
		});
	}

	[Test]
	public void TrySphereCast_StopsAtTheMaximumDistance()
	{
		CreateStaticBox(_world, "Box", new Vector3(5.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);

		Assert.That(_system.TrySphereCast(_world, Vector3.Zero, 0.5f, Vector3.UnitX, 3.9f, out _), Is.False);
		Assert.That(_system.TrySphereCast(_world, Vector3.Zero, 0.5f, Vector3.UnitX, 4.1f, out _), Is.True);
	}

	[Test]
	public void Queries_SkipLayersOutsideTheMaskAndTheIgnoredEntity()
	{
		var onLayerTwo = CreateStaticBox(_world, "Layer 2", new Vector3(5.0f, 0.0f, 0.0f), new Vector3(0.5f));
		var filter = CollisionFilter.CreateDefault();
		filter.Layer = 2;
		_world.AddComponent(onLayerTwo, filter);
		var behind = CreateStaticBox(_world, "Behind", new Vector3(8.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var withoutLayerTwo = uint.MaxValue & ~(1u << 2);
		var overlaps = new PhysicsOverlapHit[4];

		Assert.Multiple(() =>
		{
			Assert.That(_system.TrySphereCast(_world, Vector3.Zero, 0.25f, Vector3.UnitX, 20.0f, out var maskedHit, withoutLayerTwo), Is.True);
			Assert.That(maskedHit.Entity, Is.EqualTo(behind));
			Assert.That(_system.TryBoxCast(_world, Vector3.Zero, new Vector3(0.25f), Quaternion.Identity, Vector3.UnitX, 20.0f, out var ignoredHit, ignoredEntity: onLayerTwo), Is.True);
			Assert.That(ignoredHit.Entity, Is.EqualTo(behind));
			Assert.That(_system.OverlapSphere(_world, new Vector3(5.0f, 0.0f, 0.0f), 1.0f, new List<PhysicsOverlapHit>(), 1u << 2), Is.EqualTo(1));
			Assert.That(_system.OverlapSphere(_world, new Vector3(5.0f, 0.0f, 0.0f), 1.0f, new List<PhysicsOverlapHit>(), withoutLayerTwo), Is.EqualTo(0));
		});

		var count = _system.OverlapBoxNonAlloc(_world, new Vector3(6.5f, 0.0f, 0.0f), new Vector3(2.0f, 0.5f, 0.5f), Quaternion.Identity, overlaps, withoutLayerTwo);
		Assert.That(count, Is.EqualTo(1));
		Assert.That(overlaps[0].Entity, Is.EqualTo(behind));
	}

	[Test]
	public void SphereCastNonAlloc_ReturnsHitsClosestFirstAndKeepsTheClosestWhenFull()
	{
		var first = CreateStaticBox(_world, "First", new Vector3(3.0f, 0.0f, 0.0f), new Vector3(0.5f));
		var second = CreateStaticBox(_world, "Second", new Vector3(6.0f, 0.0f, 0.0f), new Vector3(0.5f));
		var third = CreateStaticBox(_world, "Third", new Vector3(9.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var all = new PhysicsShapeCastHit[8];
		var two = new PhysicsShapeCastHit[2];

		var allCount = _system.SphereCastNonAlloc(_world, Vector3.Zero, 0.25f, Vector3.UnitX, 20.0f, all);
		var twoCount = _system.SphereCastNonAlloc(_world, Vector3.Zero, 0.25f, Vector3.UnitX, 20.0f, two);

		Assert.Multiple(() =>
		{
			Assert.That(allCount, Is.EqualTo(3));
			Assert.That(all[0].Entity, Is.EqualTo(first));
			Assert.That(all[1].Entity, Is.EqualTo(second));
			Assert.That(all[2].Entity, Is.EqualTo(third));
			Assert.That(all[2].Distance, Is.EqualTo(8.25f).Within(0.02f));
			Assert.That(twoCount, Is.EqualTo(2));
			Assert.That(two[0].Entity, Is.EqualTo(first));
			Assert.That(two[1].Entity, Is.EqualTo(second));
		});
	}

	[Test]
	public void SphereCastAll_FillsTheCollection()
	{
		CreateStaticBox(_world, "First", new Vector3(3.0f, 0.0f, 0.0f), new Vector3(0.5f));
		CreateStaticBox(_world, "Second", new Vector3(6.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var hits = new List<PhysicsShapeCastHit> { default };

		var count = _system.SphereCastAll(_world, Vector3.Zero, 0.25f, Vector3.UnitX, 20.0f, hits);

		Assert.That(count, Is.EqualTo(2));
		Assert.That(hits, Has.Count.EqualTo(2));
		Assert.That(hits[0].Distance, Is.LessThan(hits[1].Distance));
	}

	[Test]
	public void TryBoxCast_UsesTheBoxOrientation()
	{
		CreateStaticBox(_world, "Wall", new Vector3(5.0f, 0.0f, 0.0f), new Vector3(0.5f, 5.0f, 5.0f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var halfExtents = new Vector3(1.0f, 0.1f, 0.1f);
		var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);

		_system.TryBoxCast(_world, Vector3.Zero, halfExtents, Quaternion.Identity, Vector3.UnitX, 20.0f, out var alongCast);
		_system.TryBoxCast(_world, Vector3.Zero, halfExtents, turned, Vector3.UnitX, 20.0f, out var acrossCast);

		Assert.That(alongCast.Distance, Is.EqualTo(3.5f).Within(0.02f));
		Assert.That(acrossCast.Distance, Is.EqualTo(4.4f).Within(0.02f));
	}

	[Test]
	public void BoxCastAllAndNonAlloc_ReturnEveryCollider()
	{
		CreateStaticBox(_world, "First", new Vector3(3.0f, 0.0f, 0.0f), new Vector3(0.5f));
		CreateStaticBox(_world, "Second", new Vector3(6.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var span = new PhysicsShapeCastHit[4];
		var list = new List<PhysicsShapeCastHit>();

		Assert.That(_system.BoxCastAll(_world, Vector3.Zero, new Vector3(0.25f), Quaternion.Identity, Vector3.UnitX, 20.0f, list), Is.EqualTo(2));
		Assert.That(_system.BoxCastNonAlloc(_world, Vector3.Zero, new Vector3(0.25f), Quaternion.Identity, Vector3.UnitX, 20.0f, span), Is.EqualTo(2));
		Assert.That(span[0].Distance, Is.EqualTo(2.25f).Within(0.02f));
	}

	[Test]
	public void OverlapSphere_FindsCollidersWithinTheRadiusOnly()
	{
		var near = CreateStaticBox(_world, "Near", new Vector3(1.5f, 0.0f, 0.0f), new Vector3(0.5f));
		CreateStaticBox(_world, "Far", new Vector3(5.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var hits = new List<PhysicsOverlapHit>();

		var count = _system.OverlapSphere(_world, Vector3.Zero, 1.25f, hits);

		Assert.That(count, Is.EqualTo(1));
		Assert.That(hits[0].Entity, Is.EqualTo(near));
		Assert.That(hits[0].PenetrationDepth, Is.EqualTo(0.25f).Within(0.02f));
	}

	[Test]
	public void OverlapBox_UsesTheBoxOrientation()
	{
		CreateStaticBox(_world, "Post", new Vector3(1.5f, 0.0f, 0.0f), new Vector3(0.25f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var halfExtents = new Vector3(0.25f, 0.25f, 2.0f);
		var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
		var hits = new PhysicsOverlapHit[4];

		Assert.That(_system.OverlapBoxNonAlloc(_world, Vector3.Zero, halfExtents, Quaternion.Identity, hits), Is.EqualTo(0));
		Assert.That(_system.OverlapBoxNonAlloc(_world, Vector3.Zero, halfExtents, turned, hits), Is.EqualTo(1));
		Assert.That(_system.OverlapBox(_world, Vector3.Zero, halfExtents, turned, new List<PhysicsOverlapHit>()), Is.EqualTo(1));
	}

	[Test]
	public void OverlapCapsuleNonAlloc_MatchesOverlapCapsule()
	{
		CreateStaticBox(_world, "Box", new Vector3(0.0f, 0.0f, 0.0f), new Vector3(0.5f));
		CreateStaticBox(_world, "Away", new Vector3(5.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var capsule = CapsuleCollider.CreateDefault();
		var hits = new PhysicsOverlapHit[4];

		var nonAlloc = _system.OverlapCapsuleNonAlloc(_world, new Vector3(0.0f, 1.0f, 0.0f), Quaternion.Identity, capsule, hits);
		var collected = _system.OverlapCapsule(_world, new Vector3(0.0f, 1.0f, 0.0f), Quaternion.Identity, capsule, new List<PhysicsOverlapHit>());

		Assert.That(nonAlloc, Is.EqualTo(1));
		Assert.That(collected, Is.EqualTo(1));
	}

	[Test]
	public void Overlaps_ReportAMeshColliderOnce()
	{
		var floor = _world.CreateEntity("Floor Mesh", Matrix4x4.Identity);
		_world.AddComponent(floor, new MeshCollider
		{
			MeshAsset = new AssetRef<Mesh> { NodeId = Guid.NewGuid() },
			Mesh = new Mesh(
				[
					new Vector4(-1.0f, 0.0f, -1.0f, 1.0f),
					new Vector4(1.0f, 0.0f, -1.0f, 1.0f),
					new Vector4(1.0f, 0.0f, 1.0f, 1.0f),
					new Vector4(-1.0f, 0.0f, 1.0f, 1.0f)
				],
				[0u, 1u, 2u, 0u, 2u, 3u])
		});
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var hits = new PhysicsOverlapHit[8];

		var count = _system.OverlapSphereNonAlloc(_world, Vector3.Zero, 0.5f, hits);

		Assert.That(count, Is.EqualTo(1), "The sphere touches both triangles of one collider.");
		Assert.That(hits[0].Entity, Is.EqualTo(floor));
	}

	[Test]
	public void RaycastAllAndNonAlloc_ReturnEveryColliderClosestFirst()
	{
		var first = CreateStaticBox(_world, "First", new Vector3(3.0f, 0.0f, 0.0f), new Vector3(0.5f));
		var second = CreateStaticBox(_world, "Second", new Vector3(6.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var list = new List<PhysicsRaycastHit>();
		var one = new PhysicsRaycastHit[1];

		var allCount = _system.RaycastAll(_world, Vector3.Zero, new Vector3(5.0f, 0.0f, 0.0f), 20.0f, list);
		var oneCount = _system.RaycastNonAlloc(_world, Vector3.Zero, Vector3.UnitX, 20.0f, one);

		Assert.Multiple(() =>
		{
			Assert.That(allCount, Is.EqualTo(2));
			Assert.That(list[0].Entity, Is.EqualTo(first));
			Assert.That(list[0].Distance, Is.EqualTo(2.5f).Within(0.01f));
			Assert.That(list[0].Normal.X, Is.LessThan(-0.99f));
			Assert.That(list[1].Entity, Is.EqualTo(second));
			Assert.That(list[1].Distance, Is.EqualTo(5.5f).Within(0.01f));
			Assert.That(oneCount, Is.EqualTo(1));
			Assert.That(one[0].Entity, Is.EqualTo(first));
		});
	}

	[Test]
	public void TryRaycast_ReportsTheDistance()
	{
		CreateStaticBox(_world, "Box", new Vector3(3.0f, 0.0f, 0.0f), new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);

		_system.TryRaycast(_world, Vector3.Zero, new Vector3(10.0f, 0.0f, 0.0f), out var hit);

		Assert.That(hit.Distance, Is.EqualTo(2.5f).Within(0.01f));
	}

	[Test]
	public void Queries_RejectUnusableArguments()
	{
		CreateStaticBox(_world, "Box", Vector3.Zero, new Vector3(0.5f));
		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var hits = new PhysicsOverlapHit[2];

		Assert.Multiple(() =>
		{
			Assert.That(_system.TrySphereCast(_world, new Vector3(-5.0f, 0.0f, 0.0f), 0.0f, Vector3.UnitX, 10.0f, out _), Is.False);
			Assert.That(_system.TrySphereCast(_world, new Vector3(-5.0f, 0.0f, 0.0f), 0.5f, Vector3.Zero, 10.0f, out _), Is.False);
			Assert.That(_system.TrySphereCast(_world, new Vector3(-5.0f, 0.0f, 0.0f), 0.5f, Vector3.UnitX, float.PositiveInfinity, out _), Is.False);
			Assert.That(_system.TryBoxCast(_world, new Vector3(-5.0f, 0.0f, 0.0f), new Vector3(0.5f, 0.0f, 0.5f), Quaternion.Identity, Vector3.UnitX, 10.0f, out _), Is.False);
			Assert.That(_system.OverlapSphereNonAlloc(_world, Vector3.Zero, -1.0f, hits), Is.EqualTo(0));
			Assert.That(_system.OverlapSphereNonAlloc(_world, Vector3.Zero, 1.0f, Span<PhysicsOverlapHit>.Empty), Is.EqualTo(0));
		});
	}

	[Test]
	public void NonAllocQueries_DoNotAllocateOnceWarm()
	{
		for (var i = 0; i < 20; i++)
		{
			CreateStaticBox(_world, $"Box {i}", new Vector3(i * 2.0f, 0.0f, 0.0f), new Vector3(0.5f));
		}

		_system.PhysicsUpdate(FixedDeltaTime, _world);
		var castHits = new PhysicsShapeCastHit[32];
		var overlapHits = new PhysicsOverlapHit[32];
		var rayHits = new PhysicsRaycastHit[32];
		RunNonAllocQueries(castHits, overlapHits, rayHits);

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 100; i++)
		{
			RunNonAllocQueries(castHits, overlapHits, rayHits);
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		TestContext.Out.WriteLine($"Allocated {allocated} bytes over 100 rounds of 4 non-alloc queries.");
		Assert.That(allocated / 400.0, Is.LessThan(512.0), "Bytes per query: JoltPhysicsSharp's collectors may allocate a little, but not per hit.");
	}

	private void RunNonAllocQueries(PhysicsShapeCastHit[] castHits, PhysicsOverlapHit[] overlapHits, PhysicsRaycastHit[] rayHits)
	{
		_system.SphereCastNonAlloc(_world, new Vector3(-2.0f, 0.0f, 0.0f), 0.25f, Vector3.UnitX, 50.0f, castHits);
		_system.BoxCastNonAlloc(_world, new Vector3(-2.0f, 0.0f, 0.0f), new Vector3(0.25f), Quaternion.Identity, Vector3.UnitX, 50.0f, castHits);
		_system.OverlapSphereNonAlloc(_world, new Vector3(10.0f, 0.0f, 0.0f), 4.0f, overlapHits);
		_system.RaycastNonAlloc(_world, new Vector3(-2.0f, 0.0f, 0.0f), Vector3.UnitX, 50.0f, rayHits);
	}
}
