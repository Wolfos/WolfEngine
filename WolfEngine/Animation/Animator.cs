using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Animation;

/// <summary>What an <see cref="Animator"/> does while none of its meshes is visible to the main camera.</summary>
public enum AnimatorCullingMode
{
	/// <summary>
	/// Advance the clock only. No transition runs, curves keep their last values and markers are skipped, including on
	/// the frame the animator becomes visible again. The cheapest mode, for animators gameplay doesn't read.
	/// </summary>
	AdvanceClock,

	/// <summary>
	/// Keep what gameplay reads up to date: transitions run, and curves, markers and root motion are evaluated every
	/// frame, but no bone is sampled or skinned (see <see cref="AnimationGraphInstance.EvaluateGameplay"/>). For characters
	/// whose curves and markers drive gameplay, such as an enemy attacking from behind the camera.
	/// </summary>
	UpdateGameplay,

	/// <summary>Evaluate fully, visible or not: for gameplay that reads bone poses offscreen, such as weapon sweeps.</summary>
	AlwaysAnimate
}

/// <summary>One graph instance shared by every mesh on a character rig.</summary>
public struct Animator : IEntityComponent, IJsonOnDeserialized
{
	public AssetRef<Skeleton> SkeletonAsset;
	public AssetRef<AnimationGraph> GraphAsset;
	public AssetRef<AnimationSet> ClipSetAsset;

	/// <summary>What the animator does while it is offscreen.</summary>
	public AnimatorCullingMode Culling;

	[JsonIgnore] internal Skeleton? Skeleton;
	[JsonIgnore] internal AnimationGraph? Graph;
	[JsonIgnore] internal AnimationSet? ClipSet;
	[JsonIgnore] internal AnimationGraphInstance? GraphInstance;
	[JsonIgnore] internal Pose? Pose;
	[JsonIgnore] internal AnimationOutputBindings? Bindings;
	[JsonIgnore] internal Matrix4x4[]? SkinningMatrices;
	[JsonIgnore] internal Matrix4x4[]? PreviousSkinningMatrices;
	[JsonIgnore] internal bool HasPreviousPose;
	[JsonIgnore] internal bool WasVisibilityCulled;
	[JsonIgnore] internal bool BindPosePrepared;
	[JsonIgnore] internal uint PoseGeneration;
	[JsonIgnore] internal uint LastRenderedPoseGeneration;

	/// <summary>
	/// Set every frame by a <see cref="RootMotion"/> that reads this animator, and cleared by <see cref="AnimationSystem"/>
	/// when it evaluates, so an animator whose root motion moves a character is not culled off screen.
	/// </summary>
	[JsonIgnore] internal bool RootMotionRequested;
	[JsonIgnore] public string? Diagnostic { get; internal set; }

	/// <summary>The diagnostic last written to the log, so each failure is reported once rather than every frame.</summary>
	[JsonIgnore] internal string? ReportedDiagnostic;

	// The assets that last failed to compile together, so a failing Animator is not compiled again every frame.
	[JsonIgnore] private Skeleton? _failedSkeleton;
	[JsonIgnore] private AnimationGraph? _failedGraph;
	[JsonIgnore] private AnimationSet? _failedClips;

	private static readonly AnimationNode Rest = new() { Kind = AnimationNodeKind.BindPose };
	private static readonly AnimationNode RestOutput = new() { Kind = AnimationNodeKind.Output, Inputs = [Rest.Id] };
	private static readonly AnimationGraph RestGraph = new() { Nodes = [Rest, RestOutput], Output = RestOutput.Id };

	public static Animator Create(AssetRef<Skeleton> skeleton, AssetRef<AnimationGraph> graph, AssetRef<AnimationSet> clips = default) =>
		new() { SkeletonAsset = skeleton, GraphAsset = graph, ClipSetAsset = clips };

	[JsonIgnore] public AnimationGraphInstance? Instance => TryPrepare() ? GraphInstance : null;

	/// <summary>Prepare a static bind pose for an authoring world without compiling a graph.</summary>
	internal bool TryPrepareBindPose()
	{
		var skeleton = SkeletonAsset.IsValid ? SkeletonAsset.Asset : Skeleton;
		if (skeleton is null)
		{
			return false;
		}

		if (BindPosePrepared && ReferenceEquals(Skeleton, skeleton) && GraphInstance is null && Pose is not null &&
			SkinningMatrices?.Length == skeleton.BoneCount && PreviousSkinningMatrices?.Length == skeleton.BoneCount && HasPreviousPose)
		{
			return true;
		}

		var pose = new Pose(skeleton.BoneCount);
		pose.SetToBindPose(skeleton);
		var matrices = new Matrix4x4[skeleton.BoneCount];
		pose.ComputeSkinningMatrices(skeleton, matrices);

		Skeleton = skeleton;
		GraphInstance = null;
		Pose = pose;
		Bindings = null;
		SkinningMatrices = matrices;
		PreviousSkinningMatrices = (Matrix4x4[])matrices.Clone();
		HasPreviousPose = true;
		BindPosePrepared = true;
		PoseGeneration++;
		Diagnostic = null;
		return true;
	}

