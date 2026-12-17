using System.Runtime.CompilerServices;
using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Animation;

public readonly record struct AnimationActionInput(int Kind, int Variant, int SequenceId, float NormalizedTime);
public readonly record struct AnimationActionHandles(AnimationParameterHandle Kind, AnimationParameterHandle Variant, AnimationParameterHandle Sequence, AnimationParameterHandle Time);
public sealed record AnimationParameterInfo(string Name, AnimationParameterType Type, float Default);
public readonly record struct AnimationParameterHandle(int Index, AnimationParameterType Type, Guid GraphId);
public readonly record struct AnimationCurveHandle(int Index, Guid GraphId);

/// <summary>
/// A state of one of a program's state machines, resolved once with <see cref="CompiledAnimationGraph.TryGetState"/> and
/// tested every frame with <see cref="AnimationGraphInstance.IsInState"/>.
/// </summary>
public readonly record struct AnimationStateHandle(int Machine, int State, Guid GraphId);
/// <summary>A clip marker that playback crossed in the last evaluation.</summary>
/// <param name="Name">The marker's name.</param>
/// <param name="NodeId">The clip node that played it.</param>
/// <param name="Sequence">The node's sequence parameter value, which tells repeated occurrences of an action apart.</param>
/// <param name="ClipTime">The marker's time in its clip, in seconds.</param>
/// <param name="Weight">
/// The clip's share of the output when the marker fired, from 0 to 1. A state that is fading in counts only the share it
/// has faded in, and the lighter of two blended clips its blend weight.
/// </param>
/// <param name="IntValue">The marker's integer payload.</param>
/// <param name="FloatValue">The marker's float payload.</param>
/// <param name="StringValue">The marker's string payload.</param>
public readonly record struct AnimationPresentationMarker(
	string Name,
	Guid NodeId,
	int Sequence,
	float ClipTime,
	float Weight,
	int IntValue,
	float FloatValue,
	string StringValue);
public readonly record struct AnimationContribution(Guid NodeId, string ClipSlot, float Weight, float NormalizedTime);
internal readonly record struct AnimationStateInspection(Guid NodeId, int State, float BlendRemaining, string Reason);

/// <summary>Immutable, shared rig-bound program. All mutable playback state belongs to an instance.</summary>
public sealed class CompiledAnimationGraph
{
	internal readonly AnimationNode[] Nodes;
	internal readonly int[][] Inputs;
	internal readonly int[] Parameters;
	internal readonly int[] TimeParameters;
	internal readonly int[] SequenceParameters;

	/// <summary>The Y parameter of each <see cref="AnimationNodeKind.Blend2D"/> node; -1 for other nodes.</summary>
	internal readonly int[] ParametersY;

	/// <summary>The transitions of each state machine node, bucketed by the state they leave; null for other nodes.</summary>
	internal readonly CompiledStateMachine?[] StateMachines;

	internal readonly BoundAnimationClip?[] Clips;
	internal readonly float[]?[] Masks;
	internal readonly float[] MinimumMaskWeights;

	/// <summary>
	/// Per masked blend node, how much of its overlay's root motion it takes: the mask's weight on the root-motion bone,
	/// the hips of a humanoid evaluation skeleton or else its first bone. Zero for other nodes.
	/// </summary>
	internal readonly float[] RootMotionMaskWeights;
	internal readonly int[] RemapCurves;

	/// <summary>
	/// Per blend and masked blend node, the <see cref="AnimationCurveBlendMode"/> of each value slot (property tracks, then
	/// curves); null where every value blends by weight, the fast path.
	/// </summary>
	internal readonly AnimationCurveBlendMode[]?[] ValueBlendModes;

	/// <summary>Whether any clip the program plays has markers, so evaluation can skip weighing them when none does.</summary>
	internal readonly bool HasMarkers;
	internal readonly AnimationParameter[] ParameterDefinitions;
	internal readonly int Output;
	internal readonly string[] CurveNames;
	internal readonly AnimationBinding[] TransformBindings;
	internal readonly AnimationBinding[] PropertyBindings;
	internal readonly Dictionary<string, int> ParameterIndices;
	internal readonly Dictionary<string, int> CurveIndices;

	public Guid Id { get; } = Guid.NewGuid();

	/// <summary>The skeleton the program poses: the animator's. <see cref="AnimationGraphInstance.Output"/> is a pose of it.</summary>
	public Skeleton Skeleton { get; }

