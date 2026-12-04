using System.Numerics;
using System.Runtime.CompilerServices;

namespace WolfEngine.Animation;

/// <summary>
/// Transfers poses from one humanoid skeleton to another, so clips, clip sets and bone masks made for one character
/// play on a character with other bone names, proportions and bone orientations. Built once per pair of skeletons by
/// <see cref="Get"/>; <see cref="Apply"/> is then bounded by the number of mapped roles and does not allocate.
/// </summary>
/// <remarks>
/// <para>
/// Each role both skeletons map is carried over as a model-space rotation relative to the rig's reference pose
/// (<see cref="HumanoidRig.ReferencePoseLocal"/>, or the bind pose for a rig without one): the source bone's rotation
/// away from its reference orientation, in the source's model space, is applied to the target bone's reference
/// orientation in the target's model space, and the target's local rotations are then derived down its own hierarchy.
/// A bone's own axis convention therefore does not matter, and a limb that points somewhere in the source points the
/// same way in the target, provided both skeletons' reference poses are the same pose (normally a T-pose facing +Z).
/// A difference between the reference poses carries through as a constant offset, which is why a skeleton bound in an
/// A-pose or saved mid-animation needs its T-pose as its reference pose.
/// </para>
/// <para>
/// Only the hips move: their displacement from where they are in the reference pose, in model space, is scaled by
/// <see cref="RootMotionScale"/>. Every other bone keeps the target's bind position and scale, so the target keeps its
/// proportions. A target bone without a role both skeletons map, such as the ankle of a digitigrade leg between the
/// lower leg and the foot, takes its reference rotation when a paired bone is below it, and otherwise keeps its bind
/// local transform, as props, tails and twist bones do; either way it follows its parent. Non-bone transforms and scalar
/// values, including named curves, pass through unchanged.
/// </para>
/// </remarks>
public sealed class HumanoidRetarget
{
	private const float MinimumLength = 1e-4f;

	private static readonly ConditionalWeakTable<Skeleton, ConditionalWeakTable<Skeleton, HumanoidRetarget>> Cache = new();

	/// <summary>Source bones whose model-space rotation is read: the paired bones and their ancestors, ascending.</summary>
	private readonly int[] _sourceBones;

	/// <summary>Target bones written or passed through: the paired bones and their ancestors, ascending, so parents come first.</summary>
	private readonly int[] _targetBones;

	/// <summary>Per entry of <see cref="_targetBones"/>: the source bone playing the same role, or -1 for an unpaired ancestor.</summary>
	private readonly int[] _sourceBoneOfTarget;

	/// <summary>
	/// Per entry of <see cref="_targetBones"/>: for a paired bone, the inverse of the source bone's reference model rotation
	/// followed by the target bone's, so the target's model rotation is the source's times this; for an unpaired
	/// ancestor, its reference local rotation.
	/// </summary>
	private readonly Quaternion[] _rotationOffsets;

	/// <summary>The source's hips and their ancestors, root first: each entry is the parent of the next.</summary>
	private readonly int[] _sourceHipsChain;

	private readonly int _targetHips;

	/// <summary>Where the source's hips are in its reference pose, in its model space.</summary>
	private readonly Vector3 _sourceReferenceHips;

	/// <summary>Where the target's hips are in its reference pose, in its model space.</summary>
	private readonly Vector3 _targetReferenceHips;

	/// <summary>From the target's model space into its hips' parent space, which holds still while a pose plays.</summary>
	private readonly Matrix4x4 _targetHipsParentInverse;

