using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using static WolfEngine.Physics.Tests.PhysicsTestScene;

namespace WolfEngine.Physics.Tests;

[TestFixture]
public sealed class RootMotionSystemTests
{
	private const float Tolerance = 1e-3f;

	private readonly Skeleton _skeleton = new(
		"rig",
		["root", "hand"],
		[-1, 0],
		[BoneTransform.Identity, new BoneTransform(Vector3.UnitY, Quaternion.Identity, Vector3.One)],
		[Matrix4x4.Identity, Matrix4x4.CreateTranslation(0.0f, -1.0f, 0.0f)]);

	private World _world = null!;
	private AnimationSystem _animation = null!;
	private RigidbodySystem _rigidbodies = null!;
	private CharacterControllerSystem _characters = null!;
	private RootMotionSystem _rootMotion = null!;
	private PhysicsTestAssetRegistry _registry = null!;

	[SetUp]
	public void SetUp()
	{
		_world = new World(WorldTag.Game);
		_animation = new AnimationSystem();
		_rigidbodies = new RigidbodySystem();
		_characters = new CharacterControllerSystem();
		_rootMotion = new RootMotionSystem(_characters);
		_registry = new PhysicsTestAssetRegistry();
	}

	[TearDown]
	public void TearDown()
	{
		_rigidbodies.OnWorldRemoved(_world);
		_characters.Dispose();
		_rigidbodies.Dispose();
		_registry.Dispose();
		AssetDatabase.ClearInstanceRegistry();
	}

	[Test]
	public void Update_MovesTheEntityByTheClipsTravel_TheWayItFaces()
	{
		var facingX = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
		var character = _world.CreateEntity("Character", new Vector3(10.0f, 0.0f, 0.0f), facingX, Vector3.One);
		AddAnimator(character, velocityZ: 2.0f, yawDegreesPerSecond: 0.0f, duration: 1.0f);
		_world.AddComponent(character, new RootMotion());

		RunFrames(90);

		Assert.That(Vector3.Distance(GetWorldPosition(_world, character), new Vector3(12.0f, 0.0f, 0.0f)), Is.LessThan(Tolerance));
	}

	[Test]
	public void Update_TurnsTheEntityByTheClipsYaw()
	{
		var character = _world.CreateEntity("Character", Vector3.Zero, Quaternion.Identity, Vector3.One);
		AddAnimator(character, velocityZ: 0.0f, yawDegreesPerSecond: 90.0f, duration: 1.0f);
		_world.AddComponent(character, new RootMotion());

		RunFrames(90);

		_world.TryGetCurrentWorldMatrix(character, out var matrix);
		var forward = Vector3.TransformNormal(Vector3.UnitZ, matrix);
		Assert.That(Vector3.Distance(forward, Vector3.UnitX), Is.LessThan(Tolerance), "a quarter turn from +Z to +X");
	}

	[Test]
	public void Update_InManualMode_OnlyReportsTheDelta()
	{
		var character = _world.CreateEntity("Character", Vector3.Zero, Quaternion.Identity, Vector3.One);
		AddAnimator(character, velocityZ: 2.0f, yawDegreesPerSecond: 0.0f, duration: 1.0f);
		_world.AddComponent(character, new RootMotion { Mode = RootMotionMode.Manual });

		RunFrames(1);

		var delta = _world.GetComponent<RootMotion>(character).Delta;
		Assert.That(delta.Translation.Z, Is.EqualTo(2.0f * FixedDeltaTime).Within(1e-5f));
		Assert.That(GetWorldPosition(_world, character), Is.EqualTo(Vector3.Zero));
	}

	[Test]
	public void Update_TakesEachEvaluationOnce()
	{
		var character = _world.CreateEntity("Character", Vector3.Zero, Quaternion.Identity, Vector3.One);
		AddAnimator(character, velocityZ: 2.0f, yawDegreesPerSecond: 0.0f, duration: 1.0f);
		_world.AddComponent(character, new RootMotion());

		RunFrames(1);
		_rootMotion.Update(FixedDeltaTime, _world);

		Assert.That(_world.GetComponent<RootMotion>(character).Delta.IsZero, Is.True);
		Assert.That(GetWorldPosition(_world, character).Z, Is.EqualTo(2.0f * FixedDeltaTime).Within(1e-5f));
	}

