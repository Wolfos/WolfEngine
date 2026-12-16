using System.Numerics;

namespace WolfEngine.Animation;

/// <summary>Per-character clocks and reusable buffers. Evaluation does not allocate after initialization.</summary>
public sealed class AnimationGraphInstance
{
	private readonly CompiledAnimationGraph _graph;
	private readonly float[] _parameters;
	private readonly int[] _integers;
	private readonly Pose[] _poses;
	private readonly Pose[] _transitionPoses;
	private readonly Pose _defaults;

	/// <summary>The graph's output retargeted onto the animator's skeleton; null without retargeting.</summary>
	private readonly Pose? _retargeted;

	private readonly HumanoidRetargetScratch? _retargetScratch;
	private readonly float[] _times;
	private readonly float[] _previousTimes;
	private readonly float[] _weights;

	/// <summary>Each node's share of the root motion: <see cref="_weights"/>, less what transitions and masks hold back.</summary>
	private readonly float[] _rootMotionWeights;

	/// <summary>Each node's share of the output for its markers: <see cref="_weights"/>, less what transitions hold back.</summary>
	private readonly float[] _markerWeights;

	/// <summary>The clip time each clip node's root motion runs from and to in the current evaluation.</summary>
	private readonly float[] _rootMotionFrom;

	private readonly float[] _rootMotionTo;

	/// <summary>How far a synchronized clip's time advanced in this evaluation, for a clip that just became active.</summary>
	private readonly float[] _syncAdvances;
	private readonly float[] _syncTimes;

	/// <summary>Each <see cref="AnimationNodeKind.Blend2D"/> node's input weights as of its last evaluation; null for other nodes.</summary>
	private readonly float[]?[] _blendWeights;
	private readonly float[] _blendTimes;
	private readonly float[] _sampledTimes;
	private readonly int[] _sampledDefaults;
	private int _defaultsRevision;
	private readonly int[] _visited;
	private readonly int[] _lastVisited;
	private readonly int[] _sequences;
	private readonly int[] _states;
	private readonly int[] _sharedCursors;
	private readonly bool[] _started;
	private readonly int[][] _positionCursors;
	private readonly int[][] _rotationCursors;
	private readonly int[][] _scaleCursors;
	private readonly int[][] _propertyCursors;
	private readonly int[][] _curveCursors;
	private readonly string[] _transitionReasons;
	private readonly List<AnimationPresentationMarker> _markers = new(256);
	private readonly List<AnimationContribution> _contributions;
	private readonly List<AnimationStateInspection> _inspections;
	private int _tick;
	private float _delta;
	private float _pendingDelta;
	private bool _emitMarkers;
	private bool _seeking;

	/// <summary>Set during <see cref="EvaluateGameplay"/>: clip and blend nodes skip bones and animated transforms.</summary>
	private bool _gameplayOnly;

	public CompiledAnimationGraph Program => _graph;

	/// <summary>The evaluated pose of the program's <see cref="CompiledAnimationGraph.Skeleton"/>, retargeted when the clips were made for another.</summary>
	public Pose Output { get; }

	public bool Playing { get; set; } = true;
	public float Speed { get; set; } = 1;
	public IReadOnlyList<AnimationPresentationMarker> Markers => _markers;
	public IReadOnlyList<AnimationContribution> Contributions => _contributions;
	internal IReadOnlyList<AnimationStateInspection> States => _inspections;
	public float Time { get; private set; }

	/// <summary>
	/// How far the clips moved and turned the character over the last evaluation, blended by the weight each clip has in
	/// the output and scaled by <see cref="CompiledAnimationGraph.RootMotionScale"/>. Read it after evaluation; a frame
	/// that only advances the clock, as <see cref="AnimatorCullingMode.AdvanceClock"/> does off screen, clears it, and a
	/// <see cref="Seek"/> moves nothing.
	/// </summary>
	/// <remarks>
	/// Each clip contributes the motion of its <see cref="RootMotionCurves"/> between the clip times it played this
	/// evaluation, so the motion summed over a clip equals the clip's travel at any frame rate. A state machine
	/// transition fades the new state's motion in as its pose fades in, since the pose it leaves is held still. A masked
	/// blend takes its overlay's motion in proportion to the mask's weight on the hips (the first bone on a rig that is
	/// not humanoid), so an upper-body layer leaves root motion to the layer below.
	/// </remarks>
	public RootMotionDelta RootMotion { get; private set; }

	/// <summary>Counts <see cref="EvaluatePose"/> calls, so a reader can tell a new <see cref="RootMotion"/> from one it already took.</summary>
	internal uint Evaluations { get; private set; }

	/// <summary>Clip players that sampled keys during the last pose evaluation.</summary>
	internal int SampledClipCount { get; private set; }

	internal AnimationGraphInstance(CompiledAnimationGraph graph)
	{
		_graph = graph;
		_parameters = graph.ParameterDefinitions.Select(p => p.Default).ToArray();
		_integers = graph.ParameterDefinitions.Select(p => (int)p.Default).ToArray();

		var count = graph.NodeCount;
		_poses = new Pose[count];
		_transitionPoses = new Pose[count];
		_sampledTimes = new float[count];
		Array.Fill(_sampledTimes, float.NaN);
		_sampledDefaults = new int[count];
		_times = new float[count];
		_previousTimes = new float[count];
		_weights = new float[count];
		_rootMotionWeights = new float[count];
		_markerWeights = new float[count];
		_rootMotionFrom = new float[count];
		_rootMotionTo = new float[count];
		_syncAdvances = new float[count];
		_syncTimes = new float[count];
		_blendWeights = new float[]?[count];
		for (var i = 0; i < count; i++)
		{
			if (graph.Nodes[i].Kind == AnimationNodeKind.Blend2D)
			{
				_blendWeights[i] = new float[graph.Inputs[i].Length];
			}
		}

		_blendTimes = new float[count];
		_visited = new int[count];
		_lastVisited = new int[count];
		_sequences = new int[count];
		_states = new int[count];
		_sharedCursors = new int[count];
		_started = new bool[count];
		_positionCursors = new int[count][];
		_rotationCursors = new int[count][];
		_scaleCursors = new int[count][];
		_propertyCursors = new int[count][];
		_curveCursors = new int[count][];
		_transitionReasons = new string[count];
		_contributions = new(count);
		_inspections = new(count);
		_defaults = CreatePose();
		Output = CreateOutputPose();
		if (graph.Retarget is { } retarget)
		{
			_retargeted = CreateOutputPose();
			_retargetScratch = retarget.CreateScratch();
		}

		for (var i = 0; i < count; i++)
		{
			_poses[i] = CreatePose();
			_transitionPoses[i] = CreatePose();
			_times[i] = graph.Nodes[i].StartTime;

			var clip = graph.Clips[i];
			var tracks = clip?.BoneSlots.Length ?? 0;
			_positionCursors[i] = new int[tracks];
			_rotationCursors[i] = new int[tracks];
			_scaleCursors[i] = new int[tracks];
			_propertyCursors[i] = new int[clip?.PropertySlots.Length ?? 0];
			_curveCursors[i] = new int[clip?.Curves.Length ?? 0];
			_transitionReasons[i] = "Initial state";
		}
	}

