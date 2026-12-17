using System.Diagnostics;
using System.Globalization;
using WolfEngine.Animation;
using WolfEngine.ECS;

namespace WolfEngine.Editor.Automation;

/// <summary>One animator evaluation in which a traced curve or the culling changed, or a marker fired.</summary>
/// <param name="Evaluation">How many evaluations into the trace this was.</param>
/// <param name="Time">The animator's clock.</param>
/// <param name="Culled">Whether visibility culled the animator, so its bones were not posed.</param>
/// <param name="States">The current state of each state machine node, in node order.</param>
/// <param name="Curves">The traced curves, by name.</param>
internal sealed record AutomationAnimatorTraceFrame(
	int Evaluation,
	float Time,
	bool Culled,
	IReadOnlyList<int> States,
	IReadOnlyDictionary<string, float> Curves,
	IReadOnlyList<AnimationPresentationMarker> Markers);

/// <param name="AnimatedBindings">
/// How many entity transforms and component properties the animator's clips drive. An animator that drives any is never
/// culled, since what it drives is visible on its own.
/// </param>
/// <param name="Evaluations">How many evaluations the trace saw.</param>
/// <param name="MissedEvaluations">Evaluations that ran between two samples, whose markers the trace could not see.</param>
internal sealed record AutomationAnimatorTraceResult(
	string AnimatorEntityName,
	AnimatorCullingMode Culling,
	int AnimatedBindings,
	IReadOnlyList<string> Curves,
	int Evaluations,
	int MissedEvaluations,
	IReadOnlyList<AutomationAnimatorTraceFrame> Frames);

