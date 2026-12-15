using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.Editor.UnityImport;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Converts a small controller modelled on By Coin and Blade's AC_Humanoid: a base layer of sub-state machines entered
/// and left through Exit, trigger parameters, an any-state hit with a transition offset, directional and locomotion
/// blend trees, a talk machine picked by an integer, an upper-body layer with an empty pass-through state, an additive
/// layer and an override controller.
/// </summary>
[TestFixture]
public sealed class UnityAnimatorControllerConversionTests
{
	private const string ControllerKey = "AC_Test_1234abcd_9100000";
	private const string OverrideKey = "AOC_Sword_5678abcd_22100000";

	private const string Fixture = """
		{
			"formatVersion": 1,
			"unityVersion": "6000.0.69f1",
			"warnings": [],
			"controllers": [
				{
					"key": "AC_Test_1234abcd_9100000",
					"name": "AC_Test",
					"path": "Assets/Animation/AC_Test.controller",
					"humanoid": true,
					"parameters": [
						{ "name": "Speed", "type": "Float", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "SidewaysSpeed", "type": "Float", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "HitDirection", "type": "Float", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "Width", "type": "Float", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "Height", "type": "Float", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "Attack", "type": "Trigger", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "Hit", "type": "Trigger", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "Talking", "type": "Bool", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "TalkAnimation", "type": "Int", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "CanWalk", "type": "Bool", "defaultFloat": 0, "defaultInt": 0, "defaultBool": true },
						{ "name": "Blocking", "type": "Bool", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "HasShield", "type": "Bool", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false }
					],
					"layers": [
						{
							"name": "Base Layer",
							"weight": 0,
							"blending": "Override",
							"syncedLayerIndex": -1,
							"maskBones": null,
							"stateMachine": {
								"name": "Base Layer",
								"path": "Base Layer",
								"defaultState": "Base Layer.Movement.Locomotion",
								"anyStateTransitions": [
									{
										"destination": "Base Layer.Hit", "destinationKind": "state",
										"conditions": [ { "mode": "If", "parameter": "Hit", "threshold": 0 } ],
										"hasExitTime": false, "exitTime": 0.75, "duration": 0.1, "hasFixedDuration": true, "offset": 0.25,
										"interruptionSource": "None", "orderedInterruption": true, "canTransitionToSelf": true
									}
								],
								"entryTransitions": [],
								"exitTransitions": [],
								"behaviours": [],
								"states": [
									{
										"name": "Hit", "path": "Base Layer.Hit", "speed": 1, "writeDefaults": true, "tag": "",
										"motion": { "blendTree": { "name": "Blend Tree", "type": "Simple1D", "parameter": "HitDirection", "parameterY": "Speed", "children": [
											{ "threshold": -0.1, "position": [0, 0], "timeScale": 0.8, "motion": { "clip": "hitLeft" } },
											{ "threshold": 0, "position": [0, 0], "timeScale": 0.8, "motion": { "clip": "hitFront" } },
											{ "threshold": 0.1, "position": [0, 0], "timeScale": 0.8, "motion": { "clip": "hitRight" } }
										] } },
										"transitions": [
											{ "destination": "exit", "destinationKind": "exit", "conditions": [], "hasExitTime": true, "exitTime": 0.75, "duration": 0.25, "hasFixedDuration": true }
										],
										"behaviours": [
											{ "type": "Utility.AnimatorSetBool", "fields": { "onUpdate": false, "variableName": "CanWalk", "setting": false } }
										]
									},
									{
										"name": "Petting", "path": "Base Layer.Petting", "speed": 1, "writeDefaults": true, "tag": "",
										"motion": { "blendTree": { "name": "Blend Tree", "type": "FreeformDirectional2D", "parameter": "Width", "parameterY": "Height", "children": [
											{ "threshold": 0, "position": [0, 0], "timeScale": 1.5, "motion": { "clip": "pet00" } },
											{ "threshold": 0.25, "position": [1, 0], "timeScale": 1.5, "motion": { "clip": "pet10" } },
											{ "threshold": 0.5, "position": [0.5, 0.5], "timeScale": 1.5, "motion": { "clip": "petMiddle" } },
											{ "threshold": 0.75, "position": [0, 1], "timeScale": 1.5, "motion": { "clip": "pet01" } },
											{ "threshold": 1, "position": [1, 1], "timeScale": 1.5, "motion": { "clip": "pet11" } }
										] } },
										"transitions": [
											{ "destination": "exit", "destinationKind": "exit", "conditions": [], "hasExitTime": true, "exitTime": 0.9, "duration": 0.25, "hasFixedDuration": true }
										],
										"behaviours": []
									}
								],
								"stateMachines": [
									{
										"name": "Movement",
										"path": "Base Layer.Movement",
										"defaultState": "Base Layer.Movement.Locomotion",
										"anyStateTransitions": [],
										"entryTransitions": [],
										"behaviours": [],
										"exitTransitions": [
											{ "destination": "Base Layer.Attack", "destinationKind": "stateMachine", "conditions": [ { "mode": "If", "parameter": "Attack", "threshold": 0 } ] },
											{ "destination": "Base Layer.Talking", "destinationKind": "stateMachine", "conditions": [ { "mode": "If", "parameter": "Talking", "threshold": 0 } ] }
										],
										"states": [
											{
												"name": "Locomotion", "path": "Base Layer.Movement.Locomotion", "speed": 1, "writeDefaults": true, "tag": "",
												"motion": { "blendTree": { "name": "Blend Tree", "type": "FreeformCartesian2D", "parameter": "SidewaysSpeed", "parameterY": "Speed", "children": [
													{ "threshold": 0, "position": [0, 0], "timeScale": 1, "motion": { "clip": "idle" } },
													{ "threshold": 1, "position": [0, 1.5], "timeScale": 1.3, "motion": { "clip": "walk" } },
													{ "threshold": 2, "position": [-0.02, 4], "timeScale": 1, "motion": { "clip": "run" } },
													{ "threshold": 3, "position": [-1, 0], "timeScale": 1, "motion": { "clip": "turnLeft" } },
													{ "threshold": 4, "position": [1, 0], "timeScale": 1, "motion": { "clip": "turnRight" } }
												] } },
												"transitions": [
													{ "destination": "exit", "destinationKind": "exit", "conditions": [ { "mode": "If", "parameter": "Attack", "threshold": 0 } ], "hasExitTime": false, "exitTime": 0, "duration": 0.1, "hasFixedDuration": true },
													{ "destination": "exit", "destinationKind": "exit", "conditions": [ { "mode": "If", "parameter": "Talking", "threshold": 0 } ], "hasExitTime": false, "exitTime": 0, "duration": 0.25, "hasFixedDuration": true },
													{ "destination": "Base Layer.Petting", "destinationKind": "state", "conditions": [ { "mode": "Greater", "parameter": "Width", "threshold": 0 } ], "hasExitTime": false, "exitTime": 0, "duration": 0.25, "hasFixedDuration": true, "mute": true }
												],
												"behaviours": []
											}
										],
										"stateMachines": []
									},
									{
										"name": "Attack",
										"path": "Base Layer.Attack",
										"defaultState": "Base Layer.Attack.Combo 1",
										"anyStateTransitions": [],
										"entryTransitions": [],
										"behaviours": [
											{ "type": "Utility.AnimatorSetInt", "fields": { "variableName": "CurrentCombo", "setting": 3 } }
										],
										"exitTransitions": [
											{ "destination": "Base Layer.Movement", "destinationKind": "stateMachine", "conditions": [] }
										],
										"states": [
											{
												"name": "Combo 1", "path": "Base Layer.Attack.Combo 1", "speed": 1.3, "writeDefaults": true, "tag": "",
												"motion": { "clip": "attack1" },
												"transitions": [
													{ "destination": "Base Layer.Attack.Combo 2", "destinationKind": "state", "conditions": [ { "mode": "If", "parameter": "Attack", "threshold": 0 } ], "hasExitTime": true, "exitTime": 1, "duration": 0, "hasFixedDuration": true },
													{ "destination": "exit", "destinationKind": "exit", "conditions": [], "hasExitTime": true, "exitTime": 1, "duration": 0.5, "hasFixedDuration": false, "interruptionSource": "Destination" }
												],
												"behaviours": []
											},
											{
												"name": "Combo 2", "path": "Base Layer.Attack.Combo 2", "speed": 1, "writeDefaults": true, "tag": "",
												"motion": { "clip": "attack2" },
												"transitions": [
													{ "destination": "exit", "destinationKind": "exit", "conditions": [], "hasExitTime": true, "exitTime": 0.6, "duration": 0.25, "hasFixedDuration": true }
												],
												"behaviours": []
											}
										],
										"stateMachines": []
									},
									{
										"name": "Talking",
										"path": "Base Layer.Talking",
										"defaultState": "Base Layer.Talking.Entry",
										"anyStateTransitions": [],
										"behaviours": [],
										"entryTransitions": [
											{ "destination": "Base Layer.Talking.Talk1", "destinationKind": "state", "conditions": [ { "mode": "Equals", "parameter": "TalkAnimation", "threshold": 1 } ] },
											{ "destination": "Base Layer.Talking.Talk2", "destinationKind": "state", "conditions": [ { "mode": "Equals", "parameter": "TalkAnimation", "threshold": 2 } ] },
											{ "destination": "Base Layer.Talking.Entry", "destinationKind": "state", "conditions": [] },
											{ "destination": "Base Layer.Talking.Talk3", "destinationKind": "state", "conditions": [ { "mode": "Equals", "parameter": "TalkAnimation", "threshold": 3 } ] }
										],
										"exitTransitions": [
											{ "destination": "Base Layer.Hit", "destinationKind": "state", "conditions": [ { "mode": "If", "parameter": "Talking", "threshold": 0 } ] },
											{ "destination": "Base Layer.Movement", "destinationKind": "stateMachine", "conditions": [ { "mode": "IfNot", "parameter": "Talking", "threshold": 0 } ] }
										],
										"states": [
											{ "name": "Entry", "path": "Base Layer.Talking.Entry", "speed": 1, "writeDefaults": true, "tag": "", "motion": null, "transitions": [
												{ "destination": "exit", "destinationKind": "exit", "conditions": [ { "mode": "IfNot", "parameter": "Talking", "threshold": 0 } ], "hasExitTime": false, "duration": 0.25, "hasFixedDuration": true }
											], "behaviours": [] },
											{ "name": "Talk1", "path": "Base Layer.Talking.Talk1", "speed": 1, "writeDefaults": true, "tag": "", "motion": { "clip": "talk1" }, "transitions": [
												{ "destination": "exit", "destinationKind": "exit", "conditions": [ { "mode": "IfNot", "parameter": "Talking", "threshold": 0 } ], "hasExitTime": false, "duration": 0.25, "hasFixedDuration": true }
											], "behaviours": [] },
											{ "name": "Talk2", "path": "Base Layer.Talking.Talk2", "speed": 1, "writeDefaults": true, "tag": "", "motion": { "clip": "talk2" }, "transitions": [
												{ "destination": "exit", "destinationKind": "exit", "conditions": [ { "mode": "IfNot", "parameter": "Talking", "threshold": 0 } ], "hasExitTime": false, "duration": 0.25, "hasFixedDuration": true }
											], "behaviours": [] },
											{ "name": "Talk3", "path": "Base Layer.Talking.Talk3", "speed": 1, "writeDefaults": true, "tag": "", "motion": { "clip": "talk3" }, "transitions": [], "behaviours": [] }
										],
										"stateMachines": []
									}
								]
							}
						},
						{
							"name": "Upper Body",
							"weight": 1,
							"blending": "Override",
							"syncedLayerIndex": -1,
							"mask": "Assets/Animation/UpperBody.mask",
							"maskBones": [ "Spine1", "Hand_L", "Ghost" ],
							"stateMachine": {
								"name": "Upper Body",
								"path": "Upper Body",
								"defaultState": "Upper Body.Idle",
								"anyStateTransitions": [],
								"entryTransitions": [],
								"exitTransitions": [],
								"behaviours": [],
								"stateMachines": [],
								"states": [
									{ "name": "Idle", "path": "Upper Body.Idle", "speed": 1, "writeDefaults": true, "tag": "", "motion": null, "transitions": [
										{ "destination": "Upper Body.Block", "destinationKind": "state", "conditions": [ { "mode": "If", "parameter": "Blocking", "threshold": 0 }, { "mode": "IfNot", "parameter": "HasShield", "threshold": 0 } ], "hasExitTime": false, "duration": 0.25, "hasFixedDuration": true }
									], "behaviours": [] },
									{ "name": "Block", "path": "Upper Body.Block", "speed": 1, "writeDefaults": true, "tag": "", "motion": { "clip": "block" }, "transitions": [
										{ "destination": "Upper Body.Idle", "destinationKind": "state", "conditions": [ { "mode": "IfNot", "parameter": "Blocking", "threshold": 0 } ], "hasExitTime": false, "duration": 0.25, "hasFixedDuration": true }
									], "behaviours": [] }
								]
							}
						},
						{
							"name": "Breathing",
							"weight": 1,
							"blending": "Additive",
							"syncedLayerIndex": -1,
							"maskBones": null,
							"stateMachine": {
								"name": "Breathing", "path": "Breathing", "defaultState": "Breathing.Breathe",
								"anyStateTransitions": [], "entryTransitions": [], "exitTransitions": [], "behaviours": [], "stateMachines": [],
								"states": [ { "name": "Breathe", "path": "Breathing.Breathe", "speed": 1, "motion": { "clip": "idle" }, "transitions": [], "behaviours": [] } ]
							}
						}
					]
				}
			],
			"overrideControllers": [
				{
					"key": "AOC_Sword_5678abcd_22100000",
					"name": "AOC_Sword",
					"path": "Assets/Animation/AOC_Sword.overrideController",
					"baseController": "AC_Test_1234abcd_9100000",
					"overrides": [
						{ "original": "attack1", "override": "swordAttack1" },
						{ "original": "walk", "override": "notImported" }
					]
				}
			],
			"clips": [
				{ "key": "idle", "name": "Idle", "length": 2, "loop": true },
				{ "key": "walk", "name": "Walk", "length": 1, "loop": true },
				{ "key": "run", "name": "Run", "length": 0.8, "loop": true },
				{ "key": "turnLeft", "name": "TurnLeft", "length": 1, "loop": true },
				{ "key": "turnRight", "name": "TurnRight", "length": 1, "loop": true },
				{ "key": "hitLeft", "name": "HitLeft", "length": 1, "loop": false },
				{ "key": "hitFront", "name": "HitFront", "length": 1, "loop": false },
				{ "key": "hitRight", "name": "HitRight", "length": 1, "loop": false },
				{ "key": "pet00", "name": "Pet", "length": 2, "loop": false },
				{ "key": "pet10", "name": "Pet", "length": 2, "loop": false },
				{ "key": "pet01", "name": "Pet01", "length": 2, "loop": false },
				{ "key": "pet11", "name": "Pet11", "length": 2, "loop": false },
				{ "key": "petMiddle", "name": "PetMiddle", "length": 2, "loop": false },
				{ "key": "attack1", "name": "Attack1", "length": 1, "loop": false },
				{ "key": "attack2", "name": "Attack2", "length": 1, "loop": false },
				{ "key": "talk1", "name": "Talk1", "length": 3, "loop": true },
				{ "key": "talk2", "name": "Talk2", "length": 3, "loop": true },
				{ "key": "talk3", "name": "Talk3", "length": 3, "loop": true },
				{ "key": "block", "name": "Block", "length": 1, "loop": true },
				{ "key": "swordAttack1", "name": "SwordAttack1", "length": 1.2, "loop": false },
				{ "key": "notImported", "name": "NotImported", "length": 1, "loop": false }
			]
		}
		""";