	/// <summary>A pose of the skeleton clips are evaluated on.</summary>
	private Pose CreatePose()
	{
		return CreatePose(_graph.EvaluationSkeleton);
	}

	/// <summary>A pose of the animator's skeleton.</summary>
	private Pose CreateOutputPose()
	{
		return CreatePose(_graph.Skeleton);
	}

	private Pose CreatePose(Skeleton skeleton)
	{
		var pose = new Pose(skeleton.BoneCount, _graph.TransformBindings.Length, _graph.PropertyBindings.Length + _graph.CurveNames.Length);
		pose.SetToBindPose(skeleton);
		return pose;
	}

	internal void SetTransformDefault(int slot, in BoneTransform value)
	{
		_defaults.Transforms[slot] = value;
		_defaultsRevision++;
	}

	internal void SetPropertyDefault(int slot, float value)
	{
		_defaults.Values[slot] = value;
		_defaultsRevision++;
	}

	public void SetFloat(AnimationParameterHandle handle, float value)
	{
		Validate(handle, AnimationParameterType.Float);
		if (float.IsFinite(value) == false)
		{
			throw new ArgumentOutOfRangeException(nameof(value));
		}

		_parameters[handle.Index] = value;
	}

	public void SetBool(AnimationParameterHandle handle, bool value)
	{
		Validate(handle, AnimationParameterType.Bool);
		_parameters[handle.Index] = value ? 1 : 0;
	}

	public void SetInteger(AnimationParameterHandle handle, int value)
	{
		Validate(handle, AnimationParameterType.Integer);
		_integers[handle.Index] = value;
		_parameters[handle.Index] = value;
	}

	/// <summary>
	/// Sets a trigger. It stays set, even while no transition can take it yet, until a state machine transition whose
	/// conditions test it fires, which consumes it, or until <see cref="ResetTrigger"/>. Setting it again before then
	/// requests nothing more.
	/// </summary>
	public void SetTrigger(AnimationParameterHandle handle)
	{
		Validate(handle, AnimationParameterType.Trigger);
		_parameters[handle.Index] = 1;
	}

	/// <summary>Withdraws a trigger that no transition has consumed yet.</summary>
	public void ResetTrigger(AnimationParameterHandle handle)
	{
		Validate(handle, AnimationParameterType.Trigger);
		_parameters[handle.Index] = 0;
	}

	/// <summary>
	/// Whether the state machine of <paramref name="handle"/> is in its state, counting a transition into it that is still
	/// blending as being there. A machine that isn't evaluated now answers for the state it was last in.
	/// </summary>
	public bool IsInState(AnimationStateHandle handle)
	{
		if (handle.GraphId != _graph.Id)
		{
			throw new InvalidOperationException("The state belongs to another animation graph program.");
		}

		return _states[handle.Machine] == handle.State;
	}

	public int GetInteger(AnimationParameterHandle handle)
	{
		Validate(handle, AnimationParameterType.Integer);
		return _integers[handle.Index];
	}

	public void SetAction(AnimationActionHandles handles, AnimationActionInput action)
	{
		SetInteger(handles.Kind, action.Kind);
		SetInteger(handles.Variant, action.Variant);
		SetInteger(handles.Sequence, action.SequenceId);
		SetFloat(handles.Time, action.NormalizedTime);
	}

	public float GetParameter(AnimationParameterHandle handle)
	{
		Validate(handle, handle.Type);
		return _parameters[handle.Index];
	}

	public float GetCurve(AnimationCurveHandle handle)
	{
		if (handle.GraphId != _graph.Id || handle.Index < 0 || handle.Index >= _graph.CurveNames.Length)
		{
			throw new ArgumentException("Curve handle belongs to another program.");
		}

		return Output.Values[_graph.PropertyBindings.Length + handle.Index];
	}

	/// <summary>
	/// How much of a curve's value comes from clips that have it, from 0 to 1. A curve reads 0 both where a clip says 0
	/// and where no playing clip has it; this tells the two apart. Gameplay that wants another neutral value than 0 can
	/// use <c>GetCurve(handle) + (1 - GetCurveWeight(handle)) * neutral</c>.
	/// </summary>
	public float GetCurveWeight(AnimationCurveHandle handle)
	{
		if (handle.GraphId != _graph.Id || handle.Index < 0 || handle.Index >= _graph.CurveNames.Length)
		{
			throw new ArgumentException("Curve handle belongs to another program.");
		}

		return Output.ValueWeights[_graph.PropertyBindings.Length + handle.Index];
	}

	private void Validate(AnimationParameterHandle handle, AnimationParameterType type)
	{
		if (handle.GraphId != _graph.Id ||
			handle.Index < 0 ||
			handle.Index >= _parameters.Length ||
			handle.Type != type ||
			_graph.ParameterDefinitions[handle.Index].Type != type)
		{
			throw new ArgumentException("Parameter handle belongs to another program or has the wrong type.");
		}
	}

