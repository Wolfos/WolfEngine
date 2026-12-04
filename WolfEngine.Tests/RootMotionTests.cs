using System.Numerics;
using WolfEngine.Animation;

namespace WolfEngine.Tests;

/// <summary>Root motion integrated by <see cref="AnimationGraphInstance"/> from clips' <see cref="RootMotionCurves"/>.</summary>
[TestFixture]
public sealed class RootMotionTests
{
	private const float Tolerance = 1e-4f;

	private readonly Skeleton _skeleton = new(
		"rig",
		["root", "hand"],
		[-1, 0],
		[BoneTransform.Identity, new BoneTransform(Vector3.UnitY, Quaternion.Identity, Vector3.One)],
		[Matrix4x4.Identity, Matrix4x4.CreateTranslation(0, -1, 0)]);

	[Test]
	public void RootMotion_SummedOverAClip_EqualsItsTravel_AtAnyFrameRate()
	{
		var clip = CreateBakedAttackClip(out var travel);

		foreach (var steps in new[] { Steps(1.0f / 60.0f, 60), Steps(1.0f / 30.0f, 30), [0.013f, 0.2f, 0.021f, 0.05f, 0.3f, 0.016f, 0.4f] })
		{
			var instance = Compile(Graph(ClipNode("Attack", loop: false)), ("Attack", clip)).CreateInstance();
			var total = Vector3.Zero;
			foreach (var step in steps)
			{
				instance.Evaluate(step);
				total += instance.RootMotion.Translation;
			}

			Assert.That(Vector3.Distance(total, travel), Is.LessThan(Tolerance), $"{steps.Length} steps");

			instance.Evaluate(0.5f);
			Assert.That(instance.RootMotion.IsZero, Is.True, "a clip that does not loop holds still after its end");
		}
	}

	[Test]
	public void RootMotion_OfALoopingClip_WrapsAcrossCycles()
	{
		var walk = CreateClip("Walk", 1.0f, true, Velocity(new Vector3(0, 0, 2)));
		var instance = Compile(Graph(ClipNode("Walk", loop: true)), ("Walk", walk)).CreateInstance();

		var total = Vector3.Zero;
		for (var i = 0; i < 7; i++)
		{
			instance.Evaluate(0.375f);
			total += instance.RootMotion.Translation;
		}

		Assert.That(total.Z, Is.EqualTo(2 * 0.375f * 7).Within(Tolerance));
	}

	[Test]
	public void RootMotion_TurnsTheTranslationAsTheClipTurns()
	{
		var turn = CreateClip(
			"Turn",
			1.0f,
			false,
			Velocity(new Vector3(0, 0, 1)),
			[new AnimationCurve { Name = RootMotionCurves.YawRate, Interpolation = CurveInterpolation.Constant, Times = [0], Values = [90] }]);
		var instance = Compile(Graph(ClipNode("Turn", loop: false)), ("Turn", turn)).CreateInstance();

		// Walk the character the way the root-motion system does: each delta in the heading the frame started with.
		var position = Vector3.Zero;
		var heading = 0.0f;
		for (var i = 0; i < 60; i++)
		{
			instance.Evaluate(1.0f / 60.0f);
			position += Vector3.Transform(instance.RootMotion.Translation, Quaternion.CreateFromAxisAngle(Vector3.UnitY, heading));
			heading += instance.RootMotion.Yaw;
		}

		// A quarter circle at 1 m/s: its radius is 1 / (pi / 2).
		var radius = 2.0f / MathF.PI;
		Assert.That(heading, Is.EqualTo(MathF.PI / 2).Within(Tolerance));
		Assert.That(position.X, Is.EqualTo(radius).Within(0.01f));
		Assert.That(position.Z, Is.EqualTo(radius).Within(0.01f));
	}

	[Test]
	public void RootMotion_OfABlend_IsWeightedByTheBlend()
	{
		var slow = ClipNode("Slow", loop: true);
		var fast = ClipNode("Fast", loop: true);
		var blend = new AnimationNode { Kind = AnimationNodeKind.Blend, Inputs = [slow.Id, fast.Id], Value = 0.25f };
		var instance = Compile(
			Graph(blend, slow, fast),
			("Slow", CreateClip("Slow", 1.0f, true, Velocity(new Vector3(0, 0, 1)))),
			("Fast", CreateClip("Fast", 1.0f, true, Velocity(new Vector3(0, 0, 3))))).CreateInstance();

		instance.Evaluate(0.1f);

		Assert.That(instance.RootMotion.Translation.Z, Is.EqualTo((0.75f * 1 + 0.25f * 3) * 0.1f).Within(Tolerance));
	}

