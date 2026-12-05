using System.Numerics;
using System.Text.Json;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Tests;

/// <summary>
/// Curves and markers as gameplay reads them: curves that return to neutral, curve blend modes across layers, marker
/// weights, thresholds and payloads, and animators that keep gameplay state while culled.
/// </summary>
[TestFixture]
public sealed class AnimationGameplayCurveTests
{
	private readonly Skeleton _skeleton = new(
		"rig",
		["root", "hand"],
		[-1, 0],
		[BoneTransform.Identity, new(Vector3.UnitY, Quaternion.Identity, Vector3.One)],
		[Matrix4x4.Identity, Matrix4x4.CreateTranslation(0, -1, 0)]);

	[Test]
	public void Curve_ReturnsToNeutral_AfterItsClipBlendsOut()
	{
		var attack = Clip("Attack");
		var idle = Clip("Idle");
		var machine = new AnimationNode
		{
			Kind = AnimationNodeKind.StateMachine,
			Inputs = [attack.Id, idle.Id],
			Transitions =
			[
				new()
				{
					From = 0,
					To = 1,
					Duration = .2f,
					Conditions = [new() { Parameter = "Done", Value = 1 }]
				}
			]
		};
		var graph = Graph(machine, attack, idle);
		graph.Parameters = [new() { Name = "Done", Type = AnimationParameterType.Bool }];
		var instance = Program(
			graph,
			new()
			{
				["Attack"] = Motion("root", 1, curves: [Step("BlockWalk", 1)]),
				["Idle"] = Motion("root", 0)
			}).CreateInstance();
		var blockWalk = instance.Program.GetCurve("BlockWalk");

		instance.Evaluate(.1f);
		Assert.That(instance.GetCurve(blockWalk), Is.EqualTo(1));
		Assert.That(instance.GetCurveWeight(blockWalk), Is.EqualTo(1));

		instance.SetBool(instance.Program.GetParameter("Done", AnimationParameterType.Bool), true);
		instance.Evaluate(.1f);
		Assert.That(instance.GetCurve(blockWalk), Is.EqualTo(.5f).Within(1e-5f), "A crossfade reads a fraction.");

		instance.Evaluate(.15f);
		Assert.Multiple(() =>
		{
			Assert.That(instance.GetCurve(blockWalk), Is.Zero);
			Assert.That(instance.GetCurveWeight(blockWalk), Is.Zero, "No playing clip has the curve.");
		});
	}

	[TestCase(AnimationCurveBlendMode.UseBaseWhenMissing, 1f)]
	[TestCase(AnimationCurveBlendMode.Override, 1f)]
	[TestCase(AnimationCurveBlendMode.Max, 1f)]
	[TestCase(AnimationCurveBlendMode.BlendByWeight, 0f)]
	public void FullWeightLayerWithoutTheCurve_KeepsTheBaseValueUnlessBlendingByWeight(AnimationCurveBlendMode mode, float expected)
	{
		var instance = Layered(mode, baseCurve: 1, overlayCurve: null, weight: 1);

		instance.Evaluate(.1f);

		Assert.That(instance.GetCurve(instance.Program.GetCurve("BlockWalk")), Is.EqualTo(expected));
	}

	[TestCase(AnimationCurveBlendMode.UseBaseWhenMissing, .5f, 1, 0, .5f)]
	[TestCase(AnimationCurveBlendMode.Override, .5f, 1, 0, 0f)]
	[TestCase(AnimationCurveBlendMode.Max, .5f, 1, 0, 1f)]
	[TestCase(AnimationCurveBlendMode.BlendByWeight, .5f, 1, 0, .5f)]
	[TestCase(AnimationCurveBlendMode.Max, .5f, .25f, .75f, .75f)]
	public void LayerWithTheCurve_CombinesByMode(AnimationCurveBlendMode mode, float weight, float baseCurve, float overlayCurve, float expected)
	{
		var instance = Layered(mode, baseCurve, overlayCurve, weight);

		instance.Evaluate(.1f);

		Assert.That(instance.GetCurve(instance.Program.GetCurve("BlockWalk")), Is.EqualTo(expected).Within(1e-5f));
	}