	/// <summary>Sets internal clocks without delivering markers. External action time still comes from parameters.</summary>
	public void Seek(float seconds)
	{
		if (float.IsFinite(seconds) == false || seconds < 0)
		{
			throw new ArgumentOutOfRangeException(nameof(seconds));
		}

		Time = seconds;
		_pendingDelta = 0;
		for (var i = 0; i < _times.Length; i++)
		{
			_times[i] = seconds + _graph.Nodes[i].StartTime;
			_previousTimes[i] = _times[i];
			_lastVisited[i] = 0;
			_started[i] = false;
			_blendTimes[i] = 0;
		}

		_seeking = true;
		try
		{
			Evaluate(0, false);
		}
		finally
		{
			_seeking = false;
		}
	}

	/// <summary>
	/// Takes over where <paramref name="other"/> is, when it plays the same graph on the same skeleton with other clips:
	/// its parameters, the state of every state machine with any transition under way, and its clocks. A clip keeps how
	/// far along it was rather than its time in seconds, since the clip that replaces it may be longer or shorter.
	/// </summary>
	/// <returns>False, leaving this instance as it was, when the two don't play the same graph on the same skeleton.</returns>
	internal bool ContinueFrom(AnimationGraphInstance other)
	{
		ArgumentNullException.ThrowIfNull(other);

		if (PlaysSameGraph(other._graph) == false)
		{
			return false;
		}

		Playing = other.Playing;
		Speed = other.Speed;
		Time = other.Time;
		Evaluations = other.Evaluations;
		_pendingDelta = other._pendingDelta;
		_tick = other._tick;
		other._parameters.CopyTo(_parameters, 0);
		other._integers.CopyTo(_integers, 0);
		other._visited.CopyTo(_visited, 0);
		other._lastVisited.CopyTo(_lastVisited, 0);
		other._sequences.CopyTo(_sequences, 0);
		other._states.CopyTo(_states, 0);
		other._started.CopyTo(_started, 0);
		other._blendTimes.CopyTo(_blendTimes, 0);
		other._transitionReasons.CopyTo(_transitionReasons, 0);

		var values = new ValueMap(other._graph, _graph);
		for (var i = 0; i < _times.Length; i++)
		{
			var scale = GetClipTimeScale(other._graph.Clips[i], _graph.Clips[i]);
			_times[i] = other._times[i] * scale;
			_previousTimes[i] = other._previousTimes[i] * scale;

			// Only a state machine reads a pose of an earlier evaluation: the one a transition fades from.
			if (_graph.Nodes[i].Kind == AnimationNodeKind.StateMachine)
			{
				values.Copy(other._poses[i], _poses[i]);
				values.Copy(other._transitionPoses[i], _transitionPoses[i]);
			}
		}

		values.Copy(other.Output, Output);

		return true;
	}

	private bool PlaysSameGraph(CompiledAnimationGraph other)
	{
		if (ReferenceEquals(_graph.Skeleton, other.Skeleton) == false ||
			ReferenceEquals(_graph.EvaluationSkeleton, other.EvaluationSkeleton) == false ||
			_graph.Nodes.Length != other.Nodes.Length ||
			_graph.ParameterDefinitions.Length != other.ParameterDefinitions.Length)
		{
			return false;
		}

		for (var i = 0; i < _graph.Nodes.Length; i++)
		{
			if (_graph.Nodes[i].Id != other.Nodes[i].Id)
			{
				return false;
			}
		}

		for (var i = 0; i < _graph.ParameterDefinitions.Length; i++)
		{
			if (_graph.ParameterDefinitions[i].Name != other.ParameterDefinitions[i].Name ||
				_graph.ParameterDefinitions[i].Type != other.ParameterDefinitions[i].Type)
			{
				return false;
			}
		}

		return true;
	}

	private static float GetClipTimeScale(BoundAnimationClip? from, BoundAnimationClip? to)
	{
		if (from is null || to is null || from.Clip.Duration <= 0)
		{
			return 1;
		}

		return to.Clip.Duration / from.Clip.Duration;
	}

	internal void AdvanceClock(float deltaTime)
	{
		if (float.IsFinite(deltaTime) == false || deltaTime < 0 || float.IsFinite(Speed) == false || Speed < 0)
		{
			throw new ArgumentOutOfRangeException(nameof(deltaTime));
		}

		_markers.Clear();
		RootMotion = default;
		var delta = Playing ? deltaTime * Speed : 0;
		Time += delta;
		_pendingDelta += delta;
	}

	public bool Evaluate(float deltaTime, bool emitMarkers = true)
	{
		AdvanceClock(deltaTime);
		return EvaluatePose(emitMarkers);
	}

	/// <summary>Sample accumulated logical time; skipped samples preserve crossed marker intervals.</summary>
	internal bool EvaluatePose(bool emitMarkers = true)
	{
		return EvaluatePose(emitMarkers, gameplayOnly: false);
	}

	/// <summary>
	/// Runs what gameplay reads for the accumulated logical time without posing the character: state machine
	/// transitions, curves, markers and <see cref="RootMotion"/>. Bones and animated transforms are neither sampled nor
	/// blended, so <see cref="Output"/> keeps its last bones; the next <see cref="EvaluatePose"/> samples them afresh.
	/// </summary>
	/// <remarks>
	/// A transition taken here starts from the held bones, which may be stale, so a character that becomes visible during
	/// the transition blends from them for the rest of it.
	/// </remarks>
	/// <returns>Whether any curve or property value changed.</returns>
	internal bool EvaluateGameplay(bool emitMarkers = true)
	{
		return EvaluatePose(emitMarkers, gameplayOnly: true);
	}

