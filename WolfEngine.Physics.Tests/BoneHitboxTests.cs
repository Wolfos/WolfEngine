using System.Numerics;
using MotionType = JoltPhysicsSharp.MotionType;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using static WolfEngine.Physics.Tests.PhysicsTestScene;

namespace WolfEngine.Physics.Tests;

[TestFixture]
public sealed class BoneHitboxTests
{
	private const uint HitboxLayer = 5;

	private readonly Skeleton _skeleton = new(
		"rig",
		["root", "hand"],
		[-1, 0],
		[BoneTransform.Identity, new BoneTransform(Vector3.UnitY, Quaternion.Identity, Vector3.One)],
		[Matrix4x4.Identity, Matrix4x4.CreateTranslation(0.0f, -1.0f, 0.0f)]);

	private World _world = null!;
	private RigidbodySystem _rigidbodies = null!;
	private AnimationSystem _animation = null!;
	private BoneHitboxSystem _hitboxes = null!;

	[SetUp]
	public void SetUp()
	{
		_world = new World(WorldTag.Game);
		_rigidbodies = new RigidbodySystem();
		_animation = new AnimationSystem();
		_hitboxes = new BoneHitboxSystem();
	}

	[TearDown]
	public void TearDown()
	{
		_rigidbodies.OnWorldRemoved(_world);
		_rigidbodies.Dispose();
		AssetDatabase.ClearInstanceRegistry();
	}

	[Test]
	public void Update_HitboxFollowsAnAnimatedBone()
	{
		using var registry = new PhysicsTestAssetRegistry();
		var (character, hitbox) = CreateAnimatedCharacter(registry, new Vector3(10.0f, 0.0f, 0.0f));
		RunFrame(0.0f);
		_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);

