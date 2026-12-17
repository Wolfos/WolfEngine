using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using static WolfEngine.Physics.Tests.PhysicsTestScene;

namespace WolfEngine.Physics.Tests;

[TestFixture]
public sealed class PhysicsServicesTests
{
	private ServiceProvider _services = null!;
	private readonly List<World> _worlds = new();

	/// <summary>The provider's system, which the provider disposes.</summary>
	private RigidbodySystem Rigidbodies => _services.GetRequiredService<RigidbodySystem>();

	[SetUp]
	public void SetUp()
	{
		var services = new ServiceCollection();
		WolfEnginePhysics.ConfigureServices(services);
		_services = services.BuildServiceProvider();
	}

	[TearDown]
	public void TearDown()
	{
		foreach (var world in _worlds)
		{
			Rigidbodies.OnWorldRemoved(world);
		}

		_worlds.Clear();
		_services.Dispose();
		AssetDatabase.ClearInstanceRegistry();
	}

	[Test]
	public void ConfigureServices_RegistersEachServiceAsOneInstance()
	{
		Assert.Multiple(() =>
		{
			Assert.That(_services.GetRequiredService<IPhysicsQueries>(), Is.SameAs(_services.GetRequiredService<IPhysicsQueries>()));
			Assert.That(_services.GetRequiredService<IPhysicsSensors>(), Is.SameAs(_services.GetRequiredService<IPhysicsSensors>()));
			Assert.That(
				_services.GetRequiredService<ICharacterControllerService>(),
				Is.SameAs(_services.GetRequiredService<ICharacterControllerService>()));
			Assert.That(_services.GetRequiredService<CharacterControllerSystem>(), Is.Not.Null);
		});
	}

	[Test]
	public void Queries_FindTheCollidersOfTheWorldTheyAreGiven()
	{
		var queries = _services.GetRequiredService<IPhysicsQueries>();
		var first = CreateWorld();
		var second = CreateWorld();
		var nearBox = CreateStaticBox(first, "Near", new Vector3(3.0f, 0.0f, 0.0f), new Vector3(0.5f));
		var farBox = CreateStaticBox(second, "Far", new Vector3(8.0f, 0.0f, 0.0f), new Vector3(0.5f));
		Rigidbodies.PhysicsUpdate(FixedDeltaTime, first);
		Rigidbodies.PhysicsUpdate(FixedDeltaTime, second);

		var hitFirst = queries.TryRaycast(first, Vector3.Zero, new Vector3(20.0f, 0.0f, 0.0f), out var firstHit);
		var hitSecond = queries.TryRaycast(second, Vector3.Zero, new Vector3(20.0f, 0.0f, 0.0f), out var secondHit);

		Assert.Multiple(() =>
		{
			Assert.That(hitFirst, Is.True);
			Assert.That(firstHit.Entity, Is.EqualTo(nearBox));
			Assert.That(firstHit.Distance, Is.EqualTo(2.5f).Within(0.01f));
			Assert.That(hitSecond, Is.True);
			Assert.That(secondHit.Entity, Is.EqualTo(farBox));
			Assert.That(secondHit.Distance, Is.EqualTo(7.5f).Within(0.01f));
		});
	}

	[Test]
	public void Queries_SeeAWorldThatAnotherRigidbodySystemSteps()
	{
		var queries = _services.GetRequiredService<IPhysicsQueries>();
		var world = CreateWorld();
		var box = CreateStaticBox(world, "Box", new Vector3(0.0f, 0.0f, 4.0f), new Vector3(0.5f));
		using var otherSystem = new RigidbodySystem();
		otherSystem.PhysicsUpdate(FixedDeltaTime, world);

		var hits = new List<PhysicsOverlapHit>();
		var count = queries.OverlapSphere(world, new Vector3(0.0f, 0.0f, 4.0f), 1.0f, hits);

		Assert.That(count, Is.EqualTo(1));
		Assert.That(hits[0].Entity, Is.EqualTo(box));
	}

	[Test]
	public void SensorCallbacks_SeeOnlyTheWorldTheyWereRegisteredFor()
	{
		var sensors = _services.GetRequiredService<IPhysicsSensors>();
		var registered = CreateWorld();
		var other = CreateWorld();
		CreateSensorContact(registered);
		CreateSensorContact(other);
		var callbackWorlds = new List<World>();
		using var subscription = sensors.RegisterSensorCallback<Pad, Visitor>(
			registered,
			(world, _, _, _) => callbackWorlds.Add(world));

		Rigidbodies.PhysicsUpdate(FixedDeltaTime, registered);
		Rigidbodies.PhysicsUpdate(FixedDeltaTime, other);

		Assert.That(callbackWorlds, Is.Not.Empty);
		Assert.That(callbackWorlds, Is.All.SameAs(registered));
	}