	private bool EvaluatePose(bool emitMarkers, bool gameplayOnly)
	{
		_gameplayOnly = gameplayOnly;
		_delta = _pendingDelta;
		_pendingDelta = 0;
		_emitMarkers = emitMarkers && _delta > 0;
		if (++_tick == int.MaxValue)
		{
			Array.Clear(_visited);
			Array.Clear(_lastVisited);
			_tick = 1;
		}

		Array.Clear(_weights);
		Array.Fill(_syncTimes, float.NaN);
		SampledClipCount = 0;
		_markers.Clear();
		_contributions.Clear();
		_inspections.Clear();

		EvaluateNode(_graph.Output);
		AccumulateWeights(_graph.Output, 1, _weights, WeightKind.Output);
		Evaluations++;
		RootMotion = _seeking ? default : IntegrateRootMotion();

		var pose = _poses[_graph.Output];
		bool changed;
		if (gameplayOnly)
		{
			// Retargeting passes values through unchanged, so the bones it would transfer are not needed.
			changed = SameValues(Output, pose) == false;
			Output.CopyValuesFrom(pose);
		}
		else
		{
			if (_graph.Retarget is { } retarget)
			{
				retarget.Apply(pose, _retargeted!, _retargetScratch!);
				pose = _retargeted!;
			}

			changed = Same(Output, pose) == false;
			Output.CopyFrom(pose);
		}

		var weighMarkers = _emitMarkers && _graph.HasMarkers;
		if (weighMarkers)
		{
			Array.Clear(_markerWeights);
			AccumulateWeights(_graph.Output, 1, _markerWeights, WeightKind.Markers);
		}

		for (var i = 0; i < _weights.Length; i++)
		{
			if (_weights[i] <= 0 || _visited[i] != _tick)
			{
				continue;
			}

			if (_graph.Clips[i] is { } clip)
			{
				_contributions.Add(new(_graph.Nodes[i].Id, _graph.Nodes[i].ClipSlot, _weights[i], NormalizedTime(i)));
				if (weighMarkers)
				{
					CollectMarkers(i, clip, _markerWeights[i]);
				}
			}

			if (_graph.Nodes[i].Kind == AnimationNodeKind.StateMachine)
			{
				_inspections.Add(new(_graph.Nodes[i].Id, _states[i], _blendTimes[i], _transitionReasons[i]));
			}
		}

		return changed;
	}

	private void EvaluateNode(int index)
	{
		if (_visited[index] == _tick)
		{
			return;
		}

		_visited[index] = _tick;
		var node = _graph.Nodes[index];
		var inputs = _graph.Inputs[index];
		var pose = _poses[index];
		var wasActive = _lastVisited[index] == _tick - 1;
		_lastVisited[index] = _tick;

		switch (node.Kind)
		{
			case AnimationNodeKind.BindPose:
				CopyPose(_defaults, pose);
				break;

			case AnimationNodeKind.Clip:
				Sample(index, wasActive);
				break;

			case AnimationNodeKind.Blend:
			case AnimationNodeKind.MaskedBlend:
				BlendNode(index);
				break;

			case AnimationNodeKind.Select:
				var selection = Math.Clamp((int)Value(index), 0, inputs.Length - 1);
				EvaluateNode(inputs[selection]);
				CopyPose(_poses[inputs[selection]], pose);
				break;

			case AnimationNodeKind.Locomotion1D:
				Locomotion(index, wasActive);
				break;

			case AnimationNodeKind.Blend2D:
				Blend2D(index, wasActive);
				break;

			case AnimationNodeKind.StateMachine:
				StateMachine(index, wasActive);
				break;

			case AnimationNodeKind.Output:
			case AnimationNodeKind.CurveRemap:
				EvaluateNode(inputs[0]);
				CopyPose(_poses[inputs[0]], pose);
				if (node.Kind == AnimationNodeKind.CurveRemap)
				{
					var slot = _graph.PropertyBindings.Length + _graph.RemapCurves[index];
					pose.Values[slot] = pose.Values[slot] * node.CurveScale + node.CurveOffset;
				}

				break;
		}
	}

	private float Value(int index) => _graph.Parameters[index] >= 0 ? _parameters[_graph.Parameters[index]] : _graph.Nodes[index].Value;

	private void BlendNode(int index)
	{
		var node = _graph.Nodes[index];
		var inputs = _graph.Inputs[index];
		var pose = _poses[index];
		var alpha = Math.Clamp(Value(index), 0, 1);
		var modes = _graph.ValueBlendModes[index];

		// Curve blend modes other than blending by weight read the base pose's curves even under a full-weight overlay.
		var baseContributes = alpha < 1 ||
			(node.Kind == AnimationNodeKind.MaskedBlend && _graph.MinimumMaskWeights[index] < 1) ||
			modes is not null;
		if (baseContributes)
		{
			EvaluateNode(inputs[0]);
		}

		if (alpha > 0)
		{
			EvaluateNode(inputs[1]);
		}

		if (alpha == 0)
		{
			CopyPose(_poses[inputs[0]], pose);
		}
		else if (alpha == 1 && node.Kind == AnimationNodeKind.Blend && modes is null)
		{
			CopyPose(_poses[inputs[1]], pose);
		}
		else
		{
			var mask = node.Kind == AnimationNodeKind.MaskedBlend ? _graph.Masks[index] : null;
			BlendPoses(_poses[inputs[0]], _poses[inputs[1]], alpha, pose, mask, modes);
		}
	}

	/// <summary>Copies a pose, or only its values while evaluating for gameplay.</summary>
	private void CopyPose(Pose source, Pose destination)
	{
		if (_gameplayOnly)
		{
			destination.CopyValuesFrom(source);
		}
		else
		{
			destination.CopyFrom(source);
		}
	}

	/// <summary>Blends two poses, or only their values while evaluating for gameplay.</summary>
	private void BlendPoses(Pose a, Pose b, float weight, Pose destination, float[]? mask = null, AnimationCurveBlendMode[]? modes = null)
	{
		if (_gameplayOnly == false)
		{
			Pose.Blend(a, b, weight, destination, mask);
		}

		if (modes is not null || _gameplayOnly)
		{
			Pose.BlendValues(a, b, weight, destination, modes);
		}
	}