	private HumanoidRetarget(Skeleton source, Skeleton target)
	{
		if (CanRetarget(source, target, out var reason) == false)
		{
			throw new InvalidOperationException(reason);
		}

		Source = source;
		Target = target;
		var sourceRig = source.Humanoid!;
		var targetRig = target.Humanoid!;
		var sourceReferencePose = ReferencePose(source);
		var targetReferencePose = ReferencePose(target);
		var sourceReference = ModelMatrices(source.ParentIndices, sourceReferencePose);
		var targetReference = ModelMatrices(target.ParentIndices, targetReferencePose);
		var sourceReferenceRotations = ModelRotations(source.ParentIndices, sourceReferencePose);
		var targetReferenceRotations = ModelRotations(target.ParentIndices, targetReferencePose);

		// Pair the roles both rigs map.
		var sourceOfTarget = new Dictionary<int, int>();
		for (var role = 0; role < HumanoidBones.Count; role++)
		{
			var sourceBone = sourceRig.GetBoneIndex((HumanoidBone)role);
			var targetBone = targetRig.GetBoneIndex((HumanoidBone)role);
			if (sourceBone < 0 || targetBone < 0)
			{
				continue;
			}

			sourceOfTarget.Add(targetBone, sourceBone);
		}

		PairedRoleCount = sourceOfTarget.Count;
		_sourceBones = WithAncestors(source, sourceOfTarget.Values);
		_targetBones = WithAncestors(target, sourceOfTarget.Keys);
		_sourceBoneOfTarget = new int[_targetBones.Length];
		_rotationOffsets = new Quaternion[_targetBones.Length];
		for (var i = 0; i < _targetBones.Length; i++)
		{
			var targetBone = _targetBones[i];
			if (sourceOfTarget.TryGetValue(targetBone, out var sourceBone))
			{
				_sourceBoneOfTarget[i] = sourceBone;
				_rotationOffsets[i] = Quaternion.Normalize(
					Quaternion.Conjugate(sourceReferenceRotations[sourceBone]) * targetReferenceRotations[targetBone]);
			}
			else
			{
				_sourceBoneOfTarget[i] = -1;
				_rotationOffsets[i] = Quaternion.Normalize(targetReferencePose[targetBone].Rotation);
			}
		}

		var sourceHips = sourceRig.GetBoneIndex(HumanoidBone.Hips);
		_targetHips = targetRig.GetBoneIndex(HumanoidBone.Hips);
		_sourceHipsChain = WithAncestors(source, [sourceHips]);
		_sourceReferenceHips = sourceReference[sourceHips].Translation;
		_targetReferenceHips = targetReference[_targetHips].Translation;

		// The hips' ancestors are unpaired, so they hold their reference rotations while the pose plays.
		var targetPlaying = PlayingRest(target);
		var targetHipsParent = target.ParentIndices[_targetHips];
		_targetHipsParentInverse = Matrix4x4.Identity;
		if (targetHipsParent >= 0 &&
		    Matrix4x4.Invert(targetPlaying[targetHipsParent], out var inverse))
		{
			_targetHipsParentInverse = inverse;
		}

		RootMotionScale = MeasureScale(sourceRig, targetRig, sourceReference, targetReference);
	}

	/// <summary>The skeleton poses are read from: the one the clips were made for.</summary>
	public Skeleton Source { get; }

	/// <summary>The skeleton poses are written for: the one being drawn.</summary>
	public Skeleton Target { get; }

	/// <summary>Number of humanoid roles both skeletons map, whose rotations carry over.</summary>
	public int PairedRoleCount { get; }

	/// <summary>
	/// The target's size relative to the source: the ratio of their hips heights in model space in their reference poses,
	/// or of their leg lengths when a hips height is not positive. Hips displacement is scaled by it. Root motion recorded on the
	/// source, such as the <c>RootMotion.VelocityX</c>, <c>VelocityY</c> and <c>VelocityZ</c> curves, is in the source's
	/// units: multiply it by this to move the target. Rotation rates such as <c>RootMotion.YawRate</c> need no scaling.
	/// </summary>
	public float RootMotionScale { get; }

	/// <summary>
	/// The transfer from <paramref name="source"/> to <paramref name="target"/>, built on first use and shared for as
	/// long as both skeletons live.
	/// </summary>
	/// <exception cref="InvalidOperationException">Either skeleton has no humanoid description.</exception>
	public static HumanoidRetarget Get(Skeleton source, Skeleton target)
	{
		ArgumentNullException.ThrowIfNull(source);
		ArgumentNullException.ThrowIfNull(target);

		var perTarget = Cache.GetValue(source, static _ => new ConditionalWeakTable<Skeleton, HumanoidRetarget>());
		if (perTarget.TryGetValue(target, out var cached))
		{
			return cached;
		}

		var created = new HumanoidRetarget(source, target);

		// Another thread may have built the same transfer; either instance is equivalent.
		return perTarget.GetValue(target, _ => created);
	}