	private static readonly string[] SkeletonBones = ["Hips", "Spine1", "Hand_L"];

	private static UnityControllerGraphPlan Plan(IReadOnlyCollection<string>? availableClips = null)
	{
		var export = UnityControllerExport.Parse(Fixture);
		var clips = availableClips ?? export.Clips.Select(clip => clip.Key).Where(key => key != "notImported").ToArray();

		return UnityAnimatorControllerConversion.Plan(export, ControllerKey, clips, SkeletonBones);
	}

	private static AnimationNode Node(UnityControllerGraphPlan plan, string name, AnimationNodeKind kind)
	{
		return plan.Graph.Nodes.Single(node => node.Name == name && node.Kind == kind);
	}

	private static AnimationNode BaseStateMachine(UnityControllerGraphPlan plan)
	{
		return Node(plan, "Base Layer", AnimationNodeKind.StateMachine);
	}

	/// <summary>The input index of the state at <paramref name="path"/> in its state machine node.</summary>
	private static int StateIndex(UnityControllerGraphPlan plan, string path)
	{
		return plan.States.Single(state => state.Path == path).Input;
	}

	private static bool HasCondition(AnimationTransition transition, string parameter, AnimationComparison comparison, float value)
	{
		return transition.Conditions.Any(condition =>
			condition.Parameter == parameter &&
			condition.Comparison == comparison &&
			condition.Value == value);
	}