	/// <summary>
	/// The skeleton clips and masks are sampled and blended on: the clip set's skeleton when <see cref="Retarget"/> is set,
	/// otherwise <see cref="Skeleton"/>.
	/// </summary>
	internal Skeleton EvaluationSkeleton { get; }

	/// <summary>
	/// Transfers each evaluated pose from the clip set's humanoid skeleton to <see cref="Skeleton"/>, once per
	/// evaluation; null when the clips were made for <see cref="Skeleton"/> itself.
	/// </summary>
	internal HumanoidRetarget? Retarget { get; }

	/// <summary>
	/// What root motion recorded on the clips' skeleton, such as the <c>RootMotion.VelocityX</c>, <c>VelocityY</c> and
	/// <c>VelocityZ</c> curves, is multiplied by to move this program's skeleton: when retargeting, the target skeleton's
	/// size relative to the clips' skeleton, as the ratio of their hips heights in their reference poses, otherwise 1.
	/// Curves are passed through unscaled.
	/// </summary>
	public float RootMotionScale => Retarget?.RootMotionScale ?? 1;

	/// <summary>Whether any clip the program plays has root-motion curves (<see cref="RootMotionCurves"/>).</summary>
	public bool HasRootMotion { get; }

	public int NodeCount => Nodes.Length;
	public IReadOnlyList<AnimationParameterInfo> ParameterSchema { get; }
	public IReadOnlyList<AnimationBinding> AnimatedTransforms => Array.AsReadOnly(TransformBindings);
	internal IReadOnlyList<AnimationBinding> AnimatedProperties => Array.AsReadOnly(PropertyBindings);
	public IReadOnlyList<string> Curves => Array.AsReadOnly(CurveNames);

