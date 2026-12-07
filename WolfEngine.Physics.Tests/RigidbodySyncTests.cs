using System.Numerics;
using JoltPhysicsSharp;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine.Physics.Tests;

/// <summary>
/// The physics step only compares bodies something changed for, so each kind of change has to be noticed on its own. Every
/// test steps until nothing is new before it makes its change.
/// </summary>
[TestFixture]
public sealed class RigidbodySyncTests
{
	private const float FixedDeltaTime = 1.0f / 60.0f;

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
		_system.Dispose();
		AssetDatabase.ClearInstanceRegistry();
	}

	[Test]
	public void StaticColliderEditedInPlace_IsResized()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.GetComponent<BoxCollider>(entity).HalfExtents = new Vector3(0.5f, 3.0f, 0.5f);
		Step();

		Assert.That(GetTop(), Is.EqualTo(3.0f).Within(0.01f));
	}

	[Test]
	public void CollisionFilterRemoved_RestoresTheDefaultLayer()
	{
		var entity = CreateStaticBox();
		_world.AddComponent(entity, new CollisionFilter { Layer = 3, CollidesWith = uint.MaxValue });
		Settle();
		Assert.That(HitsLayer(3), Is.True);

		_world.RemoveComponent<CollisionFilter>(entity);
		Step();

		Assert.That(HitsLayer(3), Is.False);
		Assert.That(HitsLayer(CollisionFilter.DefaultLayer), Is.True);
	}

	[Test]
	public void CollisionFilterAdded_AppliesToAnExistingBody()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.AddComponent(entity, new CollisionFilter { Layer = 3, CollidesWith = uint.MaxValue });
		Step();

		Assert.That(HitsLayer(3), Is.True);
	}

	[Test]
	public void ColliderDisabledAndEnabled_RemovesAndRestoresTheBody()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.SetEnabled<BoxCollider>(entity, false);
		Step();
		Assert.That(HasBody(entity), Is.False);

		_world.SetEnabled<BoxCollider>(entity, true);
		Step();
		Assert.That(HasBody(entity), Is.True);
	}

	[Test]
	public void EntityDisabledAndEnabled_RemovesAndRestoresTheBody()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.SetEnabled(entity, false);
		Step();
		Assert.That(HasBody(entity), Is.False);

		_world.SetEnabled(entity, true);
		Step();
		Assert.That(HasBody(entity), Is.True);
	}

	[Test]
	public void ColliderReplacedByAnotherKind_ChangesShape()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.RemoveComponent<BoxCollider>(entity);
		var sphere = SphereCollider.CreateDefault();
		sphere.Radius = 2.0f;
		_world.AddComponent(entity, sphere);
		Step();

		Assert.That(GetTop(), Is.EqualTo(2.0f).Within(0.01f));
	}

	[Test]
	public void ColliderRemoved_IsGoneFromAQueryBeforeTheNextStep()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.RemoveComponent<BoxCollider>(entity);

		Assert.That(TryGetTop(out _), Is.False);
	}

	[Test]
	public void ColliderAdded_IsFoundByAQueryBeforeTheNextStep()
	{
		Settle();

		CreateStaticBox();

		Assert.That(TryGetTop(out _), Is.True);
	}

	[Test]
	public void ChangeSeenByAQuery_IsStillAppliedByTheNextStep()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.GetComponent<BoxCollider>(entity).HalfExtents = new Vector3(0.5f, 3.0f, 0.5f);
		_world.AddComponent(entity, new CollisionFilter { Layer = 3, CollidesWith = uint.MaxValue });
		TryGetTop(out _);
		Step();

		Assert.That(GetTop(), Is.EqualTo(3.0f).Within(0.01f));
		Assert.That(HitsLayer(3), Is.True);
	}

	[Test]
	public void RigidbodyAddedAndRemoved_ChangesMotionType()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.AddComponent(entity, Rigidbody.CreateDefault());
		Step();
		Assert.That(GetMotionType(entity), Is.EqualTo(MotionType.Dynamic));

		_world.RemoveComponent<Rigidbody>(entity);
		Step();
		Assert.That(GetMotionType(entity), Is.EqualTo(MotionType.Static));
	}

	[Test]
	public void StaticRigidbodyMadeDynamic_Falls()
	{
		var entity = CreateStaticBox();
		var rigidbody = Rigidbody.CreateDefault();
		rigidbody.BodyType = RigidbodyBodyType.Static;
		_world.AddComponent(entity, rigidbody);
		Settle();

		_world.GetComponent<Rigidbody>(entity).BodyType = RigidbodyBodyType.Dynamic;
		Settle();

		Assert.That(_world.GetComponent<LocalTransform>(entity).LocalPosition.Y, Is.LessThan(0.0f));
	}

	[Test]
	public void MeshThatLoadsLate_GetsItsBody()
	{
		var entity = _world.CreateEntity("Mesh", Matrix4x4.Identity);
		_world.AddComponent(entity, new MeshCollider());
		Settle();
		Assert.That(HasBody(entity), Is.False);

		ref var collider = ref _world.GetComponent<MeshCollider>(entity);
		collider.MeshAsset = new AssetRef<Mesh> { NodeId = Guid.NewGuid() };
		collider.Mesh = CreateQuadMesh();
		Step();

		Assert.That(HasBody(entity), Is.True);
	}

	[Test]
	public void DynamicMeshThatLosesItsRigidbody_GetsItsBody()
	{
		var entity = _world.CreateEntity("Mesh", Matrix4x4.Identity);
		_world.AddComponent(entity, new MeshCollider
		{
			MeshAsset = new AssetRef<Mesh> { NodeId = Guid.NewGuid() },
			Mesh = CreateQuadMesh()
		});
		_world.AddComponent(entity, Rigidbody.CreateDefault());
		Settle();
		Assert.That(HasBody(entity), Is.False);

		_world.RemoveComponent<Rigidbody>(entity);
		Step();

		Assert.That(HasBody(entity), Is.True);
	}

	[Test]
	public void EntityDestroyedAndItsIndexReused_GetsItsOwnBody()
	{
		var first = CreateStaticBox();
		Settle();

		_world.DestroyEntity(first);
		var second = CreateStaticBox();
		Step();

		Assert.That(HasBody(first), Is.False);
		Assert.That(HasBody(second), Is.True);
		Assert.That(_system.GetTrackedBodyCount(_world), Is.EqualTo(1));
	}

	[Test]
	public void StaticBodyMoved_FollowsItsEntity()
	{
		var entity = CreateStaticBox();
		Settle();

		_world.SetLocalPosition(entity, new Vector3(0.0f, 4.0f, 0.0f));
		Step();

		Assert.That(GetTop(), Is.EqualTo(4.5f).Within(0.01f));
	}

	[Test]
	public void VehicleRemoved_LeavesAnOrdinaryBody()
	{
		var entity = CreateStaticBox();
		_world.AddComponent(entity, Rigidbody.CreateDefault());
		_world.AddComponent(entity, Vehicle.CreateDefault());
		_world.AddComponent(entity, VehicleInput.CreateDefault());
		using var vehicles = new VehicleSystem();
		StepWithVehicles(vehicles);
		Assert.That(vehicles.GetTrackedVehicleCount(_world), Is.EqualTo(1));

		_world.RemoveComponent<Vehicle>(entity);
		StepWithVehicles(vehicles);

		Assert.That(vehicles.GetTrackedVehicleCount(_world), Is.EqualTo(0));
		Assert.That(HasBody(entity), Is.True);
		Assert.That(GetMotionType(entity), Is.EqualTo(MotionType.Dynamic));
	}

	private Entity CreateStaticBox()
	{
		var entity = _world.CreateEntity("Box", Matrix4x4.Identity);
		_world.AddComponent(entity, BoxCollider.CreateDefault());

		return entity;
	}

	private void Step()
	{
		_system.PhysicsUpdate(FixedDeltaTime, _world);
	}

	private void Settle()
	{
		for (var i = 0; i < 3; i++)
		{
			Step();
		}
	}

	private void StepWithVehicles(VehicleSystem vehicles)
	{
		for (var i = 0; i < 3; i++)
		{
			vehicles.PhysicsUpdate(FixedDeltaTime, _world);
			Step();
		}
	}

	private bool HasBody(Entity entity)
	{
		return _system.TryGetTrackedBodyId(_world, entity, out _);
	}

	private MotionType GetMotionType(Entity entity)
	{
		Assert.That(_system.TryGetBodyMotionType(_world, entity, out var motionType), Is.True);

		return motionType;
	}

	private bool HitsLayer(uint layer)
	{
		return _system.TryRaycast(
			_world,
			new Vector3(0.0f, 10.0f, 0.0f),
			new Vector3(0.0f, -20.0f, 0.0f),
			out _,
			layerMask: 1u << (int)layer);
	}

	private bool TryGetTop(out float height)
	{
		var found = _system.TryRaycast(_world, new Vector3(0.0f, 10.0f, 0.0f), new Vector3(0.0f, -20.0f, 0.0f), out var hit);
		height = hit.Point.Y;

		return found;
	}

	private float GetTop()
	{
		Assert.That(TryGetTop(out var height), Is.True);

		return height;
	}

	private static Mesh CreateQuadMesh()
	{
		return new Mesh(
			[
				new Vector4(-1.0f, 0.0f, -1.0f, 1.0f),
				new Vector4(1.0f, 0.0f, -1.0f, 1.0f),
				new Vector4(1.0f, 0.0f, 1.0f, 1.0f),
				new Vector4(-1.0f, 0.0f, 1.0f, 1.0f)
			],
			[0u, 1u, 2u, 0u, 2u, 3u]);
	}
}
