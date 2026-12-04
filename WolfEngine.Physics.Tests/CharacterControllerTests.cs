using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using static WolfEngine.Physics.Tests.PhysicsTestScene;

namespace WolfEngine.Physics.Tests;

[TestFixture]
public sealed class CharacterControllerTests
{
	private const float Gravity = -9.81f;

	private World _world = null!;
	private RigidbodySystem _rigidbodies = null!;
	private CharacterControllerSystem _characters = null!;
	private readonly Dictionary<Entity, float> _verticalSpeeds = new();

	[SetUp]
	public void SetUp()
	{
		_world = new World(WorldTag.Game);
		_rigidbodies = new RigidbodySystem();
		_characters = new CharacterControllerSystem();
		_verticalSpeeds.Clear();
	}

	[TearDown]
	public void TearDown()
	{
		_rigidbodies.OnWorldRemoved(_world);
		_characters.Dispose();
		_rigidbodies.Dispose();
		AssetDatabase.ClearInstanceRegistry();
	}

	[Test]
	public void Move_FallsOntoTheFloorAndStandsOnIt()
	{
		var floor = CreateFloor(_world);
		var character = CreateCharacter(_world, new Vector3(0.0f, 1.0f, 0.0f));

		Walk(character, Vector3.Zero, seconds: 1.0f);

		var controller = _world.GetComponent<CharacterController>(character);
		Assert.Multiple(() =>
		{
			Assert.That(GetWorldPosition(_world, character).Y, Is.EqualTo(0.0f).Within(0.05f));
			Assert.That(controller.IsGrounded, Is.True);
			Assert.That(controller.GroundState, Is.EqualTo(CharacterGroundState.OnGround));
			Assert.That(controller.GroundEntity, Is.EqualTo(floor));
			Assert.That(controller.GroundNormal.Y, Is.GreaterThan(0.99f));
			Assert.That(controller.CollisionFlags.HasFlag(CharacterCollisionFlags.Below), Is.True);
		});
	}

	[Test]
	public void Move_InTheAirIsNotGrounded()
	{
		var character = CreateCharacter(_world, new Vector3(0.0f, 5.0f, 0.0f));

		var flags = _characters.Move(_world, character, new Vector3(0.1f, 0.0f, 0.0f), FixedDeltaTime);

		var controller = _world.GetComponent<CharacterController>(character);
		Assert.Multiple(() =>
		{
			Assert.That(flags, Is.EqualTo(CharacterCollisionFlags.None));
			Assert.That(controller.IsGrounded, Is.False);
			Assert.That(controller.GroundState, Is.EqualTo(CharacterGroundState.InAir));
			Assert.That(GetWorldPosition(_world, character).X, Is.EqualTo(0.1f).Within(0.001f));
			Assert.That(controller.Velocity.X, Is.EqualTo(0.1f / FixedDeltaTime).Within(0.01f));
		});
	}