	[Test]
	public void Parameters_KeepTheirTypes_IncludingTriggers_AndLayersGetAWeight()
	{
		var plan = Plan();
		var parameters = plan.Graph.Parameters.ToDictionary(parameter => parameter.Name);

		Assert.Multiple(() =>
		{
			Assert.That(parameters["Speed"].Type, Is.EqualTo(AnimationParameterType.Float));
			Assert.That(parameters["TalkAnimation"].Type, Is.EqualTo(AnimationParameterType.Integer));
			Assert.That(parameters["CanWalk"].Type, Is.EqualTo(AnimationParameterType.Bool));
			Assert.That(parameters["CanWalk"].Default, Is.EqualTo(1));
			Assert.That(parameters["Attack"].Type, Is.EqualTo(AnimationParameterType.Trigger));
			Assert.That(parameters["Attack"].Default, Is.Zero);
			Assert.That(plan.Triggers, Is.EquivalentTo(new[] { "Attack", "Hit" }));
			Assert.That(parameters["Upper Body Weight"].Type, Is.EqualTo(AnimationParameterType.Float));
			Assert.That(parameters["Upper Body Weight"].Default, Is.EqualTo(1));
			Assert.That(parameters.ContainsKey("Breathing Weight"), Is.False);
			Assert.That(plan.Unsupported, Has.None.Contains("Trigger"));
		});
	}