	private void Locomotion(int index, bool wasActive)
	{
		var node = _graph.Nodes[index];
		var inputs = _graph.Inputs[index];
		var speed = Math.Clamp(Value(index), node.Thresholds[0], node.Thresholds[^1]);
		Bracket(index, speed, out var a, out var b, out var weight);

		var frequency = node.SyncRate == AnimationSyncRate.BlendedLength
			? BlendedLengthFrequency()
			: Frequency(a) * (1 - weight) + Frequency(b) * weight;
		if (wasActive == false && node.RestartOnActivation && _seeking == false)
		{
			_times[index] = node.StartTime;
		}

		_times[index] += _delta * frequency;
		for (var i = 0; i < inputs.Length; i++)
		{
			var duration = _graph.Clips[inputs[i]]!.Clip.Duration;
			_syncTimes[inputs[i]] = _times[index] * duration;
			_syncAdvances[inputs[i]] = _delta * frequency * duration;
		}

		if (a == b || weight == 0)
		{
			EvaluateNode(inputs[a]);
			CopyPose(_poses[inputs[a]], _poses[index]);
		}
		else
		{
			EvaluateNode(inputs[a]);
			EvaluateNode(inputs[b]);
			BlendPoses(_poses[inputs[a]], _poses[inputs[b]], weight, _poses[index]);
		}

		float Frequency(int position)
		{
			var threshold = node.Thresholds[position];
			var clip = _graph.Clips[inputs[position]]!.Clip;
			var nodeSpeed = _graph.Nodes[inputs[position]].Speed;
			var playbackSpeed = _graph.Clips[inputs[position]]!.PlaybackSpeed;
			if (threshold > 0 && clip.Duration > 0)
			{
				return speed / threshold / clip.Duration * nodeSpeed * playbackSpeed;
			}

			if (speed == 0 && clip.Duration > 0)
			{
				return 1 / clip.Duration * nodeSpeed * playbackSpeed;
			}

			return 0;
		}

		// Unity's blend tree timing: one cycle takes the blend-weighted average of the clips' lengths.
		float BlendedLengthFrequency()
		{
			var length = Length(a) * (1 - weight);
			if (weight > 0)
			{
				length += Length(b) * weight;
			}

			return length > 0 && float.IsFinite(length) ? 1 / length : 0;
		}

		// Seconds per cycle at the clip's node and set speeds; infinite for a clip that does not advance.
		float Length(int position)
		{
			var bound = _graph.Clips[inputs[position]]!;
			var rate = _graph.Nodes[inputs[position]].Speed * bound.PlaybackSpeed;

			return rate > 0 ? bound.Clip.Duration / rate : float.PositiveInfinity;
		}
	}

	private void Blend2D(int index, bool wasActive)
	{
		var node = _graph.Nodes[index];
		var inputs = _graph.Inputs[index];
		var weights = _blendWeights[index]!;
		var point = new Vector2(Value(index), _parameters[_graph.ParametersY[index]]);
		ComputeBlend2DWeights(node.Positions, point, weights);

		// Unity's blend tree timing: one cycle takes the blend-weighted average of the clips' lengths.
		var length = 0.0f;
		for (var i = 0; i < inputs.Length; i++)
		{
			if (weights[i] > 0)
			{
				var bound = _graph.Clips[inputs[i]]!;
				var rate = _graph.Nodes[inputs[i]].Speed * bound.PlaybackSpeed;
				length += weights[i] * (rate > 0 ? bound.Clip.Duration / rate : float.PositiveInfinity);
			}
		}

		var frequency = length > 0 && float.IsFinite(length) ? 1 / length : 0;
		if (wasActive == false && node.RestartOnActivation && _seeking == false)
		{
			_times[index] = node.StartTime;
		}

		_times[index] += _delta * frequency;
		for (var i = 0; i < inputs.Length; i++)
		{
			var duration = _graph.Clips[inputs[i]]!.Clip.Duration;
			_syncTimes[inputs[i]] = _times[index] * duration;
			_syncAdvances[inputs[i]] = _delta * frequency * duration;
		}

		// Blending each pose into the running result by its share of the weight so far gives every input its own weight.
		var total = 0.0f;
		for (var i = 0; i < inputs.Length; i++)
		{
			if (weights[i] <= 0)
			{
				continue;
			}

			EvaluateNode(inputs[i]);
			total += weights[i];
			if (total == weights[i])
			{
				CopyPose(_poses[inputs[i]], _poses[index]);
			}
			else
			{
				BlendPoses(_poses[index], _poses[inputs[i]], weights[i] / total, _poses[index]);
			}
		}
	}

	/// <summary>
	/// Unity's freeform cartesian 2D blend weights, by gradient band interpolation: each input's weight is the least, over
	/// every other input, of how far <paramref name="point"/> still is from the band between the two, normalized to sum
	/// to 1. An input sitting at the point takes all of it.
	/// </summary>
	internal static void ComputeBlend2DWeights(IReadOnlyList<AnimationBlendPosition> positions, Vector2 point, Span<float> weights)
	{
		var sum = 0.0f;
		for (var i = 0; i < positions.Count; i++)
		{
			var from = new Vector2(positions[i].X, positions[i].Y);
			var weight = 1.0f;
			for (var j = 0; j < positions.Count && weight > 0; j++)
			{
				if (j == i)
				{
					continue;
				}

				var band = new Vector2(positions[j].X, positions[j].Y) - from;
				var lengthSquared = band.LengthSquared();
				if (lengthSquared <= 0)
				{
					continue;
				}

				weight = Math.Min(weight, Math.Max(0, 1 - Vector2.Dot(point - from, band) / lengthSquared));
			}

			weights[i] = weight;
			sum += weight;
		}

		if (sum > 0)
		{
			for (var i = 0; i < positions.Count; i++)
			{
				weights[i] /= sum;
			}

			return;
		}

		// Unreachable for distinct positions, but a degenerate layout still plays its nearest input.
		var nearest = 0;
		for (var i = 1; i < positions.Count; i++)
		{
			if (Vector2.DistanceSquared(point, new Vector2(positions[i].X, positions[i].Y)) <
				Vector2.DistanceSquared(point, new Vector2(positions[nearest].X, positions[nearest].Y)))
			{
				nearest = i;
			}
		}

		weights.Clear();
		weights[nearest] = 1;
	}