	[Test]
	public void Update_MovesTheCharacterControllerOfARootWhoseAnimatorIsBelowIt()
	{
		CreateFloor(_world);
		var character = CreateCharacter(_world, Vector3.Zero);
		var model = _world.CreateEntity("Model", Vector3.Zero, Quaternion.Identity, Vector3.One);
		_world.SetParent(model, character);
		AddAnimator(model, velocityZ: 1.5f, yawDegreesPerSecond: 0.0f, duration: 1.0f);
		_world.AddComponent(character, new RootMotion());

		RunFrames(90, stepPhysics: true);

		var position = GetWorldPosition(_world, character);
		var controller = _world.GetComponent<CharacterController>(character);
		Assert.Multiple(() =>
		{
			Assert.That(position.Z, Is.EqualTo(1.5f).Within(0.01f));
			Assert.That(position.Y, Is.EqualTo(0.0f).Within(0.05f));
			Assert.That(controller.IsGrounded, Is.True);
			Assert.That(GetWorldPosition(_world, model).Z, Is.EqualTo(position.Z).Within(1e-4f), "the model rides along");
		});
	}

	[Test]
	public void Update_ACharacterControllerStopsAtAWall()
	{
		CreateFloor(_world);
		CreateStaticBox(_world, "Wall", new Vector3(0.0f, 1.0f, 1.5f), new Vector3(2.0f, 1.0f, 0.1f));
		var character = CreateCharacter(_world, Vector3.Zero);
		AddAnimator(character, velocityZ: 3.0f, yawDegreesPerSecond: 0.0f, duration: 1.0f);
		_world.AddComponent(character, new RootMotion());

		RunFrames(90, stepPhysics: true);

		var radius = _world.GetComponent<CharacterController>(character).Radius;
		Assert.That(GetWorldPosition(_world, character).Z, Is.LessThan(1.4f - radius + 0.05f));
	}

	private void RunFrames(int frames, bool stepPhysics = false)
	{
		for (var frame = 0; frame < frames; frame++)
		{
			_animation.Update(FixedDeltaTime, _world);
			_rootMotion.Update(FixedDeltaTime, _world);
			if (stepPhysics)
			{
				_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);
				_characters.PhysicsUpdate(FixedDeltaTime, _world);
			}
		}
	}

	/// <summary>An animator playing a clip, once, that moves along +Z and turns at constant rates.</summary>
	private void AddAnimator(Entity entity, float velocityZ, float yawDegreesPerSecond, float duration)
	{
		var clipId = Guid.NewGuid();
		var setId = Guid.NewGuid();
		var skeletonId = Guid.NewGuid();
		var graphId = Guid.NewGuid();
		_registry.Register(clipId, new AnimationClip(
			"Lunge",
			duration,
			30,
			false,
			[],
			[],
			"",
			[],
			[
				new AnimationCurve { Name = RootMotionCurves.VelocityZ, Interpolation = CurveInterpolation.Constant, Times = [0.0f], Values = [velocityZ] },
				new AnimationCurve { Name = RootMotionCurves.YawRate, Interpolation = CurveInterpolation.Constant, Times = [0.0f], Values = [yawDegreesPerSecond] }
			],
			[]));
		var set = new AnimationSet();
		set.Clips["Lunge"] = new AnimationSetEntry { Clip = new AssetRef<AnimationClip> { NodeId = clipId } };
		_registry.Register(setId, set);

		var clipNode = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Lunge", Loop = false };
		var output = new AnimationNode { Kind = AnimationNodeKind.Output, Inputs = [clipNode.Id] };
		_registry.Register(graphId, new AnimationGraph { Nodes = [clipNode, output], Output = output.Id });
		_registry.Register(skeletonId, _skeleton);

		_world.AddComponent(entity, new Animator
		{
			SkeletonAsset = new AssetRef<Skeleton> { NodeId = skeletonId },
			GraphAsset = new AssetRef<AnimationGraph> { NodeId = graphId },
			ClipSetAsset = new AssetRef<AnimationSet> { NodeId = setId }
		});
	}
}