	internal CompiledAnimationGraph(AnimationGraph graph, Skeleton skeleton, AnimationSet? set, Func<Guid, Type, object?> resolve)
	{
		Skeleton = skeleton;
		if (graph.Version != AnimationGraph.CurrentVersion ||
		    (set is not null && set.Version != AnimationSet.CurrentVersion))
		{
			throw new InvalidOperationException("Unsupported animation asset version.");
		}

		EvaluationSkeleton = ResolveEvaluationSkeleton(skeleton, set, resolve, out var retarget);
		Retarget = retarget;

		// Copy authoring data once so live edits cannot mutate a program already in use.
		var copy = JsonSerializer.Deserialize(
			JsonSerializer.SerializeToUtf8Bytes(graph, EngineJsonContext.Default.AnimationGraph),
			EngineJsonContext.Default.AnimationGraph)!;
		if (copy.Nodes is null || copy.Parameters is null)
		{
			throw new InvalidOperationException("Graph nodes and parameters must be arrays.");
		}

		foreach (var node in copy.Nodes)
		{
			if (node is null ||
				node.Inputs is null ||
				node.Transitions is null ||
				node.Thresholds is null ||
				node.CurveBlendOverrides is null ||
				node.CurveBlendOverrides.Any(curveOverride => curveOverride is null || Enum.IsDefined(curveOverride.Mode) == false) ||
				Enum.IsDefined(node.Kind) == false ||
				Enum.IsDefined(node.SyncRate) == false ||
				Enum.IsDefined(node.CurveBlend) == false)
			{
				throw new InvalidOperationException("Graph contains a malformed node.");
			}
		}

		Nodes = copy.Nodes.ToArray();
		ParameterDefinitions = copy.Parameters.ToArray();
		ParameterSchema = Array.AsReadOnly(ParameterDefinitions.Select(p => new AnimationParameterInfo(p.Name, p.Type, p.Default)).ToArray());
		ParameterIndices = new(StringComparer.Ordinal);
		for (var i = 0; i < ParameterDefinitions.Length; i++)
		{
			var definition = ParameterDefinitions[i];
			if (definition is null ||
				Enum.IsDefined(definition.Type) == false ||
				string.IsNullOrWhiteSpace(definition.Name) ||
				float.IsFinite(definition.Default) == false ||
				ParameterIndices.TryAdd(definition.Name, i) == false)
			{
				throw new InvalidOperationException($"Invalid or duplicate parameter '{definition?.Name}'.");
			}

			if (definition.Type != AnimationParameterType.Float && definition.Default != MathF.Truncate(definition.Default))
			{
				throw new InvalidOperationException($"Parameter '{definition.Name}' requires an integer default.");
			}

			if (definition.Type == AnimationParameterType.Bool && definition.Default is not (0 or 1))
			{
				throw new InvalidOperationException($"Parameter '{definition.Name}' requires a boolean default.");
			}

			if (definition.Type == AnimationParameterType.Trigger && definition.Default != 0)
			{
				throw new InvalidOperationException($"Trigger '{definition.Name}' must start unset.");
			}
		}

		var indices = new Dictionary<Guid, int>();
		for (var i = 0; i < Nodes.Length; i++)
		{
			if (Nodes[i].Id == Guid.Empty || indices.TryAdd(Nodes[i].Id, i) == false)
			{
				throw new InvalidOperationException("Node IDs must be unique and nonempty.");
			}
		}

		if (indices.TryGetValue(copy.Output, out Output) == false || Nodes[Output].Kind != AnimationNodeKind.Output)
		{
			throw new InvalidOperationException("Graph requires an Output node.");
		}

		Inputs = new int[Nodes.Length][];
		Parameters = new int[Nodes.Length];
		TimeParameters = new int[Nodes.Length];
		SequenceParameters = new int[Nodes.Length];
		ParametersY = new int[Nodes.Length];
		StateMachines = new CompiledStateMachine?[Nodes.Length];
		Clips = new BoundAnimationClip?[Nodes.Length];
		Masks = new float[]?[Nodes.Length];
		MinimumMaskWeights = new float[Nodes.Length];
		RootMotionMaskWeights = new float[Nodes.Length];
		RemapCurves = new int[Nodes.Length];
		ValueBlendModes = new AnimationCurveBlendMode[]?[Nodes.Length];

		var curveNames = new List<string>();
		var transforms = new List<AnimationBinding>();
		var properties = new List<AnimationBinding>();
		CurveIndices = new(StringComparer.Ordinal);
		for (var i = 0; i < Nodes.Length; i++)
		{
			var node = Nodes[i];
			Inputs[i] = node.Inputs
				.Select(id => indices.TryGetValue(id, out var input)
					? input
					: throw new InvalidOperationException($"Node '{node.Name}' has a missing input {id}."))
				.ToArray();
			Parameters[i] = FindParameter(node.Parameter);
			TimeParameters[i] = FindParameter(node.TimeParameter);
			SequenceParameters[i] = FindParameter(node.SequenceParameter);
			ParametersY[i] = node.Kind == AnimationNodeKind.Blend2D ? FindParameter(node.ParameterY, true) : -1;
			if (node.Transitions.Any(t => t is null || t.Conditions is null || t.Conditions.Any(c => c is null || Enum.IsDefined(c.Comparison) == false)))
			{
				throw new InvalidOperationException($"Malformed transition in '{node.Name}'.");
			}

			var transitions = node.Transitions
				.Select(CompileTransition)
				.ToArray();
			ValidateNode(i);
			if (node.Kind == AnimationNodeKind.StateMachine)
			{
				StateMachines[i] = new CompiledStateMachine(node.Transitions, transitions, Inputs[i].Length);
			}

			if (node.Kind == AnimationNodeKind.Clip)
			{
				if (set is null ||
					set.Clips.TryGetValue(node.ClipSlot, out var entry) == false ||
					entry is null)
				{
					throw new InvalidOperationException($"Missing clip slot '{node.ClipSlot}'.");
				}

				var clip = resolve(entry.Clip.NodeId, typeof(AnimationClip)) as AnimationClip
					?? throw new InvalidOperationException($"Unresolved clip '{node.ClipSlot}'.");
				Clips[i] = new BoundAnimationClip(clip, entry.PlaybackSpeed, EvaluationSkeleton, transforms, properties, curveNames);
				if (Clips[i]!.RootMotion is not null)
				{
					HasRootMotion = true;
				}

				if (Clips[i]!.Markers.Length > 0)
				{
					HasMarkers = true;
				}
			}

			if (node.Kind == AnimationNodeKind.MaskedBlend)
			{
				var mask = resolve(node.Mask.NodeId, typeof(BoneMask)) as BoneMask
					?? throw new InvalidOperationException($"Missing mask for '{node.Name}'.");
				var maskSkeleton = ResolveMaskSkeleton(node, mask, resolve);
				Masks[i] = mask.Compile(EvaluationSkeleton, maskSkeleton);
				MinimumMaskWeights[i] = Masks[i]!.Length == 0 ? 1 : Masks[i]!.Min();
				RootMotionMaskWeights[i] = GetRootMotionMaskWeight(Masks[i]!, EvaluationSkeleton);
			}

			if (node.Kind == AnimationNodeKind.CurveRemap && curveNames.Contains(node.Curve, StringComparer.Ordinal) == false)
			{
				curveNames.Add(node.Curve);
			}
		}

		CurveNames = curveNames.ToArray();
		TransformBindings = transforms.ToArray();
		PropertyBindings = properties.ToArray();
		for (var i = 0; i < CurveNames.Length; i++)
		{
			CurveIndices.Add(CurveNames[i], i);
		}

		for (var i = 0; i < Nodes.Length; i++)
		{
			RemapCurves[i] = Nodes[i].Kind == AnimationNodeKind.CurveRemap ? CurveIndices[Nodes[i].Curve] : -1;
			ValueBlendModes[i] = CompileValueBlendModes(Nodes[i]);
		}

		var marks = new byte[Nodes.Length];

		void Visit(int index)
		{
			if (marks[index] == 1)
			{
				throw new InvalidOperationException($"Pose cycle at '{Nodes[index].Name}'.");
			}

			if (marks[index] == 2)
			{
				return;
			}

			marks[index] = 1;
			foreach (var input in Inputs[index])
			{
				Visit(input);
			}

			marks[index] = 2;
		}

		for (var i = 0; i < Nodes.Length; i++)
		{
			Visit(i);
		}

		var syncOwners = new Dictionary<int, int>();
		for (var i = 0; i < Nodes.Length; i++)
		{
			if (Nodes[i].Kind is not (AnimationNodeKind.Locomotion1D or AnimationNodeKind.Blend2D))
			{
				continue;
			}

			// A 2D blend's phase is always a blended length, which lets a clip that doesn't loop hold its last pose.
			var matchSpeed = Nodes[i].Kind == AnimationNodeKind.Locomotion1D && Nodes[i].SyncRate == AnimationSyncRate.MatchSpeed;
			foreach (var input in Inputs[i])
			{
				if (Nodes[input].Kind != AnimationNodeKind.Clip || TimeParameters[input] >= 0)
				{
					throw new InvalidOperationException("Locomotion and 2D blend inputs must be internally timed clip players.");
				}

				// Only a speed-matched phase needs looping clips; a blended-length phase lets one hold its last pose.
				if (matchSpeed && Nodes[input].Loop == false)
				{
					throw new InvalidOperationException("Speed-matched locomotion inputs must loop.");
				}

				if (syncOwners.TryAdd(input, i) == false)
				{
					throw new InvalidOperationException("A clip player may belong to only one locomotion synchronization group.");
				}
			}
		}

	}