	[Test]
	public void RootMotion_OfSynchronizedLocomotion_FollowsEachClipsPlaybackRate()
	{
		var walk = ClipNode("Walk", loop: true);
		var run = ClipNode("Run", loop: true);
		var locomotion = new AnimationNode
		{
			Kind = AnimationNodeKind.Locomotion1D,
			Inputs = [walk.Id, run.Id],
			Thresholds = [1, 3],
			Value = 2
		};
		var instance = Compile(
			Graph(locomotion, walk, run),
			("Walk", CreateClip("Walk", 1.0f, true, Velocity(new Vector3(0, 0, 1)))),
			("Run", CreateClip("Run", 1.0f, true, Velocity(new Vector3(0, 0, 3))))).CreateInstance();

		// Halfway between the thresholds, the shared phase runs at the mean of 2 / 1 and 2 / 3 cycles a second.
		var cyclesPerSecond = (2.0f + 2.0f / 3.0f) / 2;
		var total = 0.0f;
		for (var i = 0; i < 10; i++)
		{
			instance.Evaluate(0.1f);
			total += instance.RootMotion.Translation.Z;
		}

		Assert.That(total, Is.EqualTo((0.5f * 1 + 0.5f * 3) * cyclesPerSecond).Within(1e-3f));
	}

	[Test]
	public void RootMotion_FadesInWithAStateMachineTransition()
	{
		var rest = new AnimationNode { Kind = AnimationNodeKind.BindPose };
		var lunge = ClipNode("Lunge", loop: true);
		var machine = new AnimationNode
		{
			Kind = AnimationNodeKind.StateMachine,
			Inputs = [rest.Id, lunge.Id],
			Transitions =
			[
				new AnimationTransition
				{
					From = 0,
					To = 1,
					Duration = 0.5f,
					Conditions = [new AnimationCondition { Parameter = "Attack", Comparison = AnimationComparison.Equal, Value = 1 }]
				}
			]
		};
		var graph = Graph(machine, rest, lunge);
		graph.Parameters.Add(new AnimationParameter { Name = "Attack", Type = AnimationParameterType.Bool });
		var program = Compile(graph, ("Lunge", CreateClip("Lunge", 1.0f, true, Velocity(new Vector3(0, 0, 2)))));
		var instance = program.CreateInstance();
		instance.Evaluate(0.1f);
		Assert.That(instance.RootMotion.IsZero, Is.True);

		instance.SetBool(program.GetParameter("Attack", AnimationParameterType.Bool), true);
		instance.Evaluate(0.1f);
		Assert.That(instance.RootMotion.Translation.Z, Is.EqualTo(2 * 0.1f * 0.2f).Within(Tolerance), "a fifth of the transition has passed");

		for (var i = 0; i < 5; i++)
		{
			instance.Evaluate(0.1f);
		}

		Assert.That(instance.RootMotion.Translation.Z, Is.EqualTo(2 * 0.1f).Within(Tolerance), "after the transition");
	}

	[Test]
	public void RootMotion_OfAMaskedOverlay_FollowsTheMasksWeightOnTheRootBone()
	{
		foreach (var (maskedBones, expectedSpeed) in new[] { (new[] { "hand" }, 1.0f), (new[] { "root" }, 3.0f) })
		{
			var walk = ClipNode("Walk", loop: true);
			var attack = ClipNode("Attack", loop: true);
			var masked = new AnimationNode { Kind = AnimationNodeKind.MaskedBlend, Inputs = [walk.Id, attack.Id], Value = 1 };
			var mask = new BoneMask
			{
				Bones = maskedBones.Select(bone => new BoneMaskEntry { Bone = bone, IncludeChildren = false }).ToList()
			};
			var instance = Compile(
				Graph(masked, walk, attack),
				[("Walk", CreateClip("Walk", 1.0f, true, Velocity(new Vector3(0, 0, 1)))), ("Attack", CreateClip("Attack", 1.0f, true, Velocity(new Vector3(0, 0, 3))))],
				mask).CreateInstance();

			instance.Evaluate(0.1f);

			Assert.That(instance.RootMotion.Translation.Z, Is.EqualTo(expectedSpeed * 0.1f).Within(Tolerance), string.Join(", ", maskedBones));
		}
	}

	[Test]
	public void RootMotion_IsClearedByAdvanceClock_AndASeekMovesNothing()
	{
		var walk = CreateClip("Walk", 1.0f, true, Velocity(new Vector3(0, 0, 2)));
		var instance = Compile(Graph(ClipNode("Walk", loop: true)), ("Walk", walk)).CreateInstance();
		instance.Evaluate(0.1f);
		Assert.That(instance.RootMotion.IsZero, Is.False);

		instance.AdvanceClock(0.1f);
		Assert.That(instance.RootMotion.IsZero, Is.True);

		instance.Seek(0.7f);
		Assert.That(instance.RootMotion.IsZero, Is.True);
	}