	[Test]
	public void SubStateMachines_AreFlattened_WithTheDefaultStateFirst()
	{
		var plan = Plan();
		var machine = BaseStateMachine(plan);
		var states = plan.States.Where(state => state.StateMachine == machine.Id).OrderBy(state => state.Input).ToArray();

		Assert.Multiple(() =>
		{
			Assert.That(
				states.Select(state => state.Path),
				Is.EqualTo(new[]
				{
					"Base Layer.Movement.Locomotion",
					"Base Layer.Hit",
					"Base Layer.Petting",
					"Base Layer.Attack.Combo 1",
					"Base Layer.Attack.Combo 2",
					"Base Layer.Talking.Entry",
					"Base Layer.Talking.Talk1",
					"Base Layer.Talking.Talk2",
					"Base Layer.Talking.Talk3"
				}));
			Assert.That(states.Select(state => state.Pose), Is.EqualTo(machine.Inputs));
			Assert.That(states[0].ClipKeys, Is.EqualTo(new[] { "idle", "walk", "run", "turnLeft", "turnRight" }));
			Assert.That(states[1].ClipKeys, Is.EqualTo(new[] { "hitLeft", "hitFront", "hitRight" }));
		});
	}

	[Test]
	public void ExitTransitions_FollowTheParentsTransitionsOutOfTheSubStateMachine_IntoItsEntries()
	{
		var plan = Plan();
		var machine = BaseStateMachine(plan);
		var locomotion = StateIndex(plan, "Base Layer.Movement.Locomotion");
		var fromLocomotion = machine.Transitions.Where(transition => transition.From == locomotion).ToList();
		var talk1 = StateIndex(plan, "Base Layer.Talking.Talk1");
		var talk3 = StateIndex(plan, "Base Layer.Talking.Talk3");
		var entry = StateIndex(plan, "Base Layer.Talking.Entry");
		var combo1 = StateIndex(plan, "Base Layer.Attack.Combo 1");
		var petting = StateIndex(plan, "Base Layer.Petting");

		var toCombo = fromLocomotion.Single(transition => transition.To == combo1 && HasCondition(transition, "Talking", AnimationComparison.Equal, 1) == false);
		var toTalk1 = fromLocomotion.Single(transition => transition.To == talk1 && HasCondition(transition, "Attack", AnimationComparison.Equal, 1) == false);
		var toEntry = fromLocomotion.Where(transition => transition.To == entry).ToList();

		Assert.Multiple(() =>
		{
			Assert.That(HasCondition(toCombo, "Attack", AnimationComparison.Equal, 1), Is.True);
			Assert.That(toCombo.Duration, Is.EqualTo(0.1f));
			Assert.That(HasCondition(toTalk1, "Talking", AnimationComparison.Equal, 1), Is.True);
			Assert.That(HasCondition(toTalk1, "TalkAnimation", AnimationComparison.Equal, 1), Is.True);
			Assert.That(toEntry, Is.Not.Empty);

			// The unconditional entry to "Entry" comes before Talk3's, so Talk3 can never be entered.
			Assert.That(machine.Transitions.Any(transition => transition.To == talk3), Is.False);

			// The muted transition to Petting is gone.
			Assert.That(fromLocomotion.Any(transition => transition.To == petting), Is.False);
		});
	}