	/// <summary>Whether poses of <paramref name="source"/> can play on <paramref name="target"/>, and why not.</summary>
	public static bool CanRetarget(Skeleton source, Skeleton target, out string reason)
	{
		ArgumentNullException.ThrowIfNull(source);
		ArgumentNullException.ThrowIfNull(target);

		if (source.Humanoid is not null && target.Humanoid is not null)
		{
			reason = string.Empty;
			return true;
		}

		var missing = source.Humanoid is null && target.Humanoid is null
			? $"neither '{source.Name}' nor '{target.Name}' has one"
			: $"'{(source.Humanoid is null ? source.Name : target.Name)}' has none";
		reason = $"Animation made for skeleton '{source.Name}' plays on skeleton '{target.Name}' only through humanoid " +
		         $"retargeting, which needs a humanoid description on both, and {missing}.";

		return false;
	}

	/// <summary>Creates the working memory <see cref="Apply"/> needs. Keep one per pose user; do not share it between threads.</summary>
	public HumanoidRetargetScratch CreateScratch()
	{
		return new HumanoidRetargetScratch(Source.BoneCount, Target.BoneCount);
	}

	/// <summary>
	/// Writes the pose of <see cref="Source"/> in <paramref name="source"/> to <paramref name="destination"/> as a pose
	/// of <see cref="Target"/>. Non-bone transforms and scalar values are copied unchanged.
	/// </summary>
	public void Apply(Pose source, Pose destination, HumanoidRetargetScratch scratch)
	{
		ArgumentNullException.ThrowIfNull(source);
		ArgumentNullException.ThrowIfNull(destination);
		ArgumentNullException.ThrowIfNull(scratch);
		if (source.BoneCount < Source.BoneCount ||
		    destination.BoneCount < Target.BoneCount ||
		    scratch.SourceRotations.Length < Source.BoneCount ||
		    scratch.TargetRotations.Length < Target.BoneCount)
		{
			throw new ArgumentException(
				$"Retargeting '{Source.Name}' to '{Target.Name}' needs poses and scratch sized for both skeletons.");
		}

		// Model-space rotation of every source bone a paired role reads, parents first.
		var sourceParents = Source.ParentIndices;
		var sourceRotations = scratch.SourceRotations;
		foreach (var bone in _sourceBones)
		{
			var parent = sourceParents[bone];
			var local = source.Bones[bone].Rotation;
			sourceRotations[bone] = parent >= 0 ? sourceRotations[parent] * local : local;
		}

		// Everything starts at the target's bind pose; paired bones then take the source's rotation away from its reference pose.
		Array.Copy(Target.BindPoseLocal, destination.Bones, Target.BoneCount);
		var targetParents = Target.ParentIndices;
		var targetRotations = scratch.TargetRotations;
		for (var i = 0; i < _targetBones.Length; i++)
		{
			var bone = _targetBones[i];
			var parent = targetParents[bone];
			var parentRotation = parent >= 0 ? targetRotations[parent] : Quaternion.Identity;
			var sourceBone = _sourceBoneOfTarget[i];
			if (sourceBone < 0)
			{
				targetRotations[bone] = parentRotation * _rotationOffsets[i];
				destination.Bones[bone].Rotation = _rotationOffsets[i];
				continue;
			}

			var model = sourceRotations[sourceBone] * _rotationOffsets[i];
			targetRotations[bone] = model;
			destination.Bones[bone].Rotation = Quaternion.Normalize(Quaternion.Conjugate(parentRotation) * model);
		}

		// The hips carry the body's displacement, scaled to the target's size. Their ancestors are unpaired and hold still.
		var sourceHips = Matrix4x4.Identity;
		foreach (var bone in _sourceHipsChain)
		{
			sourceHips = source.Bones[bone].ToMatrix() * sourceHips;
		}

		var targetHips = _targetReferenceHips + (sourceHips.Translation - _sourceReferenceHips) * RootMotionScale;
		destination.Bones[_targetHips].Position = Vector3.Transform(targetHips, _targetHipsParentInverse);

		Array.Copy(source.Transforms, destination.Transforms, Math.Min(source.Transforms.Length, destination.Transforms.Length));
		Array.Copy(source.Values, destination.Values, Math.Min(source.Values.Length, destination.Values.Length));
	}

	/// <summary>The pose a skeleton's animation is measured from: its rig's reference pose, or its bind pose.</summary>
	private static IReadOnlyList<BoneTransform> ReferencePose(Skeleton skeleton)
	{
		return skeleton.Humanoid?.ReferencePoseLocal ?? skeleton.BindPoseLocal;
	}