	[Test]
	public void Move_WalksAcrossTheFloor()
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, Vector3.Zero);

		Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: 1.0f);

		var position = GetWorldPosition(_world, character);
		Assert.Multiple(() =>
		{
			Assert.That(position.X, Is.EqualTo(2.0f).Within(0.05f));
			Assert.That(position.Y, Is.EqualTo(0.0f).Within(0.05f));
			Assert.That(_world.GetComponent<CharacterController>(character).IsGrounded, Is.True);
		});
	}

	[Test]
	public void Move_StopsAtAWallAndReportsTheSide()
	{
		CreateFloor(_world);
		CreateStaticBox(_world, "Wall", new Vector3(3.0f, 2.0f, 0.0f), new Vector3(0.5f, 2.0f, 5.0f));
		var character = CreateCharacter(_world, Vector3.Zero);

		var flags = Walk(character, new Vector3(4.0f, 0.0f, 0.0f), seconds: 2.0f);

		var position = GetWorldPosition(_world, character);
		Assert.Multiple(() =>
		{
			Assert.That(position.X, Is.EqualTo(2.0f).Within(0.05f), "The capsule's side rests against the wall face at x = 2.5.");
			Assert.That(position.Y, Is.EqualTo(0.0f).Within(0.05f));
			Assert.That(flags.HasFlag(CharacterCollisionFlags.Sides), Is.True);
			Assert.That(flags.HasFlag(CharacterCollisionFlags.Below), Is.True);
		});
	}

	[Test]
	public void Move_SlidesAlongAWallItMeetsAtAnAngle()
	{
		CreateFloor(_world);
		CreateStaticBox(_world, "Wall", new Vector3(3.0f, 2.0f, 0.0f), new Vector3(0.5f, 2.0f, 10.0f));
		var character = CreateCharacter(_world, Vector3.Zero);

		Walk(character, new Vector3(2.0f, 0.0f, 2.0f), seconds: 2.0f);

		var position = GetWorldPosition(_world, character);
		Assert.That(position.X, Is.EqualTo(2.0f).Within(0.05f));
		Assert.That(position.Z, Is.GreaterThan(3.5f), "The motion along the wall is kept.");
	}

	[Test]
	public void Move_HitsACeilingAndReportsAbove()
	{
		CreateFloor(_world);
		CreateStaticBox(_world, "Ceiling", new Vector3(0.0f, 2.75f, 0.0f), new Vector3(5.0f, 0.25f, 5.0f));
		var character = CreateCharacter(_world, Vector3.Zero);
		Walk(character, Vector3.Zero, seconds: 0.25f);

		var flags = _characters.Move(_world, character, new Vector3(0.0f, 1.0f, 0.0f), FixedDeltaTime);

		Assert.That(flags.HasFlag(CharacterCollisionFlags.Above), Is.True);
		Assert.That(GetWorldPosition(_world, character).Y, Is.EqualTo(0.5f).Within(0.05f), "The capsule's top stops at the ceiling at y = 2.5.");
	}

	[TestCase(0.25f, true)]
	[TestCase(0.5f, false)]
	public void Move_ClimbsStepsNoTallerThanTheStepOffset(float stepHeight, bool climbs)
	{
		CreateFloor(_world);
		CreateStaticBox(_world, "Step", new Vector3(4.0f, stepHeight * 0.5f, 0.0f), new Vector3(2.0f, stepHeight * 0.5f, 5.0f));
		var character = CreateCharacter(_world, Vector3.Zero);

		Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: 2.0f);

		var position = GetWorldPosition(_world, character);
		if (climbs)
		{
			Assert.That(position.X, Is.GreaterThan(3.0f));
			Assert.That(position.Y, Is.EqualTo(stepHeight).Within(0.05f));
			Assert.That(_world.GetComponent<CharacterController>(character).IsGrounded, Is.True);
		}
		else
		{
			Assert.That(position.X, Is.EqualTo(1.5f).Within(0.05f), "Blocked by the step face at x = 2.");
			Assert.That(position.Y, Is.EqualTo(0.0f).Within(0.05f));
		}
	}

	[Test]
	public void Move_ClimbsAFlightOfStairs()
	{
		CreateFloor(_world);
		for (var i = 1; i <= 6; i++)
		{
			var height = i * 0.2f;
			CreateStaticBox(_world, $"Stair {i}", new Vector3(1.0f + i * 0.4f + 2.0f, height * 0.5f, 0.0f), new Vector3(2.0f, height * 0.5f, 2.0f));
		}

		var character = CreateCharacter(_world, Vector3.Zero);

		Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: 3.0f);

		var position = GetWorldPosition(_world, character);
		Assert.That(position.X, Is.GreaterThan(4.0f));
		Assert.That(position.Y, Is.EqualTo(1.2f).Within(0.05f));
	}

	[Test]
	public void Move_SnapsToTheGroundWalkingDownSteps()
	{
		CreateStaticBox(_world, "Upper", new Vector3(-5.0f, -0.5f, 0.0f), new Vector3(5.0f, 0.5f, 5.0f));
		CreateStaticBox(_world, "Lower", new Vector3(5.0f, -0.75f, 0.0f), new Vector3(5.0f, 0.5f, 5.0f));
		var character = CreateCharacter(_world, new Vector3(-1.0f, 0.0f, 0.0f));
		Walk(character, Vector3.Zero, seconds: 0.25f);

		var wasInAir = false;
		for (var step = 0; step < 60; step++)
		{
			_characters.Move(_world, character, new Vector3(2.0f, 0.0f, 0.0f) * FixedDeltaTime, FixedDeltaTime);
			wasInAir |= _world.GetComponent<CharacterController>(character).GroundState == CharacterGroundState.InAir;
			StepPhysics();
		}

		Assert.That(GetWorldPosition(_world, character).Y, Is.EqualTo(-0.25f).Within(0.05f), "Without gravity in the motion, only snapping takes it down.");
		Assert.That(wasInAir, Is.False);
		Assert.That(_world.GetComponent<CharacterController>(character).IsGrounded, Is.True);
	}

	[TestCase(30.0f, true)]
	[TestCase(60.0f, false)]
	public void Move_WalksUpSlopesWithinTheSlopeLimit(float degrees, bool climbs)
	{
		CreateFloor(_world);
		CreateRamp(_world, new Vector3(1.0f, 0.0f, 0.0f), degrees);
		var character = CreateCharacter(_world, Vector3.Zero);

		Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: 4.0f);

		var position = GetWorldPosition(_world, character);
		var controller = _world.GetComponent<CharacterController>(character);
		if (climbs)
		{
			Assert.That(position.X, Is.GreaterThan(4.0f));
			Assert.That(position.Y, Is.EqualTo((position.X - 1.0f) * MathF.Tan(degrees * MathF.PI / 180.0f)).Within(0.1f));
			Assert.That(controller.IsGrounded, Is.True);
			Assert.That(controller.GroundNormal.Y, Is.EqualTo(MathF.Cos(degrees * MathF.PI / 180.0f)).Within(0.02f));
		}
		else
		{
			Assert.That(position.X, Is.LessThan(1.5f));
			Assert.That(position.Y, Is.LessThan(0.5f));
		}
	}

	[Test]
	public void Move_SlidesDownASlopeSteeperThanTheLimit()
	{
		CreateFloor(_world);
		CreateRamp(_world, new Vector3(-4.0f, 0.0f, 0.0f), 60.0f);
		var start = new Vector3(-2.0f, 2.0f * MathF.Tan(60.0f * MathF.PI / 180.0f) + 0.2f, 0.0f);
		var character = CreateCharacter(_world, start);

		Walk(character, Vector3.Zero, seconds: 0.1f);
		var controller = _world.GetComponent<CharacterController>(character);
		Assert.That(controller.GroundState, Is.EqualTo(CharacterGroundState.OnSteepGround));
		Assert.That(controller.IsGrounded, Is.False);

		Walk(character, Vector3.Zero, seconds: 2.0f);
		Assert.That(GetWorldPosition(_world, character).Y, Is.LessThan(start.Y - 1.0f));
	}

	[Test]
	public void Move_StandsAndWalksOnATerrainHeightfield()
	{
		using var registry = new PhysicsTestAssetRegistry();
		var terrain = CreateTerrain(_world, registry, [TerrainTileCoordinate.Origin], (x, _) => 1.0f + x * 0.1f);
		var character = CreateCharacter(_world, new Vector3(-1.0f, 2.0f, 0.0f));

		Walk(character, Vector3.Zero, seconds: 1.0f);
		var controller = _world.GetComponent<CharacterController>(character);
		Assert.Multiple(() =>
		{
			Assert.That(GetWorldPosition(_world, character).Y, Is.EqualTo(0.9f).Within(0.05f));
			Assert.That(controller.IsGrounded, Is.True);
			Assert.That(controller.GroundEntity, Is.EqualTo(terrain));
			Assert.That(controller.GroundNormal.X, Is.LessThan(-0.05f), "The ground rises along +X, so its normal leans back.");
		});

		Walk(character, new Vector3(1.0f, 0.0f, 0.0f), seconds: 2.0f);
		Assert.That(GetWorldPosition(_world, character).Y, Is.EqualTo(1.1f).Within(0.05f));
	}

	[Test]
	public void Move_CrossesTerrainTileEdgesWithoutCatching()
	{
		using var registry = new PhysicsTestAssetRegistry();
		CreateTerrain(
			_world,
			registry,
			[new TerrainTileCoordinate(0, 0), new TerrainTileCoordinate(1, 0), new TerrainTileCoordinate(2, 0)],
			(x, _) => 1.0f + (x + 2.0f) * 0.15f);
		var character = CreateCharacter(_world, new Vector3(-1.0f, 2.0f, 0.0f));
		Walk(character, Vector3.Zero, seconds: 0.5f);

		var stayedGrounded = true;
		for (var step = 0; step < 300; step++)
		{
			Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: FixedDeltaTime);
			stayedGrounded &= _world.GetComponent<CharacterController>(character).IsGrounded;
		}

		var position = GetWorldPosition(_world, character);
		Assert.Multiple(() =>
		{
			Assert.That(position.X, Is.GreaterThan(7.0f), "It crosses the tile edges at x = 2 and x = 6.");
			Assert.That(position.Y, Is.EqualTo(1.0f + (position.X + 2.0f) * 0.15f).Within(0.05f));
			Assert.That(stayedGrounded, Is.True);
		});
	}

	[Test]
	public void Move_PushesADynamicBody()
	{
		CreateFloor(_world);
		var box = CreateDynamicBox(_world, new Vector3(2.0f, 0.5f, 0.0f), new Vector3(0.5f), 10.0f, Vector3.Zero, 1.0f);
		var character = CreateCharacter(_world, Vector3.Zero);

		Walk(character, new Vector3(1.5f, 0.0f, 0.0f), seconds: 2.0f);

		Assert.That(GetWorldPosition(_world, box).X, Is.GreaterThan(3.0f));
		Assert.That(GetWorldPosition(_world, character).X, Is.GreaterThan(1.5f));
	}

	[Test]
	public void PhysicsUpdate_ADynamicBodyPushesAnIdleCharacter()
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, Vector3.Zero);
		Walk(character, Vector3.Zero, seconds: 0.25f);
		CreateDynamicBox(_world, new Vector3(3.0f, 1.0f, 0.0f), new Vector3(0.5f), 200.0f, new Vector3(-3.0f, 0.0f, 0.0f), 0.0f);

		StepPhysics(steps: 90);

		Assert.That(GetWorldPosition(_world, character).X, Is.LessThan(-0.5f));
	}

	[Test]
	public void Move_IsBlockedByAnotherCharacter()
	{
		CreateFloor(_world);
		var mover = CreateCharacter(_world, Vector3.Zero);
		CreateCharacter(_world, new Vector3(3.0f, 0.0f, 0.0f));
		StepPhysics();

		Walk(mover, new Vector3(2.0f, 0.0f, 0.0f), seconds: 2.0f);

		Assert.That(GetWorldPosition(_world, mover).X, Is.EqualTo(2.0f).Within(0.1f), "Two 0.5 meter capsules touch when their centers are a meter apart.");
	}

	[Test]
	public void Move_IgnoresLayersOutsideItsCollisionMask()
	{
		CreateFloor(_world);
		var wall = CreateStaticBox(_world, "Wall", new Vector3(3.0f, 2.0f, 0.0f), new Vector3(0.5f, 2.0f, 5.0f));
		var wallFilter = CollisionFilter.CreateDefault();
		wallFilter.Layer = 3;
		_world.AddComponent(wall, wallFilter);
		var character = CreateCharacter(_world, Vector3.Zero);
		var characterFilter = CollisionFilter.CreateDefault();
		characterFilter.CollidesWith = uint.MaxValue & ~(1u << 3);
		_world.AddComponent(character, characterFilter);

		Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: 3.0f);

		Assert.That(GetWorldPosition(_world, character).X, Is.GreaterThan(5.0f));
	}
	[TestCase(30.0f, 0.0f)]
	[TestCase(90.0f, 0.0f)]
	[TestCase(-135.0f, 0.0f)]
	[TestCase(180.0f, 0.0f)]
	[TestCase(-60.0f, 0.05f)]
	[TestCase(-135.0f, 0.05f)]
	[TestCase(225.0f, 0.05f)]
	public void Move_AfterTurningAboutYKeepsItsPosition(float yawDegrees, float step)
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, new Vector3(1.0f, 0.0f, 2.0f));
		Walk(character, Vector3.Zero, seconds: 0.25f);
		var start = GetWorldPosition(_world, character);
		var motion = new Vector3(step, 0.0f, -step);
		_characters.TryGetInnerBodyId(_world, character, out var innerBodyId);

		_world.SetWorldRotation(character, CreateYaw(yawDegrees));
		_characters.Move(_world, character, motion, FixedDeltaTime);
		var afterMove = GetWorldPosition(_world, character);
		StepPhysics();
		_characters.Move(_world, character, Vector3.Zero, FixedDeltaTime);
		var afterNextMove = GetWorldPosition(_world, character);

		var expected = start + motion;
		Assert.Multiple(() =>
		{
			Assert.That(Vector3.Distance(afterMove, expected), Is.LessThan(0.001f), "The move after turning goes only as far as asked.");
			Assert.That(Vector3.Distance(afterNextMove, expected), Is.LessThan(0.001f), "The next move doesn't push it either.");
			Assert.That(_characters.TryGetInnerBodyId(_world, character, out var current) && current == innerBodyId, Is.True, "Turning doesn't rebuild the capsule.");
		});
	}

	[Test]
	public void Move_TurningToFaceItsWalkDirectionEveryStepFollowsTheMotion()
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, Vector3.Zero);
		Walk(character, Vector3.Zero, seconds: 0.25f);
		var expected = GetWorldPosition(_world, character);

		// A quarter circle of radius 3 m over 2 seconds, turning to face the way it walks each step, as a navigation agent does.
		const int steps = 120;
		const float radius = 3.0f;
		for (var step = 0; step < steps; step++)
		{
			var angle = MathF.PI * 0.5f * step / steps;
			var nextAngle = MathF.PI * 0.5f * (step + 1) / steps;
			var motion = new Vector3(
				radius * (MathF.Sin(nextAngle) - MathF.Sin(angle)),
				0.0f,
				radius * (MathF.Cos(angle) - MathF.Cos(nextAngle)));
			var yaw = MathF.Atan2(motion.X, motion.Z);

			_world.SetWorldRotation(character, CreateYaw(yaw * 180.0f / MathF.PI));
			_characters.Move(_world, character, motion, FixedDeltaTime);
			StepPhysics();
			expected += motion;
		}

		var position = GetWorldPosition(_world, character);
		Assert.Multiple(() =>
		{
			Assert.That(Vector3.Distance(position, expected), Is.LessThan(0.01f));
			Assert.That(position.X, Is.EqualTo(radius).Within(0.01f));
			Assert.That(position.Z, Is.EqualTo(radius).Within(0.01f));
			Assert.That(_world.GetComponent<CharacterController>(character).IsGrounded, Is.True);
		});
	}

	[Test]
	public void Move_RebuildingTheCapsuleInPlaceDoesNotPushTheCharacter()
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, new Vector3(1.0f, 0.0f, 2.0f));
		Walk(character, Vector3.Zero, seconds: 0.25f);
		var start = GetWorldPosition(_world, character);
		_characters.TryGetInnerBodyId(_world, character, out var oldInnerBodyId);

		_world.GetComponent<CharacterController>(character).Radius = 0.45f;
		_characters.Move(_world, character, Vector3.Zero, FixedDeltaTime);

		_characters.TryGetInnerBodyId(_world, character, out var newInnerBodyId);
		var bodies = PhysicsWorldRegistry.GetOrCreateWorldState(_world).BodyInterface;
		Assert.Multiple(() =>
		{
			Assert.That(newInnerBodyId, Is.Not.EqualTo(oldInnerBodyId), "The capsule was rebuilt.");
			Assert.That(bodies.IsAdded(oldInnerBodyId), Is.False, "The old character's inner body left the physics system.");
			Assert.That(Vector3.Distance(GetWorldPosition(_world, character), start), Is.LessThan(0.001f));
		});
	}

	[Test]
	public void PhysicsUpdate_RemovingACharacterRemovesItsInnerBody()
	{
		var character = CreateCharacter(_world, Vector3.Zero);
		StepPhysics();
		_characters.TryGetInnerBodyId(_world, character, out var innerBodyId);
		var bodies = PhysicsWorldRegistry.GetOrCreateWorldState(_world).BodyInterface;
		Assert.That(bodies.IsAdded(innerBodyId), Is.True);

		_world.RemoveComponent<CharacterController>(character);
		StepPhysics();

		Assert.That(bodies.IsAdded(innerBodyId), Is.False);
	}

	[Test]
	public void Move_StartsFromATeleportedTransform()
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, Vector3.Zero);
		Walk(character, new Vector3(1.0f, 0.0f, 0.0f), seconds: 0.5f);

		_world.SetWorldPosition(character, new Vector3(-5.0f, 0.0f, 4.0f));
		_characters.Move(_world, character, new Vector3(0.1f, -0.01f, 0.0f), FixedDeltaTime);

		var position = GetWorldPosition(_world, character);
		Assert.That(position.X, Is.EqualTo(-4.9f).Within(0.01f));
		Assert.That(position.Z, Is.EqualTo(4.0f).Within(0.01f));
	}

	[Test]
	public void Queries_HitTheCharacterAndCanIgnoreIt()
	{
		var character = CreateCharacter(_world, Vector3.Zero);
		StepPhysics();

		var hitsCharacter = _rigidbodies.TryRaycast(_world, new Vector3(-5.0f, 1.0f, 0.0f), new Vector3(10.0f, 0.0f, 0.0f), out var hit);
		var ignored = _rigidbodies.TryRaycast(_world, new Vector3(-5.0f, 1.0f, 0.0f), new Vector3(10.0f, 0.0f, 0.0f), out _, ignoredEntity: character);

		Assert.Multiple(() =>
		{
			Assert.That(hitsCharacter, Is.True);
			Assert.That(hit.Entity, Is.EqualTo(character));
			Assert.That(hit.Point.X, Is.EqualTo(-0.5f).Within(0.02f));
			Assert.That(ignored, Is.False);
		});
	}

	[Test]
	public void PhysicsUpdate_RemovesTheCharacterWithItsComponentOrWhenDisabled()
	{
		var character = CreateCharacter(_world, Vector3.Zero);
		StepPhysics();
		Assert.That(_characters.GetTrackedCharacterCount(_world), Is.EqualTo(1));

		_world.SetEnabled(character, false);
		StepPhysics();
		Assert.That(_characters.GetTrackedCharacterCount(_world), Is.EqualTo(0));
		Assert.That(_rigidbodies.TryRaycast(_world, new Vector3(-5.0f, 1.0f, 0.0f), new Vector3(10.0f, 0.0f, 0.0f), out _), Is.False);

		_world.SetEnabled(character, true);
		StepPhysics();
		Assert.That(_characters.GetTrackedCharacterCount(_world), Is.EqualTo(1));

		_world.RemoveComponent<CharacterController>(character);
		StepPhysics();
		Assert.That(_characters.GetTrackedCharacterCount(_world), Is.EqualTo(0));
	}

	[Test]
	public void Move_RebuildsTheCapsuleWhenItsSizeChanges()
	{
		CreateFloor(_world);
		CreateStaticBox(_world, "Beam", new Vector3(3.0f, 2.05f, 0.0f), new Vector3(0.25f, 0.25f, 5.0f));
		var character = CreateCharacter(_world, Vector3.Zero);
		Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: 1.5f);
		Assert.That(GetWorldPosition(_world, character).X, Is.LessThan(2.5f), "Standing, it doesn't fit under the beam at y = 1.8.");

		ref var controller = ref _world.GetComponent<CharacterController>(character);
		controller.Height = 1.6f;
		controller.Center = new Vector3(0.0f, 0.8f, 0.0f);
		Walk(character, new Vector3(2.0f, 0.0f, 0.0f), seconds: 1.5f);

		Assert.That(GetWorldPosition(_world, character).X, Is.GreaterThan(4.0f), "Crouched, it fits.");
	}

	[Test]
	public void SimpleMove_FallsUnderGravityAndLands()
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, new Vector3(0.0f, 3.0f, 0.0f));

		var grounded = false;
		var lowestFallSpeed = 0.0f;
		for (var step = 0; step < 120; step++)
		{
			grounded = _characters.SimpleMove(_world, character, new Vector3(1.0f, 5.0f, 0.0f), FixedDeltaTime);
			lowestFallSpeed = MathF.Min(lowestFallSpeed, _world.GetComponent<CharacterController>(character).SimpleMoveFallSpeed);
			StepPhysics();
		}

		var position = GetWorldPosition(_world, character);
		Assert.Multiple(() =>
		{
			Assert.That(grounded, Is.True);
			Assert.That(position.Y, Is.EqualTo(0.0f).Within(0.05f));
			Assert.That(position.X, Is.EqualTo(2.0f).Within(0.05f));
			Assert.That(lowestFallSpeed, Is.LessThan(-5.0f));
			Assert.That(_world.GetComponent<CharacterController>(character).SimpleMoveFallSpeed, Is.EqualTo(0.0f));
		});
	}

	[Test]
	public void Move_WithoutAControllerDoesNothing()
	{
		var entity = _world.CreateEntity("Not a character", Matrix4x4.Identity);

		var flags = _characters.Move(_world, entity, Vector3.UnitX, FixedDeltaTime);

		Assert.That(flags, Is.EqualTo(CharacterCollisionFlags.None));
		Assert.That(GetWorldPosition(_world, entity), Is.EqualTo(Vector3.Zero));
	}

	/// <summary>
	/// Walks the character at a horizontal velocity for a while, one move per fixed step, the way a gameplay system drives
	/// it: on the ground it walks along it, and off the ground it falls with the speed it has built up. Returns the last
	/// move's flags.
	/// </summary>
	private CharacterCollisionFlags Walk(Entity character, Vector3 velocity, float seconds)
	{
		var flags = CharacterCollisionFlags.None;
		var steps = Math.Max(1, (int)MathF.Round(seconds / FixedDeltaTime));
		for (var step = 0; step < steps; step++)
		{
			var verticalSpeed = _verticalSpeeds.GetValueOrDefault(character);
			verticalSpeed = _world.GetComponent<CharacterController>(character).IsGrounded
				? 0.0f
				: verticalSpeed + Gravity * FixedDeltaTime;
			_verticalSpeeds[character] = verticalSpeed;

			var motion = (velocity + new Vector3(0.0f, verticalSpeed, 0.0f)) * FixedDeltaTime;
			flags = _characters.Move(_world, character, motion, FixedDeltaTime);
			StepPhysics();
		}

		return flags;
	}

	private static Quaternion CreateYaw(float degrees)
	{
		return Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees * MathF.PI / 180.0f);
	}

	private void StepPhysics(int steps = 1)
	{
		for (var step = 0; step < steps; step++)
		{
			_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);
			_characters.PhysicsUpdate(FixedDeltaTime, _world);
		}
	}
}
