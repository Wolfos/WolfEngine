using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.ECS;

namespace WolfEngine.Tests;

/// <summary>
/// An animator that gets another clip set for the same graph, such as when a character draws a weapon, plays on from
/// where it was: <see cref="AnimationGraphInstance.ContinueFrom"/>.
/// </summary>
[TestFixture]
public sealed class AnimationClipSetSwapTests
{
	private const float Tolerance = 1e-4f;

	private readonly Skeleton _skeleton = new(
		"rig",
		["root"],
		[-1],
		[BoneTransform.Identity],
		[Matrix4x4.Identity]);

	private readonly AnimationNode _idle = new() { Kind = AnimationNodeKind.Clip, ClipSlot = "Idle" };
	private readonly AnimationNode _attack = new() { Kind = AnimationNodeKind.Clip, ClipSlot = "Attack", Loop = false };
	private AnimationGraph _graph = null!;

	[SetUp]
	public void CreateGraph()
	{
		var machine = new AnimationNode
		{
			Kind = AnimationNodeKind.StateMachine,
			Inputs = [_idle.Id, _attack.Id],
			Transitions =
			[
				new AnimationTransition
				{
					From = 0,
					To = 1,
					Duration = 0.2f,
					Conditions = [new AnimationCondition { Parameter = "Attack", Comparison = AnimationComparison.Equal, Value = 1 }]
				},
				new AnimationTransition { From = 1, To = 0, Duration = 0.0f, ExitTime = 1.0f }
			]
		};
		var output = new AnimationNode { Kind = AnimationNodeKind.Output, Inputs = [machine.Id] };
		_graph = new AnimationGraph
		{
			Nodes = [_idle, _attack, machine, output],
			Output = output.Id,
			Parameters =
			[
				new AnimationParameter { Name = "Attack", Type = AnimationParameterType.Trigger },
				new AnimationParameter { Name = "Speed", Type = AnimationParameterType.Float }
			]
		};
	}

	[Test]
	public void KeepsParametersAndState()
	{
		var unarmed = Compile(idle: CreateClip(1.0f), attack: CreateClip(1.0f)).CreateInstance();
		unarmed.SetFloat(unarmed.Program.GetParameter("Speed", AnimationParameterType.Float), 3.0f);
		StartAttack(unarmed);
		unarmed.Evaluate(0.5f);

		var armed = Compile(idle: CreateClip(1.0f), attack: CreateClip(1.0f)).CreateInstance();
		var continued = armed.ContinueFrom(unarmed);
		armed.Evaluate(0.1f);

		Assert.That(continued, Is.True);
		Assert.That(armed.GetParameter(armed.Program.GetParameter("Speed", AnimationParameterType.Float)), Is.EqualTo(3.0f));
		Assert.That(armed.States.Single().State, Is.EqualTo(1));
	}

	[Test]
	public void ClipKeepsHowFarAlongItWas()
	{
		var unarmed = Compile(idle: CreateClip(1.0f), attack: CreateClip(1.0f)).CreateInstance();
		StartAttack(unarmed);
		unarmed.Evaluate(0.5f);

		var armed = Compile(idle: CreateClip(1.0f), attack: CreateClip(4.0f)).CreateInstance();
		armed.ContinueFrom(unarmed);
		armed.Evaluate(0.0f);

		Assert.That(armed.Contributions.Single().NormalizedTime, Is.EqualTo(unarmed.Contributions.Single().NormalizedTime).Within(Tolerance));
	}

	[Test]
	public void TransitionUnderWayFadesOnFromTheSamePose()
	{
		// The other set's clips have another curve, so the poses' values are laid out differently.
		var unarmed = Compile(idle: CreateClip(1.0f, 0.0f, "Grip", "Weight"), attack: CreateClip(1.0f, 1.0f, "Weight")).CreateInstance();
		StartAttack(unarmed);
		unarmed.Evaluate(0.05f);

		var armed = Compile(idle: CreateClip(1.0f, 0.0f, "Weight"), attack: CreateClip(1.0f, 1.0f, "Weight")).CreateInstance();
		armed.ContinueFrom(unarmed);
		armed.Evaluate(0.05f);
		unarmed.Evaluate(0.05f);

		Assert.That(unarmed.Output.Bones[0].Position.X, Is.GreaterThan(0.0f).And.LessThan(1.0f));
		Assert.That(armed.Output.Bones[0].Position.X, Is.EqualTo(unarmed.Output.Bones[0].Position.X).Within(Tolerance));
		Assert.That(GetCurve(armed, "Weight"), Is.EqualTo(GetCurve(unarmed, "Weight")).Within(Tolerance));
	}