	/// <summary>
	/// The mode of each value slot of a blend node: property tracks always blend by weight, and curves by the node's
	/// <see cref="AnimationNode.CurveBlend"/> or their override. Overrides may name curves no clip of this program has,
	/// since a graph is shared by clip sets with different curves.
	/// </summary>
	private AnimationCurveBlendMode[]? CompileValueBlendModes(AnimationNode node)
	{
		if (node.Kind is not (AnimationNodeKind.Blend or AnimationNodeKind.MaskedBlend))
		{
			return null;
		}

		var modes = new AnimationCurveBlendMode[PropertyBindings.Length + CurveNames.Length];
		var any = false;
		for (var i = 0; i < CurveNames.Length; i++)
		{
			var mode = node.CurveBlend;
			foreach (var curveOverride in node.CurveBlendOverrides)
			{
				if (string.Equals(curveOverride.Curve, CurveNames[i], StringComparison.Ordinal))
				{
					mode = curveOverride.Mode;
				}
			}

			modes[PropertyBindings.Length + i] = mode;
			any |= mode != AnimationCurveBlendMode.BlendByWeight;
		}

		return any ? modes : null;
	}

	/// <summary>
	/// The skeleton clips are evaluated on. That is the animator's own skeleton unless the clip set names another one;
	/// then both must be humanoid, and the evaluated pose is retargeted onto the animator's skeleton.
	/// </summary>
	private static Skeleton ResolveEvaluationSkeleton(
		Skeleton skeleton,
		AnimationSet? set,
		Func<Guid, Type, object?> resolve,
		out HumanoidRetarget? retarget)
	{
		retarget = null;
		if (set is null || set.Skeleton.IsValid == false)
		{
			return skeleton;
		}

		if (resolve(set.Skeleton.NodeId, typeof(Skeleton)) is not Skeleton setSkeleton)
		{
			throw new InvalidOperationException($"Clip set targets skeleton {set.Skeleton.NodeId}, which is not available.");
		}

		if (ReferenceEquals(setSkeleton, skeleton))
		{
			return skeleton;
		}

		if (HumanoidRetarget.CanRetarget(setSkeleton, skeleton, out var reason) == false)
		{
			throw new InvalidOperationException($"Clip set targets a different skeleton. {reason}");
		}

		retarget = HumanoidRetarget.Get(setSkeleton, skeleton);

		return setSkeleton;
	}