	private void Bracket(int index, float value, out int a, out int b, out float weight)
	{
		var thresholds = _graph.Nodes[index].Thresholds;
		a = 0;
		while (a + 1 < thresholds.Count && value >= thresholds[a + 1])
		{
			a++;
		}

		b = Math.Min(a + 1, thresholds.Count - 1);
		weight = a == b ? 0 : Math.Clamp((value - thresholds[a]) / (thresholds[b] - thresholds[a]), 0, 1);
	}

	private void StateMachine(int index, bool wasActive)
	{
		var node = _graph.Nodes[index];
		var inputs = _graph.Inputs[index];
		if (wasActive == false && node.RestartOnActivation)
		{
			_states[index] = 0;
			_blendTimes[index] = 0;
		}

		if (_started[index] == false)
		{
			EvaluateNode(inputs[_states[index]]);
			CopyPose(_poses[inputs[_states[index]]], _poses[index]);
			_started[index] = true;
		}

		// Only the current state's candidates are tested, in authored order; the first match wins.
		var current = _states[index];
		var progress = 0.0f;
		var progressKnown = false;
		foreach (var transition in _graph.StateMachines[index]!.Leaving[current])
		{
			if (ConditionsHold(transition.Conditions) == false)
			{
				continue;
			}

			if (transition.ExitTime >= 0)
			{
				if (progressKnown == false)
				{
					progress = Progress(inputs[current]);
					progressKnown = true;
				}

				if (progress < transition.ExitTime)
				{
					continue;
				}
			}

			foreach (var trigger in transition.Triggers)
			{
				_parameters[trigger] = 0;
			}

			_transitionPoses[index].CopyFrom(_poses[index]);
			_states[index] = transition.To;
			_blendTimes[index] = transition.Duration;
			_transitionReasons[index] = transition.Reason;

			// Capture the currently blended pose on interruption; old states no longer emit events.
			_previousTimes[index] = transition.Duration;
			break;
		}

		EvaluateNode(inputs[_states[index]]);
		_blendTimes[index] = Math.Max(0, _blendTimes[index] - _delta);
		if (_blendTimes[index] > 0 && _previousTimes[index] > 0)
		{
			BlendPoses(_transitionPoses[index], _poses[inputs[_states[index]]], 1 - _blendTimes[index] / _previousTimes[index], _poses[index]);
		}
		else
		{
			CopyPose(_poses[inputs[_states[index]]], _poses[index]);
		}
	}

	private bool ConditionsHold(CompiledAnimationCondition[] conditions)
	{
		foreach (var condition in conditions)
		{
			var value = _parameters[condition.Parameter];
			var holds = condition.Comparison switch
			{
				AnimationComparison.Equal => value == condition.Value,
				AnimationComparison.NotEqual => value != condition.Value,
				AnimationComparison.Less => value < condition.Value,
				AnimationComparison.LessOrEqual => value <= condition.Value,
				AnimationComparison.Greater => value > condition.Value,
				AnimationComparison.GreaterOrEqual => value >= condition.Value,
				_ => false
			};

			if (holds == false)
			{
				return false;
			}
		}

		return true;
	}

	private float Progress(int index)
	{
		if (_graph.Clips[index] is { } clip)
		{
			return clip.Clip.Duration > 0 ? _times[index] / clip.Clip.Duration : 0;
		}

		var inputs = _graph.Inputs[index];
		if (inputs.Length == 0)
		{
			return 0;
		}

		return _graph.Nodes[index].Kind switch
		{
			AnimationNodeKind.StateMachine => Progress(inputs[_states[index]]),
			AnimationNodeKind.Select => Progress(inputs[Math.Clamp((int)Value(index), 0, inputs.Length - 1)]),
			AnimationNodeKind.Blend or AnimationNodeKind.MaskedBlend => Value(index) >= 1 ? Progress(inputs[1]) : Progress(inputs[0]),

			// A locomotion or 2D blend node's clock is the normalized phase its clips share.
			AnimationNodeKind.Locomotion1D or AnimationNodeKind.Blend2D => _times[index],
			_ => Progress(inputs[0])
		};
	}

	private float NormalizedTime(int index)
	{
		var duration = _graph.Clips[index]!.Clip.Duration;
		if (duration <= 0)
		{
			return 0;
		}

		return _graph.Nodes[index].Loop ? Wrap(_times[index], duration) / duration : Math.Clamp(_times[index] / duration, 0, 1);
	}

