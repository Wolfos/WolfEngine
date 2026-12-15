using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace WolfEngine.UnityExporter
{
	/// <summary>What <see cref="AnimatorControllerExporter.Export"/> wrote.</summary>
	public sealed class ControllerExportResult
	{
		/// <summary>The key of every exported controller, including the base controllers of the override controllers.</summary>
		public IReadOnlyDictionary<RuntimeAnimatorController, string> Keys;

		/// <summary>Every clip the controllers and override controllers can play, in the order they were first found.</summary>
		public IReadOnlyList<AnimationClip> ReferencedClips;

		public List<string> Warnings;
	}

	/// <summary>
	/// Exports Animator controllers and Animator override controllers to <c>controllers.json</c>: their parameters, layers,
	/// state machines with sub-state machines, states, blend trees, transitions and state machine behaviours, as Unity
	/// authored them. The WolfEngine side (<c>UnityAnimatorControllerConversion</c>) decides how each maps to an
	/// animation graph.
	/// </summary>
	/// <remarks>
	/// Clips are referred to by <see cref="ExportKeys.ForClip"/> and listed once in the file's <c>clips</c> table with
	/// their length and loop flag. States and state machines are referred to by full dotted path, starting with the layer
	/// name, as Unity's <c>fullPathHash</c> spells them (<c>Base Layer.Movement.Strafe Movement</c>). An avatar mask becomes
	/// the list of bones it lets through: for humanoid controllers its body parts are resolved through the reference rig's
	/// avatar, and for generic ones its transform paths are used.
	/// </remarks>
	public static class AnimatorControllerExporter
	{
		public const int FormatVersion = 1;
		public const string FileName = "controllers.json";

		/// <param name="controllers">Animator controllers and override controllers. An override controller's base is exported too.</param>
		/// <param name="referenceRig">A character prefab with a humanoid avatar, which humanoid avatar masks are resolved on.</param>
		public static ControllerExportResult Export(
			IReadOnlyList<RuntimeAnimatorController> controllers,
			GameObject referenceRig,
			string outputFolder)
		{
			if (controllers == null) throw new ArgumentNullException(nameof(controllers));
			if (string.IsNullOrEmpty(outputFolder)) throw new ArgumentException("An output folder is required.", nameof(outputFolder));

			Directory.CreateDirectory(outputFolder);

			var warnings = new List<string>();
			var rig = new ReferenceRig(referenceRig, warnings);
			var baseControllers = new List<AnimatorController>();
			var overrideControllers = new List<AnimatorOverrideController>();
			foreach (var controller in controllers)
			{
				Collect(controller, baseControllers, overrideControllers, warnings);
			}

			// The first pass gathers the warnings and clips, so that the file can open with its warnings. Both passes see
			// the same assets in the same order, so they write the same body.
			var gathering = new ExportSession(rig, warnings);
			WriteBody(new ExportJsonWriter(), gathering, baseControllers, overrideControllers);

			var json = new ExportJsonWriter();
			json.BeginObject();
			json.Write("formatVersion", FormatVersion);
			json.Write("unityVersion", Application.unityVersion);
			json.WriteStrings("warnings", warnings);
			WriteBody(json, new ExportSession(rig, new List<string>()), baseControllers, overrideControllers);
			json.EndObject();
			json.Save(Path.Combine(outputFolder, FileName));

			var keys = new Dictionary<RuntimeAnimatorController, string>();
			foreach (var controller in baseControllers)
			{
				keys[controller] = Key(controller);
			}

			foreach (var controller in overrideControllers)
			{
				keys[controller] = Key(controller);
			}

			return new ControllerExportResult
			{
				Keys = keys,
				ReferencedClips = gathering.Clips,
				Warnings = warnings
			};
		}

		private static string Key(RuntimeAnimatorController controller)
		{
			return ExportKeys.ForAsset(controller, controller.name);
		}

		private static void Collect(
			RuntimeAnimatorController controller,
			List<AnimatorController> baseControllers,
			List<AnimatorOverrideController> overrideControllers,
			List<string> warnings)
		{
			if (controller == null)
			{
				warnings.Add("A controller in the export list is missing.");
				return;
			}

			if (controller is AnimatorOverrideController overrideController)
			{
				if (overrideControllers.Contains(overrideController) == false)
				{
					overrideControllers.Add(overrideController);
				}

				var root = GetBaseController(overrideController, warnings);
				if (root != null && baseControllers.Contains(root) == false)
				{
					baseControllers.Add(root);
				}

				return;
			}

			if (controller is AnimatorController animatorController)
			{
				if (baseControllers.Contains(animatorController) == false)
				{
					baseControllers.Add(animatorController);
				}

				return;
			}

			warnings.Add($"Controller '{controller.name}' is a {controller.GetType().Name}, which is not exported.");
		}

		/// <summary>The Animator controller at the bottom of a chain of override controllers.</summary>
		private static AnimatorController GetBaseController(AnimatorOverrideController overrideController, List<string> warnings)
		{
			var current = overrideController.runtimeAnimatorController;
			for (var depth = 0; depth < 32 && current is AnimatorOverrideController inner; depth++)
			{
				current = inner.runtimeAnimatorController;
			}

			if (current is AnimatorController root)
			{
				return root;
			}

			warnings.Add($"Override controller '{overrideController.name}' has no Animator controller at its base.");

			return null;
		}

		private static void WriteBody(
			ExportJsonWriter json,
			ExportSession session,
			IReadOnlyList<AnimatorController> baseControllers,
			IReadOnlyList<AnimatorOverrideController> overrideControllers)
		{
			json.BeginArray("controllers");
			foreach (var controller in baseControllers)
			{
				WriteController(json, controller, session);
			}

			json.EndArray();

			json.BeginArray("overrideControllers");
			foreach (var controller in overrideControllers)
			{
				WriteOverrideController(json, controller, session);
			}

			json.EndArray();

			json.BeginArray("clips");
			foreach (var clip in session.Clips)
			{
				WriteClip(json, clip);
			}

			json.EndArray();
		}

		private static void WriteController(ExportJsonWriter json, AnimatorController controller, ExportSession session)
		{
			json.BeginObject();
			json.Write("key", Key(controller));
			json.Write("name", controller.name);
			json.Write("path", AssetDatabase.GetAssetPath(controller));

			var humanoid = controller.animationClips.Any(clip => clip != null && clip.isHumanMotion);
			json.Write("humanoid", humanoid);

			json.BeginArray("parameters");
			foreach (var parameter in controller.parameters)
			{
				json.BeginObject();
				json.Write("name", parameter.name);
				json.Write("type", parameter.type.ToString());
				json.Write("defaultFloat", parameter.defaultFloat);
				json.Write("defaultInt", parameter.defaultInt);
				json.Write("defaultBool", parameter.defaultBool);
				json.EndObject();
			}

			json.EndArray();

			var layers = controller.layers;
			json.BeginArray("layers");
			for (var i = 0; i < layers.Length; i++)
			{
				WriteLayer(json, controller, layers, i, humanoid, session);
			}

			json.EndArray();
			json.EndObject();
		}

		private static void WriteLayer(
			ExportJsonWriter json,
			AnimatorController controller,
			AnimatorControllerLayer[] layers,
			int index,
			bool humanoid,
			ExportSession session)
		{
			var layer = layers[index];
			json.BeginObject();
			json.Write("name", layer.name);
			json.Write("weight", layer.defaultWeight);
			json.Write("blending", layer.blendingMode.ToString());
			json.Write("syncedLayerIndex", layer.syncedLayerIndex);
			json.Write("syncedLayerAffectsTiming", layer.syncedLayerAffectsTiming);
			json.Write("iKPass", layer.iKPass);
			json.Write("mask", layer.avatarMask != null ? AssetDatabase.GetAssetPath(layer.avatarMask) : null);

			var maskBones = session.ResolveMask(layer.avatarMask, humanoid, controller.name, layer.name);
			if (maskBones == null)
			{
				json.Write("maskBones", (string)null);
			}
			else
			{
				json.WriteStrings("maskBones", maskBones);
			}

			// A synced layer runs the state machine of the layer it follows, with its own motions and behaviours.
			var source = layer;
			var synced = layer.syncedLayerIndex >= 0;
			if (synced && layer.syncedLayerIndex < layers.Length)
			{
				source = layers[layer.syncedLayerIndex];
			}
			else if (synced)
			{
				session.Warnings.Add($"Controller '{controller.name}' layer '{layer.name}' follows layer {layer.syncedLayerIndex}, which does not exist.");
				synced = false;
			}

			if (source.stateMachine == null)
			{
				session.Warnings.Add($"Controller '{controller.name}' layer '{layer.name}' has no state machine.");
				json.Write("stateMachine", (string)null);
				json.EndObject();
				return;
			}

			var context = new LayerContext(controller.name, layer.name, source.stateMachine);
			if (synced)
			{
				context.MotionOf = state => layer.GetOverrideMotion(state);
				context.BehavioursOf = state => layer.GetOverrideBehaviours(state);
			}

			json.BeginObject("stateMachine");
			WriteStateMachineMembers(json, source.stateMachine, null, context, session);
			json.EndObject();
			json.EndObject();
		}

		private static void WriteStateMachineMembers(
			ExportJsonWriter json,
			AnimatorStateMachine machine,
			AnimatorStateMachine parent,
			LayerContext context,
			ExportSession session)
		{
			json.Write("name", machine.name);
			json.Write("path", context.PathOf(machine));
			json.Write("defaultState", machine.defaultState != null ? context.PathOf(machine.defaultState) : null);

			json.BeginArray("states");
			foreach (var child in machine.states)
			{
				if (child.state == null)
				{
					continue;
				}

				WriteState(json, child.state, context, session);
			}

			json.EndArray();

			json.BeginArray("stateMachines");
			foreach (var child in machine.stateMachines)
			{
				if (child.stateMachine == null)
				{
					continue;
				}

				json.BeginObject();
				WriteStateMachineMembers(json, child.stateMachine, machine, context, session);
				json.EndObject();
			}

			json.EndArray();

			json.BeginArray("anyStateTransitions");
			foreach (var transition in machine.anyStateTransitions)
			{
				WriteStateTransition(json, transition, context, session);
			}

			json.EndArray();

			json.BeginArray("entryTransitions");
			foreach (var transition in machine.entryTransitions)
			{
				WriteTransition(json, transition, context, session);
			}

			json.EndArray();

			// Exiting a sub-state machine takes the parent's transitions out of it, which Unity stores on the parent.
			json.BeginArray("exitTransitions");
			if (parent != null)
			{
				foreach (var transition in parent.GetStateMachineTransitions(machine))
				{
					WriteTransition(json, transition, context, session);
				}
			}

			json.EndArray();

			WriteBehaviours(json, machine.behaviours, context.PathOf(machine), session);
		}

		private static void WriteState(ExportJsonWriter json, AnimatorState state, LayerContext context, ExportSession session)
		{
			var path = context.PathOf(state);
			json.BeginObject();
			json.Write("name", state.name);
			json.Write("path", path);
			json.Write("speed", state.speed);
			json.Write("speedParameter", state.speedParameterActive ? state.speedParameter : null);
			json.Write("cycleOffset", state.cycleOffset);
			json.Write("cycleOffsetParameter", state.cycleOffsetParameterActive ? state.cycleOffsetParameter : null);
			json.Write("mirror", state.mirror);
			json.Write("mirrorParameter", state.mirrorParameterActive ? state.mirrorParameter : null);
			json.Write("timeParameter", state.timeParameterActive ? state.timeParameter : null);
			json.Write("writeDefaults", state.writeDefaultValues);
			json.Write("iKOnFeet", state.iKOnFeet);
			json.Write("tag", state.tag);
			WriteMotion(json, "motion", context.MotionOf(state), path, session, 0);

			json.BeginArray("transitions");
			foreach (var transition in state.transitions)
			{
				WriteStateTransition(json, transition, context, session);
			}

			json.EndArray();

			WriteBehaviours(json, context.BehavioursOf(state), path, session);
			json.EndObject();
		}

		private static void WriteMotion(ExportJsonWriter json, string name, Motion motion, string owner, ExportSession session, int depth)
		{
			if (motion == null)
			{
				json.Write(name, (string)null);
				return;
			}

			if (motion is AnimationClip clip)
			{
				json.BeginObject(name);
				json.Write("clip", session.AddClip(clip));
				json.EndObject();
				return;
			}

			if (motion is BlendTree tree && depth < 16)
			{
				json.BeginObject(name);
				json.BeginObject("blendTree");
				json.Write("name", tree.name);
				json.Write("type", tree.blendType.ToString());
				json.Write("parameter", tree.blendParameter);
				json.Write("parameterY", tree.blendParameterY);
				json.Write("minThreshold", tree.minThreshold);
				json.Write("maxThreshold", tree.maxThreshold);
				json.Write("useAutomaticThresholds", tree.useAutomaticThresholds);

				json.BeginArray("children");
				foreach (var child in tree.children)
				{
					json.BeginObject();
					json.Write("threshold", child.threshold);
					json.Write("position", child.position);
					json.Write("timeScale", child.timeScale);
					json.Write("cycleOffset", child.cycleOffset);
					json.Write("mirror", child.mirror);
					json.Write("directBlendParameter", child.directBlendParameter);
					if (child.motion == null)
					{
						session.Warnings.Add($"Blend tree '{tree.name}' in '{owner}' has a child without a motion.");
					}

					WriteMotion(json, "motion", child.motion, owner, session, depth + 1);
					json.EndObject();
				}

				json.EndArray();
				json.EndObject();
				json.EndObject();
				return;
			}

			session.Warnings.Add($"'{owner}' plays motion '{motion.name}', a {motion.GetType().Name}, which is not exported.");
			json.Write(name, (string)null);
		}

		private static void WriteStateTransition(
			ExportJsonWriter json,
			AnimatorStateTransition transition,
			LayerContext context,
			ExportSession session)
		{
			if (transition == null)
			{
				return;
			}

			json.BeginObject();
			WriteTransitionMembers(json, transition, context, session);
			json.Write("hasExitTime", transition.hasExitTime);
			json.Write("exitTime", transition.exitTime);
			json.Write("duration", transition.duration);
			json.Write("hasFixedDuration", transition.hasFixedDuration);
			json.Write("offset", transition.offset);
			json.Write("interruptionSource", transition.interruptionSource.ToString());
			json.Write("orderedInterruption", transition.orderedInterruption);
			json.Write("canTransitionToSelf", transition.canTransitionToSelf);
			json.EndObject();
		}

		/// <summary>Writes an entry or sub-state machine exit transition, which has a destination and conditions only.</summary>
		private static void WriteTransition(
			ExportJsonWriter json,
			AnimatorTransition transition,
			LayerContext context,
			ExportSession session)
		{
			if (transition == null)
			{
				return;
			}

			json.BeginObject();
			WriteTransitionMembers(json, transition, context, session);
			json.EndObject();
		}

		private static void WriteTransitionMembers(
			ExportJsonWriter json,
			AnimatorTransitionBase transition,
			LayerContext context,
			ExportSession session)
		{
			json.Write("name", transition.name);
			if (transition.isExit)
			{
				json.Write("destination", "exit");
				json.Write("destinationKind", "exit");
			}
			else if (transition.destinationState != null && context.Contains(transition.destinationState))
			{
				json.Write("destination", context.PathOf(transition.destinationState));
				json.Write("destinationKind", "state");
			}
			else if (transition.destinationStateMachine != null && context.Contains(transition.destinationStateMachine))
			{
				json.Write("destination", context.PathOf(transition.destinationStateMachine));
				json.Write("destinationKind", "stateMachine");
			}
			else
			{
				session.Warnings.Add($"Controller '{context.ControllerName}' layer '{context.LayerName}' has a transition without a destination in the layer.");
				json.Write("destination", (string)null);
				json.Write("destinationKind", "none");
			}

			json.BeginArray("conditions");
			foreach (var condition in transition.conditions)
			{
				json.BeginObject();
				json.Write("mode", condition.mode.ToString());
				json.Write("parameter", condition.parameter);
				json.Write("threshold", condition.threshold);
				json.EndObject();
			}

			json.EndArray();
			json.Write("mute", transition.mute);
			json.Write("solo", transition.solo);
		}

		private static void WriteBehaviours(
			ExportJsonWriter json,
			StateMachineBehaviour[] behaviours,
			string owner,
			ExportSession session)
		{
			json.BeginArray("behaviours");
			foreach (var behaviour in behaviours ?? Array.Empty<StateMachineBehaviour>())
			{
				if (behaviour == null)
				{
					session.Warnings.Add($"'{owner}' has a state machine behaviour whose script is missing.");
					continue;
				}

				json.BeginObject();
				json.Write("type", behaviour.GetType().FullName);
				SerializedFieldWriter.Write(json, "fields", behaviour, session.Warnings, session.References);
				json.EndObject();
			}

			json.EndArray();
			session.AddReferencedClips();
		}

		private static void WriteOverrideController(ExportJsonWriter json, AnimatorOverrideController controller, ExportSession session)
		{
			var root = GetBaseController(controller, new List<string>());
			json.BeginObject();
			json.Write("key", Key(controller));
			json.Write("name", controller.name);
			json.Write("path", AssetDatabase.GetAssetPath(controller));
			json.Write("baseController", root != null ? Key(root) : null);

			// Apply a chain of override controllers from the base outwards, so the outermost override wins.
			var chain = new List<AnimatorOverrideController>();
			for (var current = controller; current != null && chain.Count < 32; current = current.runtimeAnimatorController as AnimatorOverrideController)
			{
				chain.Add(current);
			}

			var overrides = new Dictionary<AnimationClip, AnimationClip>();
			var order = new List<AnimationClip>();
			for (var i = chain.Count - 1; i >= 0; i--)
			{
				var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>(chain[i].overridesCount);
				chain[i].GetOverrides(pairs);
				foreach (var pair in pairs)
				{
					if (pair.Key == null || pair.Value == null)
					{
						continue;
					}

					if (overrides.ContainsKey(pair.Key) == false)
					{
						order.Add(pair.Key);
					}

					overrides[pair.Key] = pair.Value;
				}
			}

			json.BeginArray("overrides");
			foreach (var original in order)
			{
				var replacement = overrides[original];
				if (replacement == original)
				{
					continue;
				}

				json.BeginObject();
				json.Write("original", session.AddClip(original));
				json.Write("override", session.AddClip(replacement));
				json.EndObject();
			}

			json.EndArray();
			json.EndObject();
		}

		private static void WriteClip(ExportJsonWriter json, AnimationClip clip)
		{
			json.BeginObject();
			json.Write("key", ExportKeys.ForClip(clip));
			json.Write("name", clip.name);
			json.Write("path", AssetDatabase.GetAssetPath(clip));
			json.Write("length", clip.length);
			json.Write("frameRate", clip.frameRate);
			json.Write("loop", clip.isLooping || AnimationUtility.GetAnimationClipSettings(clip).loopTime);
			json.Write("humanMotion", clip.isHumanMotion);
			json.EndObject();
		}

		/// <summary>The paths of a layer's states and state machines, and where its states' motions and behaviours come from.</summary>
		private sealed class LayerContext
		{
			private readonly Dictionary<AnimatorState, string> _statePaths = new Dictionary<AnimatorState, string>();
			private readonly Dictionary<AnimatorStateMachine, string> _machinePaths = new Dictionary<AnimatorStateMachine, string>();

			public LayerContext(string controllerName, string layerName, AnimatorStateMachine root)
			{
				ControllerName = controllerName;
				LayerName = layerName;
				MotionOf = state => state.motion;
				BehavioursOf = state => state.behaviours;
				AddPaths(root, layerName, 0);
			}

			public string ControllerName { get; }
			public string LayerName { get; }
			public Func<AnimatorState, Motion> MotionOf { get; set; }
			public Func<AnimatorState, StateMachineBehaviour[]> BehavioursOf { get; set; }

			public bool Contains(AnimatorState state)
			{
				return _statePaths.ContainsKey(state);
			}

			public bool Contains(AnimatorStateMachine machine)
			{
				return _machinePaths.ContainsKey(machine);
			}

			public string PathOf(AnimatorState state)
			{
				return _statePaths.TryGetValue(state, out var path) ? path : state.name;
			}

			public string PathOf(AnimatorStateMachine machine)
			{
				return _machinePaths.TryGetValue(machine, out var path) ? path : machine.name;
			}

			private void AddPaths(AnimatorStateMachine machine, string path, int depth)
			{
				if (machine == null || depth > 32 || _machinePaths.ContainsKey(machine))
				{
					return;
				}

				_machinePaths.Add(machine, path);
				foreach (var child in machine.states)
				{
					if (child.state != null && _statePaths.ContainsKey(child.state) == false)
					{
						_statePaths.Add(child.state, path + "." + child.state.name);
					}
				}

				foreach (var child in machine.stateMachines)
				{
					if (child.stateMachine != null)
					{
						AddPaths(child.stateMachine, path + "." + child.stateMachine.name, depth + 1);
					}
				}
			}
		}

		private sealed class ExportSession
		{
			private readonly ReferenceRig _rig;
			private readonly HashSet<AnimationClip> _clipSet = new HashSet<AnimationClip>();
			private readonly List<AnimationClip> _clips = new List<AnimationClip>();
			private readonly Dictionary<(AvatarMask, bool), List<string>> _masks = new Dictionary<(AvatarMask, bool), List<string>>();

			public ExportSession(ReferenceRig rig, List<string> warnings)
			{
				_rig = rig;
				Warnings = warnings;
			}

			public List<string> Warnings { get; }
			public List<Object> References { get; } = new List<Object>();
			public IReadOnlyList<AnimationClip> Clips => _clips;

			public string AddClip(AnimationClip clip)
			{
				if (_clipSet.Add(clip))
				{
					_clips.Add(clip);
				}

				return ExportKeys.ForClip(clip);
			}

			/// <summary>Clips a behaviour refers to are clips the game may play, so they are exported with the others.</summary>
			public void AddReferencedClips()
			{
				foreach (var reference in References)
				{
					if (reference is AnimationClip clip)
					{
						AddClip(clip);
					}
				}

				References.Clear();
			}

			public List<string> ResolveMask(AvatarMask mask, bool humanoid, string controllerName, string layerName)
			{
				if (mask == null)
				{
					return null;
				}

				if (_masks.TryGetValue((mask, humanoid), out var cached))
				{
					return cached;
				}

				List<string> bones;
				if (humanoid && _rig.IsHumanoid)
				{
					bones = _rig.ResolveHumanoidMask(mask);
				}
				else
				{
					if (humanoid)
					{
						Warnings.Add(
							$"Controller '{controllerName}' layer '{layerName}' is humanoid, but the reference rig has no humanoid avatar; " +
							$"mask '{mask.name}' was resolved by its transform paths.");
					}

					bones = ResolveTransformMask(mask);
				}

				if (bones != null && bones.Count == 0)
				{
					Warnings.Add($"Mask '{mask.name}' on controller '{controllerName}' layer '{layerName}' lets no bone through.");
				}

				_masks.Add((mask, humanoid), bones);

				return bones;
			}

			/// <summary>A generic mask's active transforms by name. A mask without transforms masks nothing.</summary>
			private static List<string> ResolveTransformMask(AvatarMask mask)
			{
				if (mask.transformCount == 0)
				{
					return null;
				}

				var bones = new List<string>();
				for (var i = 0; i < mask.transformCount; i++)
				{
					var path = mask.GetTransformPath(i);
					if (string.IsNullOrEmpty(path) || mask.GetTransformActive(i) == false)
					{
						continue;
					}

					var name = path.Substring(path.LastIndexOf('/') + 1);
					if (bones.Contains(name) == false)
					{
						bones.Add(name);
					}
				}

				return bones;
			}
		}

		/// <summary>
		/// The reference rig's skin bones, in hierarchy order, and which of them are humanoid bones. Humanoid avatar masks
		/// are resolved on it.
		/// </summary>
		private sealed class ReferenceRig
		{
			/// <summary>
			/// The humanoid bones each avatar mask body part covers. <c>Body</c> is the spine and chest; the hips are left to
			/// the layer below, like the legs. Root and the IK goals cover no bones.
			/// </summary>
			private static readonly (AvatarMaskBodyPart Part, HumanBodyBones[] Bones)[] BodyParts =
			{
				(AvatarMaskBodyPart.Body, new[] { HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest }),
				(AvatarMaskBodyPart.Head, new[] { HumanBodyBones.Neck, HumanBodyBones.Head, HumanBodyBones.LeftEye, HumanBodyBones.RightEye, HumanBodyBones.Jaw }),
				(AvatarMaskBodyPart.LeftLeg, new[] { HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot, HumanBodyBones.LeftToes }),
				(AvatarMaskBodyPart.RightLeg, new[] { HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot, HumanBodyBones.RightToes }),
				(AvatarMaskBodyPart.LeftArm, new[] { HumanBodyBones.LeftShoulder, HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand }),
				(AvatarMaskBodyPart.RightArm, new[] { HumanBodyBones.RightShoulder, HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand }),
				(AvatarMaskBodyPart.LeftFingers, Range(HumanBodyBones.LeftThumbProximal, HumanBodyBones.LeftLittleDistal)),
				(AvatarMaskBodyPart.RightFingers, Range(HumanBodyBones.RightThumbProximal, HumanBodyBones.RightLittleDistal))
			};

			private readonly Transform _root;
			private readonly List<Transform> _bones = new List<Transform>();
			private readonly Dictionary<HumanBodyBones, string> _humanBones = new Dictionary<HumanBodyBones, string>();

			public ReferenceRig(GameObject rig, List<string> warnings)
			{
				if (rig == null)
				{
					return;
				}

				var skinBones = new HashSet<Transform>();
				foreach (var renderer in rig.GetComponentsInChildren<SkinnedMeshRenderer>(true))
				{
					foreach (var bone in renderer.bones)
					{
						if (bone != null)
						{
							skinBones.Add(bone);
						}
					}

					if (renderer.rootBone != null)
					{
						skinBones.Add(renderer.rootBone);
					}
				}

				foreach (var transform in rig.GetComponentsInChildren<Transform>(true))
				{
					if (skinBones.Contains(transform))
					{
						_bones.Add(transform);
					}
				}

				foreach (var duplicate in _bones.GroupBy(bone => bone.name).Where(group => group.Count() > 1))
				{
					warnings.Add($"Reference rig '{rig.name}' has {duplicate.Count()} bones named '{duplicate.Key}'; avatar masks name them alike.");
				}

				var animator = rig.GetComponentInChildren<Animator>(true);
				if (animator == null || animator.avatar == null || animator.avatar.isHuman == false)
				{
					return;
				}

				_root = animator.transform;
				var boneNamesByHumanName = new Dictionary<string, string>(StringComparer.Ordinal);
				foreach (var human in animator.avatar.humanDescription.human)
				{
					if (string.IsNullOrEmpty(human.humanName) == false && boneNamesByHumanName.ContainsKey(human.humanName) == false)
					{
						boneNamesByHumanName.Add(human.humanName, human.boneName);
					}
				}

				var humanNames = HumanTrait.BoneName;
				for (var i = 0; i < humanNames.Length && i < (int)HumanBodyBones.LastBone; i++)
				{
					if (boneNamesByHumanName.TryGetValue(humanNames[i], out var boneName))
					{
						_humanBones[(HumanBodyBones)i] = boneName;
					}
				}
			}

			public bool IsHumanoid => _root != null && _humanBones.Count > 0;

			/// <summary>
			/// The skin bones a humanoid mask lets through: humanoid bones whose body part is active, and other bones that
			/// follow their nearest humanoid ancestor unless the mask lists them by path.
			/// </summary>
			public List<string> ResolveHumanoidMask(AvatarMask mask)
			{
				var humanBones = new HashSet<string>(_humanBones.Values, StringComparer.Ordinal);
				var active = new HashSet<string>(StringComparer.Ordinal);
				foreach (var (part, bones) in BodyParts)
				{
					if (mask.GetHumanoidBodyPartActive(part) == false)
					{
						continue;
					}

					foreach (var bone in bones)
					{
						if (_humanBones.TryGetValue(bone, out var name))
						{
							active.Add(name);
						}
					}
				}

				var listed = new Dictionary<string, bool>(StringComparer.Ordinal);
				for (var i = 0; i < mask.transformCount; i++)
				{
					listed[mask.GetTransformPath(i)] = mask.GetTransformActive(i);
				}

				var result = new List<string>();
				foreach (var bone in _bones)
				{
					bool include;
					if (humanBones.Contains(bone.name))
					{
						include = active.Contains(bone.name);
					}
					else if (listed.TryGetValue(AnimationUtility.CalculateTransformPath(bone, _root), out var listedActive))
					{
						include = listedActive;
					}
					else
					{
						include = IsNearestHumanAncestorActive(bone, humanBones, active);
					}

					if (include && result.Contains(bone.name) == false)
					{
						result.Add(bone.name);
					}
				}

				return result;
			}

			private bool IsNearestHumanAncestorActive(Transform bone, HashSet<string> humanBones, HashSet<string> active)
			{
				for (var parent = bone.parent; parent != null && parent != _root.parent; parent = parent.parent)
				{
					if (humanBones.Contains(parent.name))
					{
						return active.Contains(parent.name);
					}
				}

				return false;
			}

			private static HumanBodyBones[] Range(HumanBodyBones first, HumanBodyBones last)
			{
				var bones = new HumanBodyBones[last - first + 1];
				for (var i = 0; i < bones.Length; i++)
				{
					bones[i] = first + i;
				}

				return bones;
			}
		}
	}
}