	/// <summary>
	/// The skeleton a mask names bones of, or null for a mask bound to none, which matches by name. A mask for another
	/// skeleton than the one the graph evaluates on maps through humanoid roles, so both must be humanoid.
	/// </summary>
	private Skeleton? ResolveMaskSkeleton(AnimationNode node, BoneMask mask, Func<Guid, Type, object?> resolve)
	{
		if (mask.Skeleton.IsValid == false)
		{
			return null;
		}

		if (resolve(mask.Skeleton.NodeId, typeof(Skeleton)) is not Skeleton maskSkeleton)
		{
			throw new InvalidOperationException($"Mask '{node.Name}' targets skeleton {mask.Skeleton.NodeId}, which is not available.");
		}

		if (ReferenceEquals(maskSkeleton, EvaluationSkeleton) == false &&
		    HumanoidRetarget.CanRetarget(maskSkeleton, EvaluationSkeleton, out var reason) == false)
		{
			throw new InvalidOperationException($"Mask '{node.Name}' targets another skeleton. {reason}");
		}

		return maskSkeleton;
	}

	private CompiledAnimationTransition CompileTransition(AnimationTransition transition)
	{
		var conditions = new CompiledAnimationCondition[transition.Conditions.Count];
		var triggers = new List<int>();
		for (var i = 0; i < conditions.Length; i++)
		{
			var condition = transition.Conditions[i];
			var parameter = FindParameter(condition.Parameter, true);
			conditions[i] = new CompiledAnimationCondition(parameter, condition.Comparison, condition.Value);
			if (ParameterDefinitions[parameter].Type == AnimationParameterType.Trigger && triggers.Contains(parameter) == false)
			{
				triggers.Add(parameter);
			}
		}

		var reason = transition.Conditions.Count > 0 ? transition.Conditions[0].Parameter : "Clip progress";

		return new CompiledAnimationTransition(
			transition.To,
			transition.Duration,
			transition.ExitTime,
			conditions,
			triggers.ToArray(),
			reason);
	}

	private void ValidateBlend2D(int index)
	{
		var node = Nodes[index];
		if (Parameters[index] < 0 ||
			ParameterDefinitions[Parameters[index]].Type != AnimationParameterType.Float ||
			ParameterDefinitions[ParametersY[index]].Type != AnimationParameterType.Float)
		{
			throw new InvalidOperationException($"2D blend '{node.Name}' requires two float parameters.");
		}

		for (var i = 0; i < node.Positions.Count; i++)
		{
			var position = node.Positions[i];
			if (position is null || float.IsFinite(position.X) == false || float.IsFinite(position.Y) == false)
			{
				throw new InvalidOperationException($"2D blend '{node.Name}' has an invalid position.");
			}

			for (var j = 0; j < i; j++)
			{
				if (node.Positions[j].X == position.X && node.Positions[j].Y == position.Y)
				{
					throw new InvalidOperationException($"2D blend '{node.Name}' places two inputs at the same position.");
				}
			}
		}
	}

	private int FindParameter(string name, bool required = false)
	{
		if (string.IsNullOrEmpty(name) && required == false)
		{
			return -1;
		}

		return ParameterIndices.TryGetValue(name, out var index)
			? index
			: throw new InvalidOperationException($"Missing parameter '{name}'.");
	}