	/// <summary>
	/// Where the target's bones are while a pose plays, before the paired bones turn: each bone at its bind transform,
	/// with the unpaired ancestors of paired bones turned to their reference rotations, as <see cref="Apply"/> writes them.
	/// </summary>
	private Matrix4x4[] PlayingRest(Skeleton target)
	{
		var reference = ReferencePose(target);
		var pose = (BoneTransform[])target.BindPoseLocal.Clone();
		for (var i = 0; i < _targetBones.Length; i++)
		{
			if (_sourceBoneOfTarget[i] < 0)
			{
				var bone = _targetBones[i];
				pose[bone].Rotation = Quaternion.Normalize(reference[bone].Rotation);
			}
		}

		return ModelMatrices(target.ParentIndices, pose);
	}

	/// <summary>Each bone's rotation in model space, without the scale a matrix would mix in.</summary>
	private static Quaternion[] ModelRotations(int[] parentIndices, IReadOnlyList<BoneTransform> pose)
	{
		var rotations = new Quaternion[parentIndices.Length];
		for (var i = 0; i < rotations.Length; i++)
		{
			var parent = parentIndices[i];
			var local = Quaternion.Normalize(pose[i].Rotation);
			rotations[i] = parent >= 0 ? rotations[parent] * local : local;
		}

		return rotations;
	}

	private static Matrix4x4[] ModelMatrices(int[] parentIndices, IReadOnlyList<BoneTransform> pose)
	{
		var matrices = new Matrix4x4[parentIndices.Length];
		for (var i = 0; i < matrices.Length; i++)
		{
			var parent = parentIndices[i];
			var local = pose[i].ToMatrix();
			matrices[i] = parent >= 0 ? local * matrices[parent] : local;
		}

		return matrices;
	}

	/// <summary>The given bones and all their ancestors, ascending, which puts every parent before its children.</summary>
	private static int[] WithAncestors(Skeleton skeleton, IEnumerable<int> bones)
	{
		var set = new HashSet<int>();
		foreach (var bone in bones)
		{
			var current = bone;
			while (current >= 0 && set.Add(current))
			{
				current = skeleton.ParentIndices[current];
			}
		}

		var sorted = set.ToArray();
		Array.Sort(sorted);

		return sorted;
	}

	private static float MeasureScale(
		HumanoidRig sourceRig,
		HumanoidRig targetRig,
		Matrix4x4[] sourceReference,
		Matrix4x4[] targetReference)
	{
		var sourceHeight = sourceReference[sourceRig.GetBoneIndex(HumanoidBone.Hips)].Translation.Y;
		var targetHeight = targetReference[targetRig.GetBoneIndex(HumanoidBone.Hips)].Translation.Y;
		if (sourceHeight > MinimumLength && targetHeight > MinimumLength)
		{
			return targetHeight / sourceHeight;
		}

		var sourceLeg = LegLength(sourceRig, sourceReference);
		var targetLeg = LegLength(targetRig, targetReference);
		if (sourceLeg > MinimumLength && targetLeg > MinimumLength)
		{
			return targetLeg / sourceLeg;
		}

		return 1;
	}

	private static float LegLength(HumanoidRig rig, Matrix4x4[] pose)
	{
		var upper = pose[rig.GetBoneIndex(HumanoidBone.LeftUpperLeg)].Translation;
		var lower = pose[rig.GetBoneIndex(HumanoidBone.LeftLowerLeg)].Translation;
		var foot = pose[rig.GetBoneIndex(HumanoidBone.LeftFoot)].Translation;

		return Vector3.Distance(upper, lower) + Vector3.Distance(lower, foot);
	}
}

/// <summary>Working memory for <see cref="HumanoidRetarget.Apply"/>, from <see cref="HumanoidRetarget.CreateScratch"/>.</summary>
public sealed class HumanoidRetargetScratch
{
	internal HumanoidRetargetScratch(int sourceBoneCount, int targetBoneCount)
	{
		SourceRotations = new Quaternion[sourceBoneCount];
		TargetRotations = new Quaternion[targetBoneCount];
	}

	internal Quaternion[] SourceRotations { get; }

	internal Quaternion[] TargetRotations { get; }
}