	internal bool TryPrepare()
	{
		var skeleton = SkeletonAsset.IsValid ? SkeletonAsset.Asset : Skeleton;
		var graph = GraphAsset.IsValid ? GraphAsset.Asset : Graph ?? RestGraph;
		var clips = ClipSetAsset.IsValid ? ClipSetAsset.Asset : ClipSet;
		if (skeleton is null || graph is null)
		{
			return false;
		}

		if (GraphInstance is not null && ReferenceEquals(Skeleton, skeleton) && ReferenceEquals(Graph, graph) && ReferenceEquals(ClipSet, clips))
		{
			return true;
		}

		if (Diagnostic is not null &&
		    ReferenceEquals(_failedSkeleton, skeleton) &&
		    ReferenceEquals(_failedGraph, graph) &&
		    ReferenceEquals(_failedClips, clips))
		{
			return false;
		}

		try
		{
			var program = AnimationGraphCompiler.GetOrCompile(graph, skeleton, clips, Resolve);
			var instance = program.CreateInstance();

			// Other clips for the same graph, such as those of the weapon a character just drew, don't start it over.
			var continues =
				GraphInstance is not null &&
				ReferenceEquals(Graph, graph) &&
				instance.ContinueFrom(GraphInstance);
			GraphInstance = instance;
			Skeleton = skeleton;
			Graph = graph;
			ClipSet = clips;
			Pose = GraphInstance.Output;
			if (continues)
			{
				// The same pose in a new instance, whose sockets need it in model space before the next evaluation.
				Pose.ComputeSkinningMatrices(skeleton, SkinningMatrices!);
			}
			else
			{
				SkinningMatrices = new Matrix4x4[skeleton.BoneCount];
				PreviousSkinningMatrices = new Matrix4x4[skeleton.BoneCount];
				HasPreviousPose = false;
				WasVisibilityCulled = false;
			}

			BindPosePrepared = false;
			Bindings = null;
			Diagnostic = null;
			_failedSkeleton = null;
			_failedGraph = null;
			_failedClips = null;
			return true;
		}
		catch (InvalidOperationException exception)
		{
			Diagnostic = exception.Message;
			_failedSkeleton = skeleton;
			_failedGraph = graph;
			_failedClips = clips;
			return false;
		}
	}

	internal static object? Resolve(Guid id, Type type) =>
		type == typeof(AnimationClip) ? AssetDatabase.GetInstance<AnimationClip>(id) :
		type == typeof(Skeleton) ? AssetDatabase.GetInstance<Skeleton>(id) :
		type == typeof(BoneMask) ? AssetDatabase.GetInstance<BoneMask>(id) : null;

	public void OnDeserialized()
	{
		Skeleton = null;
		Graph = null;
		ClipSet = null;
		GraphInstance = null;
		Pose = null;
		Bindings = null;
		SkinningMatrices = null;
		PreviousSkinningMatrices = null;
		HasPreviousPose = false;
		WasVisibilityCulled = false;
		BindPosePrepared = false;
		PoseGeneration = 0;
		LastRenderedPoseGeneration = 0;
		RootMotionRequested = false;
		Diagnostic = null;
		ReportedDiagnostic = null;
		_failedSkeleton = null;
		_failedGraph = null;
		_failedClips = null;
	}
}

/// <summary>
/// Marks a bone that should also exist as an entity, so gameplay can parent things to it — a weapon
/// in a hand, a camera on a head. Opt-in because the whole point of keeping the pose in a flat array
/// is that a character does not pay ECS transform costs for bones nobody attaches to.
/// </summary>
public struct ExposedBone : IEntityComponent
{
	/// <summary>Entity carrying the <see cref="Animator"/> whose skeleton this bone belongs to.</summary>
	public Entity AnimatorEntity;

	/// <summary>Resolved from <see cref="BoneName"/> on first use.</summary>
	public int BoneIndex;

	public string BoneName;

	public ExposedBone(Entity animatorEntity, string boneName)
	{
		AnimatorEntity = animatorEntity;
		BoneName = boneName ?? string.Empty;
		BoneIndex = -1;
	}
}
