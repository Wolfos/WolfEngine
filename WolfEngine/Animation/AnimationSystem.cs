using System.Numerics;
using System.Diagnostics;
using WolfEngine.ECS;
using WolfEngine.Logging;

namespace WolfEngine.Animation;

/// <summary>
/// Advances every animator and turns its pose into skinning matrices.
/// </summary>
/// <remarks>
/// Runs as <see cref="IUpdate"/> rather than <see cref="IPreRender"/> so that it lands before
/// <see cref="TransformSystem"/>: exposed bone sockets write into entity local transforms, and
/// those need to propagate in the same frame they were produced, not the next one.
/// </remarks>
public sealed class AnimationSystem : IUpdate, IWorldRemovedListener
{
	/// <summary>Reference path for profiling and image comparisons.</summary>
	public static bool ForceFullEvaluation { get; set; } = Environment.GetEnvironmentVariable("WOLF_FORCE_ANIMATION_UPDATES") == "1";
	private readonly WorldTag _tag;
	private readonly ILogService? _log;
	private readonly AnimationVisibility _visibility = new();

	/// <summary>Failures already logged, so many Animators failing alike, such as a crowd of one prefab, log once.</summary>
	private readonly HashSet<(Guid Graph, Guid ClipSet, Guid Skeleton, string Diagnostic)> _reportedFailures = [];

	public AnimationSystem() : this(WorldTag.All)
	{
	}

	public AnimationSystem(WorldTag tag) : this(tag, null)
	{
	}

	/// <param name="log">Where an Animator that cannot play reports why, once; null to keep it in <see cref="Animator.Diagnostic"/> only.</param>
	public AnimationSystem(WorldTag tag, ILogService? log)
	{
		_tag = tag;
		_log = log;
	}

	public WorldTag GetTag() => _tag;

	public void OnWorldRemoved(World world)
	{
		foreach (var entry in world.ViewIncludingDisabled<Animator>())
		{
			entry.First.OnDeserialized();
		}

		// A world played again, such as the editor's next Play session, reports its failures again.
		_reportedFailures.Clear();
	}

	public void Update(float deltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);
		using var profile = Profiling.FrameProfiler.Instance.Measure("Animation evaluation");
		using (Profiling.FrameProfiler.Instance.Measure("Animation visibility"))
		{
			if (ForceFullEvaluation == false)
			{
				_visibility.Update(world);
			}
		}

		long prepareTicks = 0;
		long graphTicks = 0;
		long matrixTicks = 0;
		long bindingTicks = 0;
		foreach (var entry in world.View<Animator>())
		{
			var start = Stopwatch.GetTimestamp();
			ref var animator = ref entry.First;
			if (animator.TryPrepare() == false)
			{
				ReportDiagnostic(world, entry.Entity, ref animator);
				continue;
			}

			var instance = animator.GraphInstance!;
			if (animator.Bindings is null)
			{
				try
				{
					animator.Bindings = AnimationOutputBindings.Resolve(world, entry.Entity, instance);
				}
				catch (InvalidOperationException exception)
				{
					animator.Diagnostic = exception.Message;
					ReportDiagnostic(world, entry.Entity, ref animator);
					continue;
				}
			}

			prepareTicks += Stopwatch.GetTimestamp() - start;

			// Root motion moves a character wherever the camera looks, so its animator always evaluates.
			var rootMotionRequested = animator.RootMotionRequested;
			animator.RootMotionRequested = false;
			if (ForceFullEvaluation == false &&
				rootMotionRequested == false &&
				animator.Culling != AnimatorCullingMode.AlwaysAnimate &&
				animator.HasPreviousPose &&
				instance.Program.TransformBindings.Length == 0 &&
				instance.Program.PropertyBindings.Length == 0 &&
				_visibility.IsCulled(entry.Entity))
			{
				start = Stopwatch.GetTimestamp();
				instance.AdvanceClock(deltaTime);
				if (animator.Culling == AnimatorCullingMode.UpdateGameplay)
				{
					instance.EvaluateGameplay();
				}

				graphTicks += Stopwatch.GetTimestamp() - start;
				animator.WasVisibilityCulled = true;
				continue;
			}

			start = Stopwatch.GetTimestamp();
			var resumed = animator.WasVisibilityCulled;
			animator.WasVisibilityCulled = false;

			// A clock that only advanced offscreen would deliver every marker it skipped at once; one evaluated for
			// gameplay has delivered them already.
			var emitMarkers = resumed == false || animator.Culling == AnimatorCullingMode.UpdateGameplay;
			var changed = instance.Evaluate(deltaTime, emitMarkers);
			graphTicks += Stopwatch.GetTimestamp() - start;

			start = Stopwatch.GetTimestamp();
			if (changed || animator.HasPreviousPose == false)
			{
				animator.SkinningMatrices!.AsSpan().CopyTo(animator.PreviousSkinningMatrices);
				instance.Output.ComputeSkinningMatrices(animator.Skeleton!, animator.SkinningMatrices!);
				var bonesChanged = animator.HasPreviousPose == false ||
					animator.SkinningMatrices.AsSpan().SequenceEqual(animator.PreviousSkinningMatrices) == false;
				if (resumed)
				{
					// An offscreen pose is not the previous rendered pose. Avoid a large motion vector
					// and force local palette conversion to rebuild both generations.
					animator.SkinningMatrices.AsSpan().CopyTo(animator.PreviousSkinningMatrices);
				}
				if (animator.HasPreviousPose == false)
				{
					animator.SkinningMatrices!.AsSpan().CopyTo(animator.PreviousSkinningMatrices);
					animator.HasPreviousPose = true;
				}

				if (bonesChanged)
				{
					animator.PoseGeneration += resumed ? 2u : 1u;
				}
			}

			matrixTicks += Stopwatch.GetTimestamp() - start;

			start = Stopwatch.GetTimestamp();
			animator.Bindings.Apply(instance.Output);
			bindingTicks += Stopwatch.GetTimestamp() - start;
		}