	[Test]
	public void ContradictoryConditions_AreDropped_AndAnyStateTransitionsComeFirst()
	{
		var plan = Plan();
		var machine = BaseStateMachine(plan);
		var talk1 = StateIndex(plan, "Base Layer.Talking.Talk1");
		var hit = StateIndex(plan, "Base Layer.Hit");
		var locomotion = StateIndex(plan, "Base Layer.Movement.Locomotion");
		var fromTalk1 = machine.Transitions.Where(transition => transition.From == talk1).ToList();

		Assert.Multiple(() =>
		{
			// Talk1 exits on Talking false; the Talking machine's exit to Hit needs Talking true.
			Assert.That(fromTalk1.Any(transition => transition.To == hit), Is.False);
			Assert.That(fromTalk1.Any(transition => transition.To == locomotion), Is.True);
			Assert.That(machine.Transitions[0].From, Is.EqualTo(-1));
			Assert.That(machine.Transitions[0].To, Is.EqualTo(hit));
			Assert.That(machine.Transitions.Skip(1).All(transition => transition.From >= 0), Is.True);
		});
	}

	[Test]
	public void ExitTimes_AndNormalizedDurations_AreConverted()
	{
		var plan = Plan();
		var machine = BaseStateMachine(plan);
		var combo1 = StateIndex(plan, "Base Layer.Attack.Combo 1");
		var combo2 = StateIndex(plan, "Base Layer.Attack.Combo 2");
		var locomotion = StateIndex(plan, "Base Layer.Movement.Locomotion");
		var toCombo2 = machine.Transitions.Single(transition => transition.From == combo1 && transition.To == combo2);
		var backToLocomotion = machine.Transitions.Single(transition => transition.From == combo1 && transition.To == locomotion);

		Assert.Multiple(() =>
		{
			Assert.That(toCombo2.ExitTime, Is.EqualTo(1));
			Assert.That(HasCondition(toCombo2, "Attack", AnimationComparison.Equal, 1), Is.True);

			// 0.5 of Combo 1, a one second clip played at 1.3 times its speed.
			Assert.That(backToLocomotion.Duration, Is.EqualTo(0.5f / 1.3f).Within(1e-5f));
			Assert.That(backToLocomotion.ExitTime, Is.EqualTo(1));
			Assert.That(plan.Unsupported, Has.Some.StartsWith("Interruption sources other than Destination were not carried over"));
		});
	}