		RunFrame(0.5f);
		var atHalf = FindHitboxAlongX(10.0f, 12.0f);
		RunFrame(0.25f);
		var atThreeQuarters = FindHitboxAlongX(10.0f, 13.0f);
		_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);
		var afterStep = FindHitboxAlongX(10.0f, 13.0f);

		Assert.Multiple(() =>
		{
			Assert.That(atHalf.Hit, Is.True);
			Assert.That(atHalf.Entity, Is.EqualTo(hitbox));
			Assert.That(atHalf.X, Is.EqualTo(12.0f).Within(0.05f), "Half way through the clip the hand is 2 meters along X.");
			Assert.That(atThreeQuarters.X, Is.EqualTo(13.0f).Within(0.05f));
			Assert.That(afterStep.X, Is.EqualTo(13.0f).Within(0.05f), "The physics step keeps the body where animation put it.");
			Assert.That(BoneHitbox.TryGetCharacter(_world, atHalf.Entity, out var owner), Is.True);
			Assert.That(owner, Is.EqualTo(character));
		});
	}

	[Test]
	public void Update_GivesAHitboxWithoutARigidbodyAKinematicSensorBody()
	{
		var hitbox = _world.CreateEntity("Hitbox", Matrix4x4.Identity);
		_world.AddComponent(hitbox, SphereCollider.CreateDefault());
		_world.AddComponent(hitbox, new BoneHitbox());

		_hitboxes.Update(0.0f, _world);
		_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);

		var rigidbody = _world.GetComponent<Rigidbody>(hitbox);
		Assert.Multiple(() =>
		{
			Assert.That(rigidbody.BodyType, Is.EqualTo(RigidbodyBodyType.Kinematic));
			Assert.That(rigidbody.IsSensor, Is.True);
			Assert.That(_rigidbodies.TryGetBodyMotionType(_world, hitbox, out var motionType), Is.True);
			Assert.That(motionType, Is.EqualTo(MotionType.Kinematic));
			Assert.That(BoneHitbox.TryGetCharacter(_world, hitbox, out _), Is.False, "It names no character.");
		});
	}

	[Test]
	public void CharacterController_WalksThroughHitboxes()
	{
		using var characters = new CharacterControllerSystem();
		CreateFloor(_world);
		var hitbox = _world.CreateEntity("Hitbox", new Vector3(2.0f, 1.0f, 0.0f), Quaternion.Identity, Vector3.One);
		_world.AddComponent(hitbox, SphereCollider.CreateDefault());
		_world.AddComponent(hitbox, new BoneHitbox());
		var character = CreateCharacter(_world, Vector3.Zero);
		_hitboxes.Update(0.0f, _world);
		_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);

		for (var step = 0; step < 120; step++)
		{
			characters.Move(_world, character, new Vector3(2.0f, 0.0f, 0.0f) * FixedDeltaTime, FixedDeltaTime);
			_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);
			characters.PhysicsUpdate(FixedDeltaTime, _world);
		}

		Assert.That(GetWorldPosition(_world, character).X, Is.EqualTo(4.0f).Within(0.05f));
	}

	private (Entity Character, Entity Hitbox) CreateAnimatedCharacter(PhysicsTestAssetRegistry registry, Vector3 position)
	{
		var clipId = Guid.NewGuid();
		var setId = Guid.NewGuid();
		var duration = 1.0f;
		registry.Register(clipId, new AnimationClip(
			"swing",
			duration,
			30,
			false,
			[
				new TransformTrack(
					AnimationBinding.ForBone("hand"),
					new Vector3Curve([0.0f, duration], [Vector3.UnitY, Vector3.UnitY + Vector3.UnitX * 4.0f]),
					QuaternionCurve.Empty,
					Vector3Curve.Empty)
			],
			[],
			"",
			[]));
		var set = new AnimationSet();
		set.Clips["Swing"] = new AnimationSetEntry { Clip = new AssetRef<AnimationClip> { NodeId = clipId } };
		registry.Register(setId, set);

		var clipNode = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Swing", Loop = false };
		var output = new AnimationNode { Kind = AnimationNodeKind.Output, Inputs = [clipNode.Id] };
		var graph = new AnimationGraph { Nodes = [clipNode, output], Output = output.Id };

		var skeletonId = Guid.NewGuid();
		var graphId = Guid.NewGuid();
		registry.Register(skeletonId, _skeleton);
		registry.Register(graphId, graph);

		var character = _world.CreateEntity("Character", position, Quaternion.Identity, Vector3.One);
		_world.AddComponent(character, new Animator
		{
			SkeletonAsset = new AssetRef<Skeleton> { NodeId = skeletonId },
			GraphAsset = new AssetRef<AnimationGraph> { NodeId = graphId },
			ClipSetAsset = new AssetRef<AnimationSet> { NodeId = setId }
		});

		var hitbox = _world.CreateEntity("Hand Hitbox", Matrix4x4.Identity);
		_world.SetParent(hitbox, character);
		_world.AddComponent(hitbox, new ExposedBone(character, "hand"));
		var sphere = SphereCollider.CreateDefault();
		sphere.Radius = 0.25f;
		_world.AddComponent(hitbox, sphere);
		_world.AddComponent(hitbox, new BoneHitbox { Character = character });
		var filter = CollisionFilter.CreateDefault();
		filter.Layer = HitboxLayer;
		_world.AddComponent(hitbox, filter);

		return (character, hitbox);
	}

	private void RunFrame(float deltaTime)
	{
		_animation.Update(deltaTime, _world);
		_hitboxes.Update(deltaTime, _world);
	}

	/// <summary>Casts a ray down at each X from <paramref name="fromX"/> to <paramref name="toX"/> and returns where it first hits a hitbox.</summary>
	private (bool Hit, Entity Entity, float X) FindHitboxAlongX(float fromX, float toX)
	{
		var hits = new List<PhysicsRaycastHit>();
		var bestX = 0.0f;
		var bestHeight = float.MinValue;
		var found = default(Entity);
		for (var x = fromX; x <= toX + 0.001f; x += 0.05f)
		{
			if (_rigidbodies.RaycastAll(_world, new Vector3(x, 5.0f, 0.0f), -Vector3.UnitY, 10.0f, hits, 1u << (int)HitboxLayer) == 0)
			{
				continue;
			}

			if (hits[0].Point.Y > bestHeight)
			{
				bestHeight = hits[0].Point.Y;
				bestX = x;
				found = hits[0].Entity;
			}
		}

		return (found.IsValid, found, bestX);
	}
}