	[Test]
	public void CurveBlendOverride_AppliesToItsCurveOnly()
	{
		var baseClip = Clip("Base");
		var overlayClip = Clip("Overlay");
		var blend = new AnimationNode
		{
			Kind = AnimationNodeKind.MaskedBlend,
			Inputs = [baseClip.Id, overlayClip.Id],
			Value = 1,
			CurveBlend = AnimationCurveBlendMode.BlendByWeight,
			CurveBlendOverrides = [new() { Curve = "BlockWalk", Mode = AnimationCurveBlendMode.Max }]
		};
		var instance = Program(
			Graph(blend, baseClip, overlayClip),
			new()
			{
				["Base"] = Motion("root", 1, curves: [Step("BlockWalk", 1), Step("Glow", 1)]),
				["Overlay"] = Motion("hand", 1)
			},
			new BoneMask { Bones = [new() { Bone = "hand" }] }).CreateInstance();

		instance.Evaluate(.1f);

		Assert.Multiple(() =>
		{
			Assert.That(instance.GetCurve(instance.Program.GetCurve("BlockWalk")), Is.EqualTo(1));
			Assert.That(instance.GetCurve(instance.Program.GetCurve("Glow")), Is.Zero);
		});
	}

	[Test]
	public void Markers_CarryTheirWeightAndPayload_AndStaySilentBelowTheirThreshold()
	{
		var a = Clip("A");
		var b = Clip("B");
		var blend = new AnimationNode
		{
			Kind = AnimationNodeKind.Blend,
			Inputs = [a.Id, b.Id],
			Parameter = "Weight"
		};
		var graph = Graph(blend, a, b);
		graph.Parameters = [new() { Name = "Weight", Default = .3f }];
		var hit = new AnimationMarker
		{
			Name = "Hit",
			Time = .5f,
			IntValue = 2,
			FloatValue = .75f,
			StringValue = "Heavy",
			MinimumWeight = .5f
		};
		var step = new AnimationMarker
		{
			Name = "Step",
			Time = .5f
		};
		var instance = Program(
			graph,
			new()
			{
				["A"] = Motion("root", 1),
				["B"] = Motion("root", 1, markers: [hit, step])
			}).CreateInstance();

		instance.Evaluate(.6f);

		var fired = instance.Markers.Single();
		Assert.Multiple(() =>
		{
			Assert.That(fired.Name, Is.EqualTo("Step"), "Hit needs half the output; the clip has 0.3.");
			Assert.That(fired.Weight, Is.EqualTo(.3f).Within(1e-5f));
		});

		instance.SetFloat(instance.Program.GetParameter("Weight", AnimationParameterType.Float), .8f);
		instance.Evaluate(1);

		var landed = instance.Markers.Single(marker => marker.Name == "Hit");
		Assert.Multiple(() =>
		{
			Assert.That(landed.Weight, Is.EqualTo(.8f).Within(1e-5f));
			Assert.That(landed.IntValue, Is.EqualTo(2));
			Assert.That(landed.FloatValue, Is.EqualTo(.75f));
			Assert.That(landed.StringValue, Is.EqualTo("Heavy"));
		});
	}

	[Test]
	public void Markers_OfAStateFadingIn_WeighOnlyTheShareItHasFadedIn()
	{
		var idle = Clip("Idle");
		var attack = Clip("Attack");
		var machine = new AnimationNode
		{
			Kind = AnimationNodeKind.StateMachine,
			Inputs = [idle.Id, attack.Id],
			Transitions =
			[
				new()
				{
					From = 0,
					To = 1,
					Duration = 1,
					Conditions = [new() { Parameter = "Attack", Value = 1 }]
				}
			]
		};
		var graph = Graph(machine, idle, attack);
		graph.Parameters = [new() { Name = "Attack", Type = AnimationParameterType.Trigger }];
		var instance = Program(
			graph,
			new()
			{
				["Idle"] = Motion("root", 0),
				["Attack"] = Motion("root", 1, markers: [new() { Name = "SwingStart", Time = .05f }])
			}).CreateInstance();

		instance.Evaluate(.1f);
		instance.SetTrigger(instance.Program.GetParameter("Attack", AnimationParameterType.Trigger));
		instance.Evaluate(.1f);

		Assert.That(instance.Markers.Single().Weight, Is.EqualTo(.1f).Within(1e-5f));
	}