	private void ValidateNode(int index)
	{
		var node = Nodes[index];
		var count = Inputs[index].Length;
		var valid = node.Kind switch
		{
			AnimationNodeKind.BindPose or AnimationNodeKind.Clip => count == 0,
			AnimationNodeKind.Blend or AnimationNodeKind.MaskedBlend => count == 2,
			AnimationNodeKind.Output or AnimationNodeKind.CurveRemap => count == 1,
			AnimationNodeKind.Select or AnimationNodeKind.StateMachine => count > 0,
			AnimationNodeKind.Locomotion1D => count > 1 && node.Thresholds.Count == count,
			AnimationNodeKind.Blend2D => count > 1 && node.Positions.Count == count,
			_ => false
		};

		if (valid == false)
		{
			throw new InvalidOperationException($"Invalid inputs for {node.Kind} '{node.Name}'.");
		}

		if (float.IsFinite(node.Speed) == false || float.IsFinite(node.Value) == false || float.IsFinite(node.StartTime) == false)
		{
			throw new InvalidOperationException($"Invalid playback or value for '{node.Name}'.");
		}

		if (Parameters[index] >= 0 && ParameterDefinitions[Parameters[index]].Type == AnimationParameterType.Trigger)
		{
			throw new InvalidOperationException($"'{node.Name}' reads trigger '{node.Parameter}'; triggers can only be tested by transition conditions.");
		}

		if (node.Kind == AnimationNodeKind.Select && (Parameters[index] < 0 || ParameterDefinitions[Parameters[index]].Type == AnimationParameterType.Float))
		{
			throw new InvalidOperationException("Select requires an integer or boolean parameter.");
		}

		if (TimeParameters[index] >= 0 && ParameterDefinitions[TimeParameters[index]].Type != AnimationParameterType.Float)
		{
			throw new InvalidOperationException("External clip time requires a float parameter.");
		}

		if (SequenceParameters[index] >= 0 && ParameterDefinitions[SequenceParameters[index]].Type != AnimationParameterType.Integer)
		{
			throw new InvalidOperationException("Sequence ID requires an integer parameter.");
		}

		if (node.Kind == AnimationNodeKind.Locomotion1D)
		{
			for (var i = 0; i < node.Thresholds.Count; i++)
			{
				if (float.IsFinite(node.Thresholds[i]) == false || (i > 0 && node.Thresholds[i] <= node.Thresholds[i - 1]))
				{
					throw new InvalidOperationException("Locomotion thresholds must be finite and strictly increasing.");
				}

				// Speed-matched thresholds are movement speeds, which divide the parameter.
				if (node.SyncRate == AnimationSyncRate.MatchSpeed && node.Thresholds[i] < 0)
				{
					throw new InvalidOperationException("Speed-matched locomotion thresholds must be nonnegative.");
				}
			}
		}

		if (node.Kind == AnimationNodeKind.Blend2D)
		{
			ValidateBlend2D(index);
		}

		foreach (var transition in node.Transitions)
		{
			if (transition.From < -1 ||
				transition.From >= count ||
				transition.To < 0 ||
				transition.To >= count ||
				float.IsFinite(transition.Duration) == false ||
				transition.Duration < 0 ||
				float.IsFinite(transition.ExitTime) == false)
			{
				throw new InvalidOperationException($"Invalid transition in '{node.Name}'.");
			}

			foreach (var condition in transition.Conditions)
			{
				if (float.IsFinite(condition.Value) == false)
				{
					throw new InvalidOperationException("Condition values must be finite.");
				}
			}
		}

		if (float.IsFinite(node.CurveScale) == false ||
			float.IsFinite(node.CurveOffset) == false ||
			(node.Kind == AnimationNodeKind.CurveRemap && string.IsNullOrWhiteSpace(node.Curve)))
		{
			throw new InvalidOperationException("Invalid curve remap.");
		}
	}

	public AnimationParameterHandle GetParameter(string name, AnimationParameterType type)
	{
		var index = FindParameter(name, true);
		if (ParameterDefinitions[index].Type != type)
		{
			throw new InvalidOperationException($"Wrong type for '{name}'.");
		}

		return new(index, type, Id);
	}

	public AnimationCurveHandle GetCurve(string name) =>
		new(CurveIndices.TryGetValue(name, out var index) ? index : throw new InvalidOperationException($"Unknown curve '{name}'."), Id);

	/// <summary>Resolves a curve some clip of the program has; false when none has it, such as <see cref="RootMotionCurves.Enabled"/> on a rig without attacks.</summary>
	public bool TryGetCurve(string name, out AnimationCurveHandle handle)
	{
		if (CurveIndices.TryGetValue(name, out var index) == false)
		{
			handle = default;
			return false;
		}

		handle = new(index, Id);
		return true;
	}

	/// <summary>
	/// Resolves the state named <paramref name="state"/> of the state machine named <paramref name="stateMachine"/>, such
	/// as a Unity layer's "Base Layer" and its "Jump". When names repeat, the first machine and the first state with the
	/// name win. False when the program has no such state.
	/// </summary>
	public bool TryGetState(string stateMachine, string state, out AnimationStateHandle handle)
	{
		ArgumentNullException.ThrowIfNull(stateMachine);
		ArgumentNullException.ThrowIfNull(state);

		for (var machine = 0; machine < Nodes.Length; machine++)
		{
			if (Nodes[machine].Kind != AnimationNodeKind.StateMachine || Nodes[machine].Name != stateMachine)
			{
				continue;
			}

			var inputs = Inputs[machine];
			for (var i = 0; i < inputs.Length; i++)
			{
				if (Nodes[inputs[i]].Name == state)
				{
					handle = new(machine, i, Id);
					return true;
				}
			}
		}

		handle = default;
		return false;
	}