	[Test]
	public void TryGetCurve_FindsOnlyCurvesTheProgramsClipsHave()
	{
		var clip = CreateBakedAttackClip(out _);
		var program = Compile(Graph(ClipNode("Attack", loop: false)), ("Attack", clip));

		Assert.That(program.HasRootMotion, Is.True);
		Assert.That(program.TryGetCurve(RootMotionCurves.Enabled, out var enabled), Is.True);
		Assert.That(program.TryGetCurve("Missing", out _), Is.False);

		var instance = program.CreateInstance();
		instance.Evaluate(0.1f);
		Assert.That(instance.GetCurve(enabled), Is.EqualTo(1));
	}

	/// <summary>
	/// An attack baked like the Unity import's: 18 frames at 30 fps, a step key per frame of changing velocity, and the
	/// <see cref="RootMotionCurves.Enabled"/> flag. <paramref name="travel"/> is the exact integral of its velocity.
	/// </summary>
	private static AnimationClip CreateBakedAttackClip(out Vector3 travel)
	{
		const int frames = 18;
		const float frameTime = 1.0f / 30.0f;
		var times = new float[frames + 1];
		var x = new float[frames + 1];
		var z = new float[frames + 1];
		travel = Vector3.Zero;
		for (var frame = 0; frame <= frames; frame++)
		{
			times[frame] = frame * frameTime;
			x[frame] = frame < frames ? -0.5f + 0.01f * frame : 0;
			z[frame] = frame < frames ? 0.85f - 0.02f * frame : 0;
			if (frame < frames)
			{
				travel += new Vector3(x[frame], 0, z[frame]) * frameTime;
			}
		}

		return CreateClip(
			"Attack",
			frames * frameTime,
			false,
			[
				new AnimationCurve { Name = RootMotionCurves.VelocityX, Interpolation = CurveInterpolation.Constant, Times = times, Values = x },
				new AnimationCurve { Name = RootMotionCurves.VelocityZ, Interpolation = CurveInterpolation.Constant, Times = times, Values = z },
				new AnimationCurve { Name = RootMotionCurves.Enabled, Interpolation = CurveInterpolation.Constant, Times = [0], Values = [1] }
			]);
	}

	private static float[] Steps(float step, int count)
	{
		return Enumerable.Repeat(step, count).ToArray();
	}

	private static AnimationCurve[] Velocity(Vector3 velocity)
	{
		return
		[
			new AnimationCurve { Name = RootMotionCurves.VelocityX, Interpolation = CurveInterpolation.Constant, Times = [0], Values = [velocity.X] },
			new AnimationCurve { Name = RootMotionCurves.VelocityY, Interpolation = CurveInterpolation.Constant, Times = [0], Values = [velocity.Y] },
			new AnimationCurve { Name = RootMotionCurves.VelocityZ, Interpolation = CurveInterpolation.Constant, Times = [0], Values = [velocity.Z] }
		];
	}

	private static AnimationClip CreateClip(string name, float duration, bool loop, AnimationCurve[] curves, AnimationCurve[]? more = null)
	{
		return new AnimationClip(name, duration, 30, loop, [], [], "", [], [.. curves, .. more ?? []], []);
	}

	private static AnimationNode ClipNode(string slot, bool loop)
	{
		return new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = slot, Loop = loop };
	}

	private static AnimationGraph Graph(AnimationNode result, params AnimationNode[] nodes)
	{
		var output = new AnimationNode { Kind = AnimationNodeKind.Output, Inputs = [result.Id] };

		return new AnimationGraph { Nodes = [.. nodes, result, output], Output = output.Id };
	}

	private CompiledAnimationGraph Compile(AnimationGraph graph, params (string Slot, AnimationClip Clip)[] clips)
	{
		return Compile(graph, clips, null);
	}

	private CompiledAnimationGraph Compile(AnimationGraph graph, (string Slot, AnimationClip Clip)[] clips, BoneMask? mask)
	{
		var assets = new Dictionary<Guid, object>();
		var set = new AnimationSet();
		foreach (var (slot, clip) in clips)
		{
			var clipId = Guid.NewGuid();
			assets[clipId] = clip;
			set.Clips[slot] = new AnimationSetEntry { Clip = new() { NodeId = clipId } };
		}

		if (mask is not null)
		{
			foreach (var node in graph.Nodes.Where(node => node.Kind == AnimationNodeKind.MaskedBlend))
			{
				node.Mask = new() { NodeId = Guid.NewGuid() };
				assets[node.Mask.NodeId] = mask;
			}
		}

		return AnimationGraphCompiler.Compile(graph, _skeleton, set, (id, _) => assets.GetValueOrDefault(id));
	}
}
