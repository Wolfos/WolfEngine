using System.Diagnostics;
using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Editor.Automation;

/// <param name="Time">Real seconds since the clip started.</param>
/// <param name="ClipTime">The animator's clock.</param>
internal sealed record AutomationRootMotionSample(float Time, float ClipTime, float[] Position);

/// <param name="ExpectedTravel">The clip's baked travel in world space: its root-motion curves integrated over its length, scaled for retargeting and by the entity's transform.</param>
/// <param name="Moved">How far the entity actually moved in world space.</param>
/// <param name="Error">The distance between <paramref name="Moved"/> and <paramref name="ExpectedTravel"/>.</param>
/// <param name="TurnedDegrees">How far the entity turned about +Y.</param>
/// <param name="ExpectedTurnDegrees">The clip's baked turn.</param>
/// <param name="AppliedThrough">"CharacterController", "Transform" or "Manual".</param>
internal sealed record AutomationRootMotionResult(
	string EntityName,
	string AnimatorEntityName,
	string Clip,
	float ClipDuration,
	float RootMotionScale,
	bool HasRootMotionFlag,
	string AppliedThrough,
	float[] Start,
	float[] End,
	float[] Moved,
	float[] ExpectedTravel,
	float Error,
	float TurnedDegrees,
	float ExpectedTurnDegrees,
	uint Evaluations,
	string? Diagnostic,
	IReadOnlyList<AutomationRootMotionSample> Samples);