	[Test]
	public void CulledGameplayAnimator_StillTransitions_FiresMarkers_AndUpdatesCurves_WithoutPosing()
	{
		var idle = Clip("Idle");
		var attack = Clip("Attack");
		attack.Loop = false;
		var machine = new AnimationNode
		{
			Kind = AnimationNodeKind.StateMachine,
			Inputs = [idle.Id, attack.Id],
			Transitions =
			[
				new()
				{
					From = 0,
					To = 1,
					Duration = 0,
					Conditions = [new() { Parameter = "Attack", Value = 1 }]
				},
				new()
				{
					From = 1,
					To = 0,
					Duration = 0,
					ExitTime = 1
				}
			]
		};
		var graph = Graph(machine, idle, attack);
		graph.Parameters = [new() { Name = "Attack", Type = AnimationParameterType.Trigger }];
		var program = Program(
			graph,
			new()
			{
				["Idle"] = Motion("root", 0),
				["Attack"] = Motion(
					"root",
					1,
					curves: [Step("BlockWalk", 1)],
					markers: [new() { Name = "Hit", Time = .25f, IntValue = 1 }])
			});
		var world = CreateWorldWithCamera();
		var unit = AddOffscreenAnimator(world, graph, program.CreateInstance(), AnimatorCullingMode.UpdateGameplay);
		var system = new AnimationSystem();
		system.Update(.1f, world);
		ref var animator = ref world.GetComponent<Animator>(unit);
		var instance = animator.GraphInstance!;
		var blockWalk = instance.Program.GetCurve("BlockWalk");
		var heldPosition = instance.Output.Bones[0].Position;

		instance.SetTrigger(instance.Program.GetParameter("Attack", AnimationParameterType.Trigger));
		system.Update(.1f, world);
		var culled = animator.WasVisibilityCulled;
		Assert.Multiple(() =>
		{
			Assert.That(culled, Is.True);
			Assert.That(instance.States.Single().State, Is.EqualTo(1), "The transition ran offscreen.");
			Assert.That(instance.GetCurve(blockWalk), Is.EqualTo(1));
			Assert.That(instance.Output.Bones[0].Position, Is.EqualTo(heldPosition), "No bone was sampled.");
		});

		system.Update(.2f, world);
		Assert.That(instance.Markers.Select(marker => (marker.Name, marker.IntValue)), Is.EqualTo(new[] { ("Hit", 1) }));

		system.Update(1, world);
		system.Update(.1f, world);
		Assert.Multiple(() =>
		{
			Assert.That(instance.States.Single().State, Is.Zero, "The attack left at its exit time.");
			Assert.That(instance.GetCurve(blockWalk), Is.Zero);
			Assert.That(instance.Output.Bones[0].Position, Is.EqualTo(heldPosition));
		});
	}

	[Test]
	public void GameplayAnimator_ResumingOnscreen_PosesAtOnce_AndDeliversOnlyNewMarkers()
	{
		var node = Clip("Walk");
		var graph = Graph(node);
		var program = Program(graph, new() { ["Walk"] = Motion("root", 1, markers: [new() { Name = "Foot", Time = .45f }]) });
		var world = CreateWorldWithCamera();
		var unit = AddOffscreenAnimator(world, graph, program.CreateInstance(), AnimatorCullingMode.UpdateGameplay);
		var system = new AnimationSystem();
		system.Update(.1f, world);
		system.Update(.3f, world);
		ref var animator = ref world.GetComponent<Animator>(unit);
		var instance = animator.GraphInstance!;

		world.SetLocalPosition(unit, new Vector3(0, 0, 10));
		system.Update(.1f, world);

		var culled = animator.WasVisibilityCulled;
		Assert.Multiple(() =>
		{
			Assert.That(culled, Is.False);
			Assert.That(instance.Output.Bones[0].Position.X, Is.EqualTo(.5f).Within(1e-5f));
			Assert.That(instance.Markers.Select(marker => marker.Name), Is.EqualTo(new[] { "Foot" }));
		});
	}

	[Test]
	public void AlwaysAnimate_PosesWhileCulled()
	{
		var node = Clip("Walk");
		var graph = Graph(node);
		var program = Program(graph, new() { ["Walk"] = Motion("root", 1) });
		var world = CreateWorldWithCamera();
		var unit = AddOffscreenAnimator(world, graph, program.CreateInstance(), AnimatorCullingMode.AlwaysAnimate);
		var system = new AnimationSystem();
		system.Update(.1f, world);

		system.Update(.2f, world);

		ref var animator = ref world.GetComponent<Animator>(unit);
		Assert.That(animator.GraphInstance!.Output.Bones[0].Position.X, Is.EqualTo(.3f).Within(1e-5f));
	}

	[Test]
	public void CurveBlendModesAndMarkerPayloads_RoundTripThroughJson()
	{
		var node = new AnimationNode
		{
			Kind = AnimationNodeKind.MaskedBlend,
			CurveBlend = AnimationCurveBlendMode.UseBaseWhenMissing,
			CurveBlendOverrides = [new() { Curve = "BlockWalk", Mode = AnimationCurveBlendMode.Max }]
		};
		var graph = new AnimationGraph { Nodes = [node] };
		var marker = new AnimationMarker
		{
			Name = "Hit",
			IntValue = 3,
			StringValue = "Heavy",
			MinimumWeight = .5f
		};

		var readGraph = JsonSerializer.Deserialize(
			JsonSerializer.Serialize(graph, EngineJsonContext.Default.AnimationGraph),
			EngineJsonContext.Default.AnimationGraph)!;
		var readMarker = marker.Clone();

		Assert.Multiple(() =>
		{
			Assert.That(readGraph.Nodes[0].CurveBlend, Is.EqualTo(AnimationCurveBlendMode.UseBaseWhenMissing));
			Assert.That(readGraph.Nodes[0].CurveBlendOverrides.Single().Mode, Is.EqualTo(AnimationCurveBlendMode.Max));
			Assert.That(readMarker.IntValue, Is.EqualTo(3));
			Assert.That(readMarker.StringValue, Is.EqualTo("Heavy"));
			Assert.That(readMarker.MinimumWeight, Is.EqualTo(.5f));
		});
	}