/// <summary>Follows a Play-mode animator's curves and markers over real time, for validating gameplay-facing animation.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>
	/// Sets parameters on the animator on or below a Play-mode entity, then samples it after every evaluation for
	/// <paramref name="seconds"/> of real time and reports the evaluations in which a traced curve changed or a marker fired.
	/// </summary>
	/// <param name="parameters">Parameter values to set first, as <c>name=value</c> separated by <c>;</c>. A trigger is set with 1.</param>
	/// <param name="culling">The culling mode to give the animator first, or null to keep its own.</param>
	public async Task<AutomationAnimatorTraceResult> TraceAnimatorAsync(
		Guid entityId,
		float seconds,
		string? parameters,
		AnimatorCullingMode? culling,
		CancellationToken cancellationToken)
	{
		if (seconds <= 0.0f || seconds > 60.0f)
		{
			throw new InvalidOperationException("Trace for more than 0 and at most 60 seconds.");
		}

		var setup = await Enqueue(() => StartAnimatorTrace(entityId, parameters, culling), cancellationToken).ConfigureAwait(false);
		var frames = new List<AutomationAnimatorTraceFrame>();
		var state = new AnimatorTraceState(setup.FirstEvaluation);
		var clock = Stopwatch.StartNew();
		while (clock.Elapsed.TotalSeconds < seconds)
		{
			await Task.Delay(2, cancellationToken).ConfigureAwait(false);
			var frame = await Enqueue(() => SampleAnimatorTrace(setup, state), cancellationToken).ConfigureAwait(false);
			if (frame is not null)
			{
				frames.Add(frame);
			}
		}

		return new AutomationAnimatorTraceResult(
			setup.Name,
			setup.Culling,
			setup.AnimatedBindings,
			setup.Curves.Select(curve => curve.Name).ToArray(),
			state.Evaluations,
			state.Missed,
			frames);
	}

	private sealed record AnimatorTraceSetup(
		World World,
		Entity AnimatorEntity,
		string Name,
		AnimatorCullingMode Culling,
		int AnimatedBindings,
		IReadOnlyList<(string Name, AnimationCurveHandle Handle)> Curves,
		uint FirstEvaluation);

	private sealed class AnimatorTraceState(uint lastEvaluation)
	{
		public uint LastEvaluation { get; set; } = lastEvaluation;
		public int Evaluations { get; set; }
		public int Missed { get; set; }
		public float[]? LastCurves { get; set; }
		public bool? LastCulled { get; set; }
	}

	private AnimatorTraceSetup StartAnimatorTrace(Guid entityId, string? parameters, AnimatorCullingMode? culling)
	{
		if (_playSession.RuntimeScene is not { } scene)
		{
			throw new InvalidOperationException("Animators are traced in the Play-mode scene; enter Play mode first.");
		}

		var world = scene.World;
		if (scene.TryGetEntity(entityId, out var entity) == false)
		{
			throw new InvalidOperationException($"Entity '{entityId:D}' was not found in the Play-mode scene.");
		}

		var rootMotion = new RootMotion();
		if (RootMotion.TryResolveAnimator(world, entity, ref rootMotion, out var animatorEntity) == false)
		{
			throw new InvalidOperationException("The entity has no Animator on it or below it.");
		}

		ref var animator = ref world.GetComponent<Animator>(animatorEntity);
		if (culling is { } mode)
		{
			animator.Culling = mode;
		}

		var instance = animator.Instance ?? throw new InvalidOperationException(animator.Diagnostic ?? "The animator cannot play.");
		foreach (var assignment in (parameters ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			SetTraceParameter(instance, assignment);
		}

		var curves = instance.Program.Curves
			.Where(name => name.StartsWith("RootMotion.", StringComparison.Ordinal) == false)
			.Select(name => (name, instance.Program.GetCurve(name)))
			.ToArray();
		var name = world.HasComponent<NameComponent>(animatorEntity) ? world.GetComponent<NameComponent>(animatorEntity).Name : null;

		var bindings = instance.Program.AnimatedTransforms.Count + instance.Program.AnimatedProperties.Count;

		return new AnimatorTraceSetup(
			world,
			animatorEntity,
			name ?? animatorEntity.ToString(),
			animator.Culling,
			bindings,
			curves,
			instance.Evaluations);
	}

	private static void SetTraceParameter(AnimationGraphInstance instance, string assignment)
	{
		var parts = assignment.Split('=', 2, StringSplitOptions.TrimEntries);
		if (parts.Length != 2 || float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) == false)
		{
			throw new InvalidOperationException($"'{assignment}' is not name=value.");
		}

		var definition = instance.Program.ParameterSchema.FirstOrDefault(parameter => parameter.Name == parts[0])
			?? throw new InvalidOperationException($"Unknown animation parameter '{parts[0]}'.");
		var handle = instance.Program.GetParameter(definition.Name, definition.Type);
		switch (definition.Type)
		{
			case AnimationParameterType.Float:
				instance.SetFloat(handle, value);
				break;

			case AnimationParameterType.Bool:
				instance.SetBool(handle, value != 0);
				break;

			case AnimationParameterType.Integer:
				instance.SetInteger(handle, (int)value);
				break;

			case AnimationParameterType.Trigger:
				if (value != 0)
				{
					instance.SetTrigger(handle);
				}
				else
				{
					instance.ResetTrigger(handle);
				}

				break;
		}
	}

	/// <summary>
	/// The animator's last evaluation when it is a new one in which a curve or the culling changed or a marker fired;
	/// otherwise null.
	/// </summary>
	private static AutomationAnimatorTraceFrame? SampleAnimatorTrace(AnimatorTraceSetup setup, AnimatorTraceState state)
	{
		if (setup.World.IsAlive(setup.AnimatorEntity) == false || setup.World.HasComponent<Animator>(setup.AnimatorEntity) == false)
		{
			throw new InvalidOperationException("The traced animator is gone.");
		}

		ref var animator = ref setup.World.GetComponent<Animator>(setup.AnimatorEntity);
		var instance = animator.GraphInstance;
		if (instance is null || instance.Evaluations == state.LastEvaluation)
		{
			return null;
		}

		var advanced = (int)(instance.Evaluations - state.LastEvaluation);
		state.Missed += advanced - 1;
		state.Evaluations += advanced;
		state.LastEvaluation = instance.Evaluations;

		var values = setup.Curves.Select(curve => instance.GetCurve(curve.Handle)).ToArray();
		var curvesChanged = state.LastCurves is null || values.AsSpan().SequenceEqual(state.LastCurves) == false;
		var cullingChanged = state.LastCulled != animator.WasVisibilityCulled;
		state.LastCurves = values;
		state.LastCulled = animator.WasVisibilityCulled;
		if (curvesChanged == false && cullingChanged == false && instance.Markers.Count == 0)
		{
			return null;
		}

		var curves = new Dictionary<string, float>(StringComparer.Ordinal);
		for (var i = 0; i < values.Length; i++)
		{
			curves[setup.Curves[i].Name] = values[i];
		}

		return new AutomationAnimatorTraceFrame(
			state.Evaluations,
			instance.Time,
			animator.WasVisibilityCulled,
			instance.States.Select(inspection => inspection.State).ToArray(),
			curves,
			instance.Markers.ToArray());
	}
}