/// <summary>Plays one clip of a Play-mode character with root motion, for validating root-motion application.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>
	/// Makes the animator on or below a Play-mode entity play one slot of its clip set once, gives the entity a
	/// <see cref="RootMotion"/> in <paramref name="mode"/>, waits <paramref name="seconds"/> of real time while the game
	/// runs, and reports how far the entity moved against the clip's baked travel.
	/// </summary>
	public async Task<AutomationRootMotionResult> PlayRootMotionClipAsync(
		Guid entityId,
		string clipSlot,
		RootMotionMode mode,
		float seconds,
		CancellationToken cancellationToken)
	{
		if (seconds <= 0.0f || seconds > 60.0f)
		{
			throw new InvalidOperationException("Play for more than 0 and at most 60 seconds.");
		}

		var setup = await Enqueue(() => StartRootMotionClip(entityId, clipSlot, mode), cancellationToken).ConfigureAwait(false);
		var samples = new List<AutomationRootMotionSample>();
		var clock = Stopwatch.StartNew();
		while (clock.Elapsed.TotalSeconds < seconds)
		{
			await Task.Delay(50, cancellationToken).ConfigureAwait(false);
			var elapsed = (float)clock.Elapsed.TotalSeconds;
			var sample = await Enqueue(() => SampleRootMotion(setup, elapsed), cancellationToken).ConfigureAwait(false);
			samples.Add(sample);
		}

		return await Enqueue(() => FinishRootMotionClip(setup, samples), cancellationToken).ConfigureAwait(false);
	}

	private sealed record RootMotionClipSetup(
		World World,
		Entity Entity,
		Entity AnimatorEntity,
		string Clip,
		float Duration,
		float Scale,
		bool HasFlag,
		string AppliedThrough,
		Vector3 Start,
		float StartYaw,
		Vector3 ExpectedTravel,
		float ExpectedYaw);

	private RootMotionClipSetup StartRootMotionClip(Guid entityId, string clipSlot, RootMotionMode mode)
	{
		if (_playSession.RuntimeScene is not { } scene)
		{
			throw new InvalidOperationException("Root motion plays in the Play-mode scene; enter Play mode first.");
		}

		var world = scene.World;
		if (scene.TryGetEntity(entityId, out var entity) == false)
		{
			throw new InvalidOperationException($"Entity '{entityId:D}' was not found in the Play-mode scene.");
		}

		var rootMotion = world.HasComponent<RootMotion>(entity) ? world.GetComponent<RootMotion>(entity) : new RootMotion();
		if (RootMotion.TryResolveAnimator(world, entity, ref rootMotion, out var animatorEntity) == false)
		{
			throw new InvalidOperationException("The entity has no Animator on it or below it.");
		}

		ref var animator = ref world.GetComponent<Animator>(animatorEntity);
		var clips = animator.ClipSetAsset.IsValid ? animator.ClipSetAsset.Asset : animator.ClipSet;
		var skeleton = animator.SkeletonAsset.IsValid ? animator.SkeletonAsset.Asset : animator.Skeleton;
		if (clips is null || skeleton is null)
		{
			throw new InvalidOperationException("The animator has no clip set or skeleton loaded.");
		}

		if (clips.Clips.TryGetValue(clipSlot, out var entry) == false || entry is null)
		{
			throw new InvalidOperationException($"The clip set has no slot '{clipSlot}'.");
		}

		// One clip, played once, through the clip set's own skeleton so retargeting matches the character's graph.
		var node = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = clipSlot, Loop = false };
		var output = new AnimationNode { Kind = AnimationNodeKind.Output, Inputs = [node.Id] };
		// The set keeps every slot, so the character can be asked to play another one next.
		var set = new AnimationSet { Skeleton = clips.Skeleton };
		foreach (var (slot, slotEntry) in clips.Clips)
		{
			set.Clips[slot] = slotEntry;
		}

		animator.GraphAsset = default;
		animator.ClipSetAsset = default;
		animator.Graph = new AnimationGraph { Nodes = [node, output], Output = output.Id };
		animator.ClipSet = set;
		animator.GraphInstance = null;
		if (animator.TryPrepare() == false)
		{
			throw new InvalidOperationException($"The clip could not play: {animator.Diagnostic}");
		}

		var program = animator.GraphInstance!.Program;
		var clip = AssetDatabase.GetInstance<AnimationClip>(entry.Clip.NodeId)
			?? throw new InvalidOperationException($"Clip '{clipSlot}' is not loaded.");
		var travel = Vector3.Zero;
		var yaw = 0.0f;
		RootMotionTrack.Create(clip)?.Integrate(0.0f, clip.Duration, false, ref travel, ref yaw);

		rootMotion.Mode = mode;
		if (world.HasComponent<RootMotion>(entity))
		{
			world.GetComponent<RootMotion>(entity) = rootMotion;
		}
		else
		{
			world.AddComponent(entity, rootMotion);
		}

		var appliedThrough = mode == RootMotionMode.Manual
			? "Manual"
			: world.HasComponent<Physics.CharacterController>(entity) ? "CharacterController" : "Transform";
		GetPose(world, entity, out var start, out var startYaw);
		var expected = RootMotion.ToWorld(world, entity, new RootMotionDelta(travel * program.RootMotionScale, yaw));

		return new RootMotionClipSetup(
			world,
			entity,
			animatorEntity,
			clip.Name,
			clip.Duration,
			program.RootMotionScale,
			program.TryGetCurve(RootMotionCurves.Enabled, out _),
			appliedThrough,
			start,
			startYaw,
			expected,
			yaw);
	}

	private static AutomationRootMotionSample SampleRootMotion(RootMotionClipSetup setup, float elapsed)
	{
		GetPose(setup.World, setup.Entity, out var position, out _);
		var animator = setup.World.GetComponent<Animator>(setup.AnimatorEntity);

		return new AutomationRootMotionSample(elapsed, animator.GraphInstance?.Time ?? 0.0f, ToArray(position));
	}

	private static AutomationRootMotionResult FinishRootMotionClip(RootMotionClipSetup setup, List<AutomationRootMotionSample> samples)
	{
		var world = setup.World;
		GetPose(world, setup.Entity, out var end, out var endYaw);
		var animator = world.GetComponent<Animator>(setup.AnimatorEntity);
		var moved = end - setup.Start;
		var turned = endYaw - setup.StartYaw;
		turned = MathF.IEEERemainder(turned, MathF.Tau);

		return new AutomationRootMotionResult(
			GetEntityName(world, setup.Entity),
			GetEntityName(world, setup.AnimatorEntity),
			setup.Clip,
			setup.Duration,
			setup.Scale,
			setup.HasFlag,
			setup.AppliedThrough,
			ToArray(setup.Start),
			ToArray(end),
			ToArray(moved),
			ToArray(setup.ExpectedTravel),
			Vector3.Distance(moved, setup.ExpectedTravel),
			turned * 180.0f / MathF.PI,
			setup.ExpectedYaw * 180.0f / MathF.PI,
			animator.GraphInstance?.Evaluations ?? 0,
			animator.Diagnostic,
			samples);
	}

	/// <summary>The entity's world position and its heading about +Y, in radians, positive from +Z towards +X.</summary>
	private static void GetPose(World world, Entity entity, out Vector3 position, out float yaw)
	{
		world.TryGetCurrentWorldMatrix(entity, out var matrix);
		position = matrix.Translation;
		var forward = Vector3.TransformNormal(Vector3.UnitZ, matrix);
		yaw = MathF.Atan2(forward.X, forward.Z);
	}

	private static float[] ToArray(Vector3 value)
	{
		return [value.X, value.Y, value.Z];
	}
}