	private AnimationGraphInstance Layered(AnimationCurveBlendMode mode, float baseCurve, float? overlayCurve, float weight)
	{
		var baseClip = Clip("Base");
		var overlayClip = Clip("Overlay");
		var blend = new AnimationNode
		{
			Kind = AnimationNodeKind.MaskedBlend,
			Inputs = [baseClip.Id, overlayClip.Id],
			Value = weight,
			CurveBlend = mode
		};
		AnimationCurve[] overlayCurves = overlayCurve is { } value ? [Step("BlockWalk", value)] : [];

		return Program(
			Graph(blend, baseClip, overlayClip),
			new()
			{
				["Base"] = Motion("root", 1, curves: [Step("BlockWalk", baseCurve)]),
				["Overlay"] = Motion("hand", 1, curves: overlayCurves)
			},
			new BoneMask { Bones = [new() { Bone = "hand" }] }).CreateInstance();
	}

	private static World CreateWorldWithCamera()
	{
		var world = new World(WorldTag.Game);
		var camera = new Camera { ScreenResolution = new(800, 600) };
		camera.SetPerspective(70);
		var cameraEntity = world.CreateEntity("camera", Matrix4x4.Identity);
		world.AddComponent(cameraEntity, camera);

		return world;
	}

	/// <summary>An animated, skinned unit far off to the side of the camera, so visibility culls it.</summary>
	private Entity AddOffscreenAnimator(World world, AnimationGraph graph, AnimationGraphInstance instance, AnimatorCullingMode culling)
	{
		var unit = world.CreateEntity("unit", new Vector3(100, 0, 10), Quaternion.Identity, Vector3.One);
		world.AddComponent(unit, new Animator
		{
			Skeleton = _skeleton,
			Graph = graph,
			GraphInstance = instance,
			Pose = instance.Output,
			SkinningMatrices = new Matrix4x4[_skeleton.BoneCount],
			PreviousSkinningMatrices = new Matrix4x4[_skeleton.BoneCount],
			Culling = culling
		});

		var meshEntity = world.CreateEntity("mesh", Matrix4x4.Identity);
		world.SetParent(meshEntity, unit);
		var mesh = new Mesh(
			[new Vector4(-.5f, 0, 0, 1), new Vector4(.5f, 0, 0, 1), new Vector4(0, 1, 0, 1)],
			[0u, 1u, 2u],
			boneIndices: new uint[12],
			boneWeights: new float[12]);
		world.AddComponent(meshEntity, new SkinnedMeshRenderer { AnimatorEntity = unit, Mesh = mesh });

		return unit;
	}

	private static AnimationNode Clip(string slot)
	{
		return new AnimationNode
		{
			Kind = AnimationNodeKind.Clip,
			ClipSlot = slot,
			Loop = true
		};
	}

	private static AnimationCurve Step(string name, float value)
	{
		return new AnimationCurve
		{
			Name = name,
			Interpolation = CurveInterpolation.Constant,
			Times = [0],
			Values = [value]
		};
	}

	/// <summary>A one-second clip that moves <paramref name="bone"/> along X from 0 to <paramref name="end"/>.</summary>
	private static AnimationClip Motion(string bone, float end, AnimationCurve[]? curves = null, AnimationMarker[]? markers = null)
	{
		TransformTrack[] tracks =
		[
			new(
				AnimationBinding.ForBone(bone),
				new Vector3Curve([0, 1], [Vector3.Zero, Vector3.UnitX * end]),
				QuaternionCurve.Empty,
				Vector3Curve.Empty)
		];

		return new AnimationClip("motion", 1, 30, true, tracks, [], "", [], curves, markers);
	}

	private static AnimationGraph Graph(AnimationNode result, params AnimationNode[] nodes)
	{
		var output = new AnimationNode
		{
			Kind = AnimationNodeKind.Output,
			Inputs = [result.Id]
		};

		return new AnimationGraph
		{
			Nodes = [.. nodes, result, output],
			Output = output.Id
		};
	}

	private CompiledAnimationGraph Program(AnimationGraph graph, Dictionary<string, AnimationClip> clips, BoneMask? mask = null)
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