	/// <summary>The mask's weight on the bone root motion belongs to: a humanoid's hips, or else the skeleton's first bone.</summary>
	private static float GetRootMotionMaskWeight(float[] mask, Skeleton skeleton)
	{
		if (mask.Length == 0)
		{
			return 1;
		}

		var bone = skeleton.Humanoid?.GetBoneIndex(HumanoidBone.Hips) ?? -1;
		if (bone < 0 || bone >= mask.Length)
		{
			bone = 0;
		}

		return mask[bone];
	}

	public AnimationGraphInstance CreateInstance() => new(this);
}

/// <summary>A transition condition with its parameter resolved to an index.</summary>
internal readonly record struct CompiledAnimationCondition(int Parameter, AnimationComparison Comparison, float Value);

/// <summary>A state machine transition resolved against the program's parameters.</summary>
internal sealed class CompiledAnimationTransition
{
	internal readonly int To;
	internal readonly float Duration;
	internal readonly float ExitTime;
	internal readonly CompiledAnimationCondition[] Conditions;

	/// <summary>The trigger parameters the conditions test, each once. Firing the transition consumes them.</summary>
	internal readonly int[] Triggers;

	/// <summary>What the state inspection reports as the reason for the change.</summary>
	internal readonly string Reason;

	internal CompiledAnimationTransition(
		int to,
		float duration,
		float exitTime,
		CompiledAnimationCondition[] conditions,
		int[] triggers,
		string reason)
	{
		To = to;
		Duration = duration;
		ExitTime = exitTime;
		Conditions = conditions;
		Triggers = triggers;
		Reason = reason;
	}
}

/// <summary>
/// A state machine's transitions bucketed by the state they can leave, so evaluation only tests the current state's
/// candidates. A flattened Unity layer can have hundreds of transitions and dozens of states.
/// </summary>
internal sealed class CompiledStateMachine
{
	/// <summary>
	/// For each state, its own transitions and the any-state transitions, without those into the state itself, in
	/// authored order, so the first match still wins as it does over the authored list.
	/// </summary>
	internal readonly CompiledAnimationTransition[][] Leaving;

	/// <param name="authored">The node's transitions, already validated against <paramref name="stateCount"/>.</param>
	/// <param name="compiled">The compiled form of each authored transition, at the same index.</param>
	internal CompiledStateMachine(IReadOnlyList<AnimationTransition> authored, CompiledAnimationTransition[] compiled, int stateCount)
	{
		var buckets = new List<CompiledAnimationTransition>[stateCount];
		for (var state = 0; state < stateCount; state++)
		{
			buckets[state] = [];
		}

		for (var i = 0; i < authored.Count; i++)
		{
			var transition = authored[i];
			if (transition.From >= 0)
			{
				if (transition.To != transition.From)
				{
					buckets[transition.From].Add(compiled[i]);
				}

				continue;
			}

			for (var state = 0; state < stateCount; state++)
			{
				if (transition.To != state)
				{
					buckets[state].Add(compiled[i]);
				}
			}
		}

		Leaving = new CompiledAnimationTransition[stateCount][];
		for (var state = 0; state < stateCount; state++)
		{
			Leaving[state] = buckets[state].ToArray();
		}
	}
}

internal sealed class BoundAnimationClip
{
	internal readonly AnimationClip Clip;
	internal readonly float PlaybackSpeed;
	internal readonly int[] BoneSlots;
	internal readonly int[] TransformSlots;
	internal readonly int[] PropertySlots;
	internal readonly int[] CurveSlots;
	internal readonly FloatCurve[] Curves;
	internal readonly Vector3?[] ConstantPositions;
	internal readonly Vector3?[] ConstantScales;
	internal readonly float[]? SharedTransformTimes;
	internal readonly AnimationMarker[] Markers;

	/// <summary>The clip's root-motion curves, ready to integrate; null when it has none.</summary>
	internal readonly RootMotionTrack? RootMotion;

	private static Vector3? ConstantValue(Vector3Curve curve)
	{
		// Empty channels retain instance-captured defaults. Cubic curves may move even
		// with equal endpoint values, so leave their tangent evaluation untouched.
		if (curve.Values.Length == 0 || curve.Interpolation == CurveInterpolation.CubicHermite)
		{
			return null;
		}

		var value = curve.Values[0];
		foreach (var key in curve.Values)
		{
			if (key != value)
			{
				return null;
			}
		}

		return value;
	}