	[Test]
	public void BlendTrees_BecomeSynchronisedBlendsWithUnityTiming_OrBilinearBlends()
	{
		var plan = Plan();
		var locomotion = Node(plan, "Locomotion", AnimationNodeKind.Blend2D);
		var walk = plan.Graph.Nodes.Single(node => node.Id == locomotion.Inputs[1]);
		var hitBlend = Node(plan, "Hit", AnimationNodeKind.Locomotion1D);
		var hit = Node(plan, "Hit / HitFront", AnimationNodeKind.Clip);
		var petting = Node(plan, "Petting", AnimationNodeKind.Blend);

		Assert.Multiple(() =>
		{
			// A cartesian tree with clips off its main axis keeps them all, where Unity placed them.
			Assert.That(locomotion.Parameter, Is.EqualTo("SidewaysSpeed"));
			Assert.That(locomotion.ParameterY, Is.EqualTo("Speed"));
			Assert.That(locomotion.Positions.Select(position => (position.X, position.Y)), Is.EqualTo(new[] { (0.0f, 0.0f), (0.0f, 1.5f), (-0.02f, 4.0f), (-1.0f, 0.0f), (1.0f, 0.0f) }));
			Assert.That(walk.ClipSlot, Is.EqualTo("Walk"));
			Assert.That(walk.Speed, Is.EqualTo(1.3f).Within(1e-5f));
			Assert.That(petting.Parameter, Is.EqualTo("Height"));
			Assert.That(petting.Inputs.Select(id => plan.Graph.Nodes.Single(node => node.Id == id).Parameter), Is.All.EqualTo("Width"));

			// A 1D tree of non-looping clips around zero keeps every child, its thresholds and the clips' looping.
			Assert.That(hitBlend.Parameter, Is.EqualTo("HitDirection"));
			Assert.That(hitBlend.Thresholds, Is.EqualTo(new[] { -0.1f, 0, 0.1f }));
			Assert.That(hitBlend.SyncRate, Is.EqualTo(AnimationSyncRate.BlendedLength));
			Assert.That(hitBlend.Inputs[1], Is.EqualTo(hit.Id));
			Assert.That(hit.Loop, Is.False);
			Assert.That(hit.Speed, Is.EqualTo(0.8f).Within(1e-5f));

			Assert.That(plan.Unsupported, Has.None.StartsWith("2D blend trees became a synchronised 1D blend along one axis"));
			Assert.That(plan.Unsupported, Has.Some.StartsWith("2D blend trees became a bilinear blend"));
			Assert.That(plan.Unsupported, Has.None.Contains("parameter / threshold"));
			Assert.That(plan.Unsupported, Has.None.StartsWith("Clips authored without looping"));
			Assert.That(plan.Unsupported, Has.None.Contains("kept HitFront"));
		});
	}

	[Test]
	public void BlendTrees_WithAChildThatIsNotAnImportedClip_PlayTheirNearestChild()
	{
		var export = UnityControllerExport.Parse(Fixture);
		var available = export.Clips.Select(clip => clip.Key).Where(key => key != "hitLeft").ToArray();
		var plan = Plan(available);

		Assert.Multiple(() =>
		{
			Assert.That(plan.Graph.Nodes.Any(node => node.Name == "Hit" && node.Kind == AnimationNodeKind.Locomotion1D), Is.False);
			Assert.That(Node(plan, "Hit / HitFront", AnimationNodeKind.Clip).Loop, Is.False);
			Assert.That(plan.Unsupported, Has.Some.Contains("kept HitFront"));
		});
	}

	[Test]
	public void TransitionOffsets_StartTheDestinationPartWayIn()
	{
		var plan = Plan();
		var hit = Node(plan, "Hit / HitFront", AnimationNodeKind.Clip);

		Assert.That(hit.StartTime, Is.EqualTo(0.25f).Within(1e-5f));
	}

	[Test]
	public void ClipSlots_AreNamedAfterTheirClips_AndDistinctClipsWithOneNameGetDistinctSlots()
	{
		var plan = Plan();

		Assert.Multiple(() =>
		{
			Assert.That(plan.ClipSlots["Walk"], Is.EqualTo("walk"));
			Assert.That(plan.ClipSlots["Pet"], Is.EqualTo("pet00"));
			Assert.That(plan.ClipSlots["Pet 2"], Is.EqualTo("pet10"));
			Assert.That(plan.ClipSlots["TurnLeft"], Is.EqualTo("turnLeft"));
			Assert.That(plan.ClipSlots.Values, Does.Not.Contain("petMiddle"));
		});
	}