	private void Sample(int index, bool wasActive)
	{
		var node = _graph.Nodes[index];
		var bound = _graph.Clips[index]!;
		var clip = bound.Clip;
		var pose = _poses[index];
		var sequence = _graph.SequenceParameters[index] >= 0 ? _integers[_graph.SequenceParameters[index]] : 0;
		var activation = _started[index] == false || (wasActive == false && node.RestartOnActivation) || sequence != _sequences[index];
		var previous = _times[index];

		// Where root motion runs from: an action's new occurrence starts moving from its first sampled time, and a clip
		// joining a synchronized group from one advance before its shared phase.
		float rootMotionFrom;
		if (_graph.TimeParameters[index] >= 0)
		{
			_times[index] = Math.Clamp(_parameters[_graph.TimeParameters[index]], 0, 1) * clip.Duration;
			rootMotionFrom = activation ? _times[index] : previous;
		}
		else if (float.IsNaN(_syncTimes[index]) == false)
		{
			_times[index] = _syncTimes[index];
			rootMotionFrom = wasActive ? previous : _times[index] - _syncAdvances[index];
		}
		else
		{
			if (activation && _started[index])
			{
				_times[index] = node.StartTime;
			}

			rootMotionFrom = _times[index];
			_times[index] += _delta * node.Speed * bound.PlaybackSpeed * (_graph.Parameters[index] >= 0 ? Value(index) : 1);
		}

		_rootMotionFrom[index] = rootMotionFrom;
		_rootMotionTo[index] = _times[index];

		_previousTimes[index] = activation ? -float.Epsilon : previous;
		if (activation && float.IsNaN(_syncTimes[index]) == false)
		{
			_previousTimes[index] = _times[index] - _delta * node.Speed;
		}

		_sequences[index] = sequence;
		_started[index] = true;

		var time = node.Loop && clip.Duration > 0 ? Wrap(_times[index], clip.Duration) : Math.Clamp(_times[index], 0, clip.Duration);

		// Clock/activation bookkeeping above always runs, even for a held sample.
		// Marker intervals are collected separately after contribution weights resolve.
		if (_sampledTimes[index] == time && _sampledDefaults[index] == _defaultsRevision)
		{
			return;
		}

		if (_gameplayOnly)
		{
			// The bones are left unsampled, so the next full evaluation must sample this clip again.
			_sampledTimes[index] = float.NaN;
			pose.CopyValuesFrom(_defaults);
			SampleValues(index, bound, time);
			return;
		}

		_sampledTimes[index] = time;
		_sampledDefaults[index] = _defaultsRevision;
		pose.CopyFrom(_defaults);
		SampledClipCount++;

		if (bound.SharedTransformTimes is { } sharedTimes && CurveKeys.TryFindSegment(sharedTimes, time, ref _sharedCursors[index], out var keyA, out var keyB, out var blend))
		{
			for (var i = 0; i < clip.TransformTracks.Length; i++)
			{
				var track = clip.TransformTracks[i];
				var bone = bound.BoneSlots[i];
				var slot = bound.TransformSlots[i];
				var value = new BoneTransform(
					bound.ConstantPositions[i] ?? track.Position.EvaluateSegment(keyA, keyB, blend),
					track.Rotation.EvaluateSegment(keyA, keyB, blend),
					bound.ConstantScales[i] ?? track.Scale.EvaluateSegment(keyA, keyB, blend));
				if (bone >= 0)
				{
					pose.Bones[bone] = value;
				}
				else
				{
					pose.Transforms[slot] = value;
				}
			}
		}
		else
		{
			for (var i = 0; i < clip.TransformTracks.Length; i++)
			{
				var track = clip.TransformTracks[i];
				var bone = bound.BoneSlots[i];
				var slot = bound.TransformSlots[i];
				var rest = bone >= 0 ? _defaults.Bones[bone] : _defaults.Transforms[slot];
				var value = new BoneTransform(
					bound.ConstantPositions[i] ?? track.Position.Evaluate(time, ref _positionCursors[index][i], rest.Position),
					track.Rotation.Evaluate(time, ref _rotationCursors[index][i], rest.Rotation),
					bound.ConstantScales[i] ?? track.Scale.Evaluate(time, ref _scaleCursors[index][i], rest.Scale));
				if (bone >= 0)
				{
					pose.Bones[bone] = value;
				}
				else
				{
					pose.Transforms[slot] = value;
				}
			}
		}

		SampleValues(index, bound, time);
	}

	/// <summary>Samples a clip's property tracks and named curves into its node's pose, marking each as present.</summary>
	private void SampleValues(int index, BoundAnimationClip bound, float time)
	{
		var clip = bound.Clip;
		var pose = _poses[index];
		for (var i = 0; i < bound.PropertySlots.Length; i++)
		{
			var slot = bound.PropertySlots[i];
			pose.Values[slot] = clip.PropertyTracks[i].Curve.Evaluate(time, ref _propertyCursors[index][i], _defaults.Values[slot]);
			pose.ValueWeights[slot] = 1;
		}

		for (var i = 0; i < bound.Curves.Length; i++)
		{
			var slot = _graph.PropertyBindings.Length + bound.CurveSlots[i];
			pose.Values[slot] = bound.Curves[i].Evaluate(time, ref _curveCursors[index][i], 0);
			pose.ValueWeights[slot] = 1;
		}
	}

	/// <summary>
	/// Adds each node's share of the output into <paramref name="weights"/>. For <see cref="WeightKind.Markers"/> and
	/// <see cref="WeightKind.RootMotion"/>, a state machine's current state gets only the share its pose has faded in; for
	/// root motion, a masked blend's overlay gets only the mask's weight on the root-motion bone.
	/// </summary>
	private void AccumulateWeights(int index, float weight, float[] weights, WeightKind kind)
	{
		if (weight <= 0)
		{
			return;
		}

		weights[index] += weight;
		var inputs = _graph.Inputs[index];
		switch (_graph.Nodes[index].Kind)
		{
			case AnimationNodeKind.Blend:
			case AnimationNodeKind.MaskedBlend:
				var alpha = Math.Clamp(Value(index), 0, 1);
				var overlay = alpha;
				var baseWeight = 1 - alpha;
				if (_graph.Nodes[index].Kind == AnimationNodeKind.MaskedBlend)
				{
					if (kind == WeightKind.RootMotion)
					{
						overlay = alpha * _graph.RootMotionMaskWeights[index];
						baseWeight = 1 - overlay;
					}
					else
					{
						baseWeight = 1 - alpha * _graph.MinimumMaskWeights[index];
					}
				}

				AccumulateWeights(inputs[0], weight * baseWeight, weights, kind);
				AccumulateWeights(inputs[1], weight * overlay, weights, kind);
				break;

			case AnimationNodeKind.Select:
				AccumulateWeights(inputs[Math.Clamp((int)Value(index), 0, inputs.Length - 1)], weight, weights, kind);
				break;

			case AnimationNodeKind.StateMachine:
				var share = kind == WeightKind.Output ? 1 : TransitionShare(index);
				AccumulateWeights(inputs[_states[index]], weight * share, weights, kind);
				break;

			case AnimationNodeKind.Locomotion1D:
				Bracket(index, Value(index), out var a, out var b, out var blend);
				AccumulateWeights(inputs[a], weight * (1 - blend), weights, kind);
				AccumulateWeights(inputs[b], weight * blend, weights, kind);
				break;

			case AnimationNodeKind.Blend2D:
				var shares = _blendWeights[index]!;
				for (var i = 0; i < inputs.Length; i++)
				{
					if (shares[i] > 0)
					{
						AccumulateWeights(inputs[i], weight * shares[i], weights, kind);
					}
				}

				break;

			default:
				foreach (var input in inputs)
				{
					AccumulateWeights(input, weight, weights, kind);
				}

				break;
		}
	}