		var profiler = Profiling.FrameProfiler.Instance;
		profiler.RecordElapsed("Animation prepare", prepareTicks);
		profiler.RecordElapsed("Animation graph sampling", graphTicks);
		profiler.RecordElapsed("Animation rig matrices", matrixTicks);
		profiler.RecordElapsed("Animation bound outputs", bindingTicks);
		using var sockets = profiler.Measure("Animation sockets");
		ApplyExposedBones(world);
	}

	/// <summary>
	/// Logs why an Animator cannot play, once per failure: again only when the diagnostic changes, and not at all when
	/// another Animator with the same graph, clip set and skeleton already reported it.
	/// </summary>
	private void ReportDiagnostic(World world, Entity entity, ref Animator animator)
	{
		var diagnostic = animator.Diagnostic;
		if (_log is null || diagnostic is null || string.Equals(animator.ReportedDiagnostic, diagnostic, StringComparison.Ordinal))
		{
			return;
		}

		animator.ReportedDiagnostic = diagnostic;
		var failure = (animator.GraphAsset.NodeId, animator.ClipSetAsset.NodeId, animator.SkeletonAsset.NodeId, diagnostic);
		if (_reportedFailures.Add(failure) == false)
		{
			return;
		}

		var name = world.HasComponent<NameComponent>(entity) ? world.GetComponent<NameComponent>(entity).Name : entity.ToString();
		_log.Warning($"Animator on '{name}' cannot play: {diagnostic}");
	}

	/// <summary>
	/// Places one socket at its bone right away. Sockets otherwise follow when the animator is next evaluated, so one
	/// gameplay adds after that would be at its parent for a frame, along with whatever it holds.
	/// </summary>
	/// <returns>False when the entity has no <see cref="ExposedBone"/>, or its animator can't play or lacks the bone.</returns>
	public static bool PlaceSocket(World world, Entity socket)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (world.HasComponent<ExposedBone>(socket) == false)
		{
			return false;
		}

		ref var exposedBone = ref world.GetComponent<ExposedBone>(socket);
		var animatorEntity = exposedBone.AnimatorEntity;
		if (animatorEntity.IsValid == false || world.HasComponent<Animator>(animatorEntity) == false)
		{
			return false;
		}

		ref var animator = ref world.GetComponent<Animator>(animatorEntity);
		if (animator.TryPrepare() == false)
		{
			return false;
		}

		if (animator.HasPreviousPose == false)
		{
			// Not evaluated yet, so the socket starts at the bind pose.
			animator.Pose!.ComputeSkinningMatrices(animator.Skeleton!, animator.SkinningMatrices!);
		}

		return ApplyExposedBone(world, socket, ref exposedBone, in animator);
	}

	/// <summary>
	/// Copies model-space bone transforms onto the entities that opted into being sockets.
	/// </summary>
	internal static void ApplyExposedBones(World world)
	{
		foreach (var entry in world.View<ExposedBone>())
		{
			ref var exposedBone = ref entry.First;
			var animatorEntity = exposedBone.AnimatorEntity;
			if (animatorEntity.IsValid == false || world.HasComponent<Animator>(animatorEntity) == false)
			{
				continue;
			}

			ref var animator = ref world.GetComponent<Animator>(animatorEntity);
			if (animator.WasVisibilityCulled)
			{
				continue;
			}

			ApplyExposedBone(world, entry.Entity, ref exposedBone, in animator);
		}
	}

	private static bool ApplyExposedBone(World world, Entity socket, ref ExposedBone exposedBone, in Animator animator)
	{
		var skeleton = animator.Skeleton;
		var pose = animator.Pose;
		if (skeleton is null || pose is null)
		{
			return false;
		}

		if (exposedBone.BoneIndex < 0 || exposedBone.BoneIndex >= skeleton.BoneCount || skeleton.BoneNames[exposedBone.BoneIndex] != exposedBone.BoneName)
		{
			if (skeleton.TryGetBoneIndex(exposedBone.BoneName, out var resolved) == false)
			{
				return false;
			}

			exposedBone.BoneIndex = resolved;
		}

		var modelSpace = pose.GetModelSpaceMatrix(exposedBone.BoneIndex);
		if (Matrix4x4.Decompose(modelSpace, out var scale, out var rotation, out var translation) == false)
		{
			return false;
		}

		// The socket is parented to the animator entity, so the bone's model-space transform is
		// already the correct local transform relative to it.
		world.SetLocalTransform(socket, translation, rotation, scale);

		return true;
	}
}

/// <summary>Maintains renderable bind poses and sockets in the editor's authoring world.</summary>
public sealed class BindPoseAnimationSystem : IUpdate
{
	public WorldTag GetTag() => WorldTag.Authoring;

	public void Update(float deltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);
		using var profile = Profiling.FrameProfiler.Instance.Measure("Animation bind pose");

		foreach (var entry in world.View<Animator>())
		{
			ref var animator = ref entry.First;
			animator.TryPrepareBindPose();
		}

		AnimationSystem.ApplyExposedBones(world);
	}
}