	[Test]
	public void UpperBodyLayer_IsAMaskedBlend_WhoseEmptyStateShowsTheLayerBelow()
	{
		var plan = Plan();
		var upperBody = Node(plan, "Upper Body Layer", AnimationNodeKind.MaskedBlend);
		var machine = Node(plan, "Upper Body", AnimationNodeKind.StateMachine);
		var mask = plan.Masks.Single();

		Assert.Multiple(() =>
		{
			Assert.That(upperBody.Parameter, Is.EqualTo("Upper Body Weight"));
			Assert.That(upperBody.CurveBlend, Is.EqualTo(AnimationCurveBlendMode.UseBaseWhenMissing));
			Assert.That(upperBody.Inputs, Is.EqualTo(new[] { BaseStateMachine(plan).Id, machine.Id }));
			Assert.That(machine.Inputs[0], Is.EqualTo(BaseStateMachine(plan).Id));
			Assert.That(mask.NodeId, Is.EqualTo(upperBody.Id));
			Assert.That(mask.Bones, Is.EqualTo(new[] { "Spine1", "Hand_L" }));
			Assert.That(plan.Warnings, Has.Some.Contains("Ghost"));
			Assert.That(plan.Unsupported, Has.Some.StartsWith("Additive layers were skipped"));
			Assert.That(plan.Graph.Nodes.Single(node => node.Id == plan.Graph.Output).Inputs, Is.EqualTo(new[] { upperBody.Id }));
		});
	}

	[Test]
	public void Behaviours_AreListedPerState_IncludingTheirStateMachines()
	{
		var plan = Plan();

		Assert.Multiple(() =>
		{
			var hit = plan.Behaviours.Single(entry => entry.StatePath == "Base Layer.Hit");
			Assert.That(hit.Behaviour.Type, Is.EqualTo("Utility.AnimatorSetBool"));
			Assert.That(hit.Behaviour.GetString("variableName"), Is.EqualTo("CanWalk"));
			Assert.That(
				plan.Behaviours.Where(entry => entry.Behaviour.Type == "Utility.AnimatorSetInt").Select(entry => entry.StatePath),
				Is.EqualTo(new[] { "Base Layer.Attack.Combo 1", "Base Layer.Attack.Combo 2" }));
		});
	}

	[Test]
	public void OverrideControllers_ReplaceTheirSlotsClips_AndKeepTheBaseClipWhenTheirsIsMissing()
	{
		var plan = Plan();
		var slots = plan.OverrideClipSlots[OverrideKey];

		Assert.Multiple(() =>
		{
			Assert.That(slots["Attack1"], Is.EqualTo("swordAttack1"));
			Assert.That(slots["Walk"], Is.EqualTo("walk"));
			Assert.That(slots["Idle"], Is.EqualTo("idle"));
			Assert.That(plan.Warnings, Has.Some.Contains("notImported"));
		});
	}

	[Test]
	public void MissingClips_PlayTheBindPose_AndGetNoSlot()
	{
		var export = UnityControllerExport.Parse(Fixture);
		var available = export.Clips.Select(clip => clip.Key).Where(key => key != "talk2").ToArray();
		var plan = Plan(available);

		Assert.Multiple(() =>
		{
			Assert.That(plan.ClipSlots.Values, Does.Not.Contain("talk2"));
			Assert.That(plan.Graph.Nodes.Any(node => node.Name == "Talk2 (missing clip)" && node.Kind == AnimationNodeKind.BindPose), Is.True);
			Assert.That(plan.Warnings, Has.Some.Contains("Talk2"));
		});
	}

	[Test]
	public void NodeIds_AreTheSameEveryTime()
	{
		var first = Plan();
		var second = Plan();

		Assert.That(second.Graph.Nodes.Select(node => node.Id), Is.EqualTo(first.Graph.Nodes.Select(node => node.Id)));
	}