	[Test]
	public void SensorCallbacks_AreDispatchedByWhicheverSystemStepsTheWorld()
	{
		var sensors = _services.GetRequiredService<IPhysicsSensors>();
		var world = CreateWorld();
		var (pad, visitor) = CreateSensorContact(world);
		var contacts = new List<(Entity Sensor, Entity Other)>();
		using var subscription = sensors.RegisterSensorCallback<Pad, Visitor>(
			world,
			(_, sensor, otherEntity, _) => contacts.Add((sensor, otherEntity)));
		using var otherSystem = new RigidbodySystem();

		otherSystem.PhysicsUpdate(FixedDeltaTime, world);

		Assert.That(contacts, Is.Not.Empty);
		Assert.That(contacts[0], Is.EqualTo((pad, visitor)));
	}

	[Test]
	public void SensorCallbacks_EndWhenTheWorldIsRemoved()
	{
		var sensors = _services.GetRequiredService<IPhysicsSensors>();
		var world = CreateWorld();
		CreateSensorContact(world);
		var callbackCount = 0;
		var subscription = sensors.RegisterSensorCallback<Pad, Visitor>(world, (_, _, _, _) => callbackCount++);
		Rigidbodies.PhysicsUpdate(FixedDeltaTime, world);
		Assert.That(callbackCount, Is.GreaterThan(0));

		Rigidbodies.OnWorldRemoved(world);
		var countAfterRemoval = callbackCount;
		Rigidbodies.PhysicsUpdate(FixedDeltaTime, world);
		subscription.Dispose();
		subscription.Dispose();

		Assert.That(callbackCount, Is.EqualTo(countAfterRemoval));
	}

	[Test]
	public void CharacterControllerService_MovesTheCharacterAtOnce()
	{
		var characters = _services.GetRequiredService<ICharacterControllerService>();
		var world = CreateWorld();
		var character = CreateCharacter(world, new Vector3(0.0f, 5.0f, 0.0f));

		var flags = characters.Move(world, character, new Vector3(0.1f, 0.0f, 0.0f), FixedDeltaTime);

		Assert.Multiple(() =>
		{
			Assert.That(flags, Is.EqualTo(CharacterCollisionFlags.None));
			Assert.That(GetWorldPosition(world, character).X, Is.EqualTo(0.1f).Within(0.001f));
			Assert.That(world.GetComponent<CharacterController>(character).IsGrounded, Is.False);
		});
	}

	[Test]
	public void CharacterControllerService_SimpleMoveFallsOntoTheFloor()
	{
		var characters = _services.GetRequiredService<ICharacterControllerService>();
		var characterSystem = _services.GetRequiredService<CharacterControllerSystem>();
		var world = CreateWorld();
		CreateFloor(world);
		var character = CreateCharacter(world, new Vector3(0.0f, 1.0f, 0.0f));

		var grounded = false;
		for (var step = 0; step < 60; step++)
		{
			grounded = characters.SimpleMove(world, character, Vector3.Zero, FixedDeltaTime);
			Rigidbodies.PhysicsUpdate(FixedDeltaTime, world);
			characterSystem.PhysicsUpdate(FixedDeltaTime, world);
		}

		Assert.That(grounded, Is.True);
		Assert.That(GetWorldPosition(world, character).Y, Is.EqualTo(0.0f).Within(0.05f));
	}

	private World CreateWorld()
	{
		var world = new World(WorldTag.Game);
		_worlds.Add(world);

		return world;
	}

	/// <summary>A static sensor pad and a body without gravity that starts inside it.</summary>
	private static (Entity Pad, Entity Visitor) CreateSensorContact(World world)
	{
		var pad = world.CreateEntity("Pad", Matrix4x4.Identity);
		world.AddComponent(pad, BoxCollider.CreateDefault());
		world.AddComponent(pad, new Pad());
		var padBody = Rigidbody.CreateDefault();
		padBody.BodyType = RigidbodyBodyType.Static;
		padBody.IsSensor = true;
		world.AddComponent(pad, padBody);

		var visitor = world.CreateEntity("Visitor", Matrix4x4.Identity);
		world.AddComponent(visitor, BoxCollider.CreateDefault());
		world.AddComponent(visitor, new Visitor());
		var visitorBody = Rigidbody.CreateDefault();
		visitorBody.GravityFactor = 0.0f;
		world.AddComponent(visitor, visitorBody);

		return (pad, visitor);
	}

	private struct Pad : IEntityComponent
	{
	}

	private struct Visitor : IEntityComponent
	{
	}
}