	[Test]
	public void AnotherGraphStartsOver()
	{
		var first = Compile(idle: CreateClip(1.0f), attack: CreateClip(1.0f)).CreateInstance();
		StartAttack(first);
		var clip = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Idle" };
		var output = new AnimationNode { Kind = AnimationNodeKind.Output, Inputs = [clip.Id] };
		_graph = new AnimationGraph { Nodes = [clip, output], Output = output.Id };
		var second = Compile(idle: CreateClip(1.0f), attack: CreateClip(1.0f)).CreateInstance();

		Assert.That(second.ContinueFrom(first), Is.False);
		Assert.That(second.Time, Is.Zero);
	}

	[Test]
	public void SocketCanBePlacedBeforeTheAnimatorIsEvaluated()
	{
		var skeleton = new Skeleton(
			"rig",
			["root", "hand"],
			[-1, 0],
			[
				new BoneTransform(Vector3.UnitY, Quaternion.Identity, Vector3.One),
				new BoneTransform(Vector3.UnitX, Quaternion.Identity, Vector3.One)
			],
			[Matrix4x4.Identity, Matrix4x4.Identity]);
		var world = new World(WorldTag.Game);
		var character = world.CreateEntity("character", Matrix4x4.Identity);
		world.AddComponent(character, new Animator { Skeleton = skeleton });
		var socket = world.CreateEntity("socket", Matrix4x4.Identity);
		world.SetParent(socket, character);
		world.AddComponent(socket, new ExposedBone(character, "hand"));
		IAnimationService animation = new AnimationService();

		Assert.That(animation.PlaceSocket(world, socket), Is.True);
		Assert.That(world.GetComponent<LocalTransform>(socket).LocalPosition, Is.EqualTo(new Vector3(1.0f, 1.0f, 0.0f)));
	}

	private static void StartAttack(AnimationGraphInstance instance)
	{
		instance.Evaluate(0.1f);
		instance.SetTrigger(instance.Program.GetParameter("Attack", AnimationParameterType.Trigger));
		instance.Evaluate(0.05f);
	}

	private static float GetCurve(AnimationGraphInstance instance, string name)
	{
		return instance.GetCurve(instance.Program.GetCurve(name));
	}

	/// <summary>A clip holding the root at <paramref name="x"/>, with curves that are all 1.</summary>
	private static AnimationClip CreateClip(float duration, float x = 0.0f, params string[] curves)
	{
		var track = new TransformTrack(
			AnimationBinding.ForBone("root"),
			new Vector3Curve([0.0f], [new Vector3(x, 0.0f, 0.0f)]),
			QuaternionCurve.Empty,
			Vector3Curve.Empty);
		var named = curves.Select(name => new AnimationCurve
		{
			Name = name,
			Interpolation = CurveInterpolation.Constant,
			Times = [0.0f],
			Values = [1.0f]
		});

		return new AnimationClip("clip", duration, 30, true, [track], [], "", [], [.. named], []);
	}

	private CompiledAnimationGraph Compile(AnimationClip idle, AnimationClip attack)
	{
		var idleId = Guid.NewGuid();
		var attackId = Guid.NewGuid();
		var set = new AnimationSet();
		set.Clips["Idle"] = new AnimationSetEntry { Clip = new() { NodeId = idleId } };
		set.Clips["Attack"] = new AnimationSetEntry { Clip = new() { NodeId = attackId } };

		return AnimationGraphCompiler.Compile(_graph, _skeleton, set, (id, _) => id == idleId ? idle : attack);
	}
}