	[Test]
	public void Graph_CompilesAndPlaysTheControllersTransitions()
	{
		var plan = Plan();
		var instance = Compile(plan).CreateInstance();
		var program = instance.Program;
		var machine = BaseStateMachine(plan);
		var locomotion = StateIndex(plan, "Base Layer.Movement.Locomotion");
		var combo1 = StateIndex(plan, "Base Layer.Attack.Combo 1");
		var hit = StateIndex(plan, "Base Layer.Hit");
		var talk2 = StateIndex(plan, "Base Layer.Talking.Talk2");
		var attack = program.GetParameter("Attack", AnimationParameterType.Trigger);
		var hitTrigger = program.GetParameter("Hit", AnimationParameterType.Trigger);
		var talking = program.GetParameter("Talking", AnimationParameterType.Bool);
		var talkAnimation = program.GetParameter("TalkAnimation", AnimationParameterType.Integer);

		int State()
		{
			return instance.States.Single(state => state.NodeId == machine.Id).State;
		}

		instance.Evaluate(0.1f);
		Assert.That(State(), Is.EqualTo(locomotion));

		instance.SetTrigger(attack);
		instance.Evaluate(0.1f);
		Assert.That(State(), Is.EqualTo(combo1));
		Assert.That(instance.GetParameter(attack), Is.Zero);

		// Without a second attack the combo ends and returns to locomotion through the Attack machine's exit.
		for (var i = 0; i < 12; i++)
		{
			instance.Evaluate(0.1f);
		}

		Assert.That(State(), Is.EqualTo(locomotion));

		instance.SetBool(talking, true);
		instance.SetInteger(talkAnimation, 2);
		instance.Evaluate(0.1f);
		Assert.That(State(), Is.EqualTo(talk2));

		instance.SetTrigger(hitTrigger);
		instance.Evaluate(0.1f);
		Assert.That(State(), Is.EqualTo(hit));
		Assert.That(instance.GetParameter(hitTrigger), Is.Zero);

		// The hit leaves through the layer's Exit, which re-enters its default state. The any-state transition into
		// Hit consumed its trigger, so it does not take the character back.
		instance.SetBool(talking, false);
		for (var i = 0; i < 12; i++)
		{
			instance.Evaluate(0.1f);
		}

		Assert.That(State(), Is.EqualTo(locomotion));
	}

	[Test]
	public void Triggers_SetBeforeAComboCanTakeThem_AreHeldUntilItDoes_AndAreConsumedOnce()
	{
		var plan = Plan();
		var instance = Compile(plan).CreateInstance();
		var machine = BaseStateMachine(plan);
		var locomotion = StateIndex(plan, "Base Layer.Movement.Locomotion");
		var combo1 = StateIndex(plan, "Base Layer.Attack.Combo 1");
		var combo2 = StateIndex(plan, "Base Layer.Attack.Combo 2");
		var attack = instance.Program.GetParameter("Attack", AnimationParameterType.Trigger);

		int State()
		{
			return instance.States.Single(state => state.NodeId == machine.Id).State;
		}

		instance.Evaluate(0.1f);
		instance.SetTrigger(attack);
		instance.Evaluate(0.1f);
		Assert.That(State(), Is.EqualTo(combo1));

		// A second attack early in Combo 1 waits for Combo 1's exit time, about 0.77 seconds, instead of being lost.
		instance.SetTrigger(attack);
		instance.Evaluate(0.1f);
		Assert.Multiple(() =>
		{
			Assert.That(State(), Is.EqualTo(combo1));
			Assert.That(instance.GetParameter(attack), Is.EqualTo(1));
		});

		for (var i = 0; i < 10; i++)
		{
			instance.Evaluate(0.1f);
		}

		Assert.Multiple(() =>
		{
			Assert.That(State(), Is.EqualTo(combo2));
			Assert.That(instance.GetParameter(attack), Is.Zero);
		});

		// Combo 2 returns to locomotion, and locomotion stays: no attack is left to start another combo.
		for (var i = 0; i < 12; i++)
		{
			instance.Evaluate(0.1f);
		}

		Assert.That(State(), Is.EqualTo(locomotion));
	}

	private static CompiledAnimationGraph Compile(UnityControllerGraphPlan plan)
	{
		var skeleton = new Skeleton(
			"rig",
			SkeletonBones,
			[-1, 0, 1],
			[BoneTransform.Identity, BoneTransform.Identity, BoneTransform.Identity],
			[Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity]);
		var export = UnityControllerExport.Parse(Fixture);
		var assets = new Dictionary<Guid, object>();
		var set = new AnimationSet();
		foreach (var (slot, clipKey) in plan.ClipSlots)
		{
			var source = export.Clips.Single(clip => clip.Key == clipKey);
			var id = Guid.NewGuid();
			assets[id] = new AnimationClip(
				source.Name,
				source.Length,
				30,
				source.Loop,
				[new TransformTrack(AnimationBinding.ForBone("Hips"), new Vector3Curve([0, source.Length], [Vector3.Zero, Vector3.UnitX]), QuaternionCurve.Empty, Vector3Curve.Empty)],
				[],
				"",
				[]);
			set.Clips[slot] = new AnimationSetEntry { Clip = new() { NodeId = id } };
		}

		foreach (var mask in plan.Masks)
		{
			var id = Guid.NewGuid();
			assets[id] = new BoneMask { Bones = mask.Bones.Select(bone => new BoneMaskEntry { Bone = bone, IncludeChildren = false }).ToList() };
			plan.Graph.Nodes.Single(node => node.Id == mask.NodeId).Mask = new() { NodeId = id };
		}

		return AnimationGraphCompiler.Compile(plan.Graph, skeleton, set, (id, _) => assets.GetValueOrDefault(id));
	}
}