	/// <summary>How much of a state machine's pose its current state has faded in; the rest is the held pose it left.</summary>
	private float TransitionShare(int index)
	{
		if (_blendTimes[index] > 0 && _previousTimes[index] > 0)
		{
			return 1 - _blendTimes[index] / _previousTimes[index];
		}

		return 1;
	}

	private RootMotionDelta IntegrateRootMotion()
	{
		if (_graph.HasRootMotion == false)
		{
			return default;
		}

		Array.Clear(_rootMotionWeights);
		AccumulateWeights(_graph.Output, 1, _rootMotionWeights, WeightKind.RootMotion);

		var translation = Vector3.Zero;
		var yaw = 0.0f;
		for (var i = 0; i < _rootMotionWeights.Length; i++)
		{
			var weight = _rootMotionWeights[i];
			if (weight <= 0 || _visited[i] != _tick)
			{
				continue;
			}

			if (_graph.Clips[i]?.RootMotion is not { } track)
			{
				continue;
			}

			var clipTranslation = Vector3.Zero;
			var clipYaw = 0.0f;
			track.Integrate(_rootMotionFrom[i], _rootMotionTo[i], _graph.Nodes[i].Loop, ref clipTranslation, ref clipYaw);
			translation += clipTranslation * weight;
			yaw += clipYaw * weight;
		}

		return new RootMotionDelta(translation * _graph.RootMotionScale, yaw);
	}

	private void CollectMarkers(int index, BoundAnimationClip bound, float weight)
	{
		if (weight <= 0)
		{
			return;
		}

		var previous = _previousTimes[index];
		var current = _times[index];

		// A backwards external time change is a seek.
		if (current < previous)
		{
			return;
		}

		var duration = bound.Clip.Duration;
		var looping = _graph.Nodes[index].Loop && duration > 0;
		var first = looping ? Math.Max(0, (int)MathF.Floor(previous / duration)) : 0;
		var last = looping ? Math.Max(0, (int)MathF.Floor(current / duration)) : 0;
		for (var cycle = first; cycle <= last; cycle++)
		{
			foreach (var marker in bound.Markers)
			{
				var absoluteTime = marker.Time + (looping ? cycle * duration : 0);
				if (absoluteTime > previous && absoluteTime <= current && weight >= marker.MinimumWeight)
				{
					_markers.Add(new(
						marker.Name,
						_graph.Nodes[index].Id,
						_sequences[index],
						marker.Time,
						MathF.Min(weight, 1),
						marker.IntValue,
						marker.FloatValue,
						marker.StringValue));
				}
			}
		}
	}

	private static float Wrap(float time, float duration)
	{
		var result = time % duration;
		return result < 0 ? result + duration : result;
	}

	private static bool Same(Pose a, Pose b)
	{
		for (var i = 0; i < a.Bones.Length; i++)
		{
			if (Equal(a.Bones[i], b.Bones[i]) == false)
			{
				return false;
			}
		}

		for (var i = 0; i < a.Transforms.Length; i++)
		{
			if (Equal(a.Transforms[i], b.Transforms[i]) == false)
			{
				return false;
			}
		}

		return SameValues(a, b);
	}

	private static bool SameValues(Pose a, Pose b)
	{
		return a.Values.AsSpan().SequenceEqual(b.Values) && a.ValueWeights.AsSpan().SequenceEqual(b.ValueWeights);
	}

	private enum WeightKind
	{
		/// <summary>Each node's share of the output pose, as <see cref="Contributions"/> reports it.</summary>
		Output,

		/// <summary>As <see cref="Output"/>, but a state that is fading in counts only the share it has faded in.</summary>
		Markers,

		/// <summary>As <see cref="Markers"/>, and a masked blend's overlay counts the mask's weight on the root-motion bone.</summary>
		RootMotion
	}

	private static bool Equal(in BoneTransform a, in BoneTransform b) => a.Position == b.Position && a.Rotation == b.Rotation && a.Scale == b.Scale;

	/// <summary>
	/// Copies poses between two programs of one graph. Which transforms, properties and curves a pose has depends on the
	/// program's clips, so those are matched by what they are; one only the destination has keeps its value.
	/// </summary>
	private sealed class ValueMap
	{
		private readonly int[] _transforms;
		private readonly int[] _values;

		public ValueMap(CompiledAnimationGraph from, CompiledAnimationGraph to)
		{
			_transforms = to.TransformBindings
				.Select(binding => Array.IndexOf(from.TransformBindings, binding))
				.ToArray();

			var properties = to.PropertyBindings
				.Select(binding => Array.IndexOf(from.PropertyBindings, binding));
			var curves = to.CurveNames
				.Select(curve => from.CurveIndices.TryGetValue(curve, out var index)
					? from.PropertyBindings.Length + index
					: -1);
			_values = properties
				.Concat(curves)
				.ToArray();
		}

		public void Copy(Pose from, Pose to)
		{
			from.Bones.CopyTo(to.Bones, 0);
			for (var i = 0; i < Math.Min(_transforms.Length, to.Transforms.Length); i++)
			{
				if (_transforms[i] >= 0)
				{
					to.Transforms[i] = from.Transforms[_transforms[i]];
				}
			}

			for (var i = 0; i < Math.Min(_values.Length, to.Values.Length); i++)
			{
				if (_values[i] >= 0)
				{
					to.Values[i] = from.Values[_values[i]];
					to.ValueWeights[i] = from.ValueWeights[_values[i]];
				}
			}
		}
	}
}