	internal BoundAnimationClip(
		AnimationClip clip,
		float playbackSpeed,
		Skeleton skeleton,
		List<AnimationBinding> transforms,
		List<AnimationBinding> properties,
		List<string> curveNames)
	{
		Clip = clip;
		if (float.IsFinite(playbackSpeed) == false || playbackSpeed < 0)
		{
			throw new InvalidOperationException("Clip playback speed must be finite and nonnegative.");
		}

		PlaybackSpeed = playbackSpeed;
		if (clip.TransformTracks.Select(t => t.Binding).Distinct().Count() != clip.TransformTracks.Length ||
			clip.PropertyTracks.Select(t => t.Binding).Distinct().Count() != clip.PropertyTracks.Length)
		{
			throw new InvalidOperationException($"Clip '{clip.Name}' contains duplicate output bindings.");
		}

		BoneSlots = new int[clip.TransformTracks.Length];
		TransformSlots = new int[BoneSlots.Length];
		ConstantPositions = new Vector3?[BoneSlots.Length];
		ConstantScales = new Vector3?[BoneSlots.Length];
		SharedTransformTimes = FindSharedTransformTimes(clip.TransformTracks);
		Array.Fill(BoneSlots, -1);
		Array.Fill(TransformSlots, -1);

		var matches = 0;
		for (var i = 0; i < BoneSlots.Length; i++)
		{
			var track = clip.TransformTracks[i];
			ConstantPositions[i] = ConstantValue(track.Position);
			ConstantScales[i] = ConstantValue(track.Scale);
			if (track.IsBoneTrack)
			{
				if (skeleton.TryGetBoneIndex(track.Binding.Path, out BoneSlots[i]) == false)
				{
					throw new InvalidOperationException($"Clip bone '{track.Binding.Path}' is absent from '{skeleton.Name}'.");
				}

				matches++;
			}
			else
			{
				TransformSlots[i] = Slot(transforms, track.Binding);
			}
		}

		if (matches > 0 && clip.SourceBindPoseLocal.Length > 0 && clip.SourceSkeletonName == skeleton.Name && clip.SourceBindPoseLocal.Length != skeleton.BoneCount)
		{
			throw new InvalidOperationException("Clip source rig differs from the destination rig.");
		}

		PropertySlots = clip.PropertyTracks.Select(track => Slot(properties, track.Binding)).ToArray();
		new AnimationClipMetadata
		{
			Curves = clip.Curves.ToList(),
			Markers = clip.Markers.ToList()
		}.Validate(clip.Duration);

		Curves = clip.Curves.Select(curve => curve.Compile()).ToArray();
		CurveSlots = clip.Curves.Select(curve => Slot(curveNames, curve.Name)).ToArray();
		Markers = clip.Markers.OrderBy(marker => marker.Time).Select(marker => marker.Clone()).ToArray();
		RootMotion = RootMotionTrack.Create(clip);
	}

	private static float[]? FindSharedTransformTimes(TransformTrack[] tracks)
	{
		if (tracks.Length == 0) return null;

		var times = tracks[0].Rotation.Times;
		if (times.Length == 0) return null;

		foreach (var track in tracks)
		{
			if (track.Position.Times.AsSpan().SequenceEqual(times) == false ||
				track.Rotation.Times.AsSpan().SequenceEqual(times) == false ||
				track.Scale.Times.AsSpan().SequenceEqual(times) == false)
			{
				return null;
			}
		}

		return times;
	}

	private static int Slot<T>(List<T> slots, T binding)
	{
		var index = slots.IndexOf(binding);
		if (index >= 0)
		{
			return index;
		}

		slots.Add(binding);
		return slots.Count - 1;
	}
}

public static class AnimationGraphCompiler
{
	private static readonly ConditionalWeakTable<AnimationGraph, Dictionary<(Skeleton, AnimationSet?), CompiledAnimationGraph>> Cache = new();

	public static CompiledAnimationGraph Compile(AnimationGraph graph, Skeleton skeleton, AnimationSet? set, Func<Guid, Type, object?> resolve) =>
		new(graph, skeleton, set, resolve);

	public static CompiledAnimationGraph GetOrCompile(AnimationGraph graph, Skeleton skeleton, AnimationSet? set, Func<Guid, Type, object?> resolve)
	{
		var programs = Cache.GetOrCreateValue(graph);
		lock (programs)
		{
			if (programs.TryGetValue((skeleton, set), out var program) == false)
			{
				program = Compile(graph, skeleton, set, resolve);
				programs.Add((skeleton, set), program);
			}

			return program;
		}
	}
}
