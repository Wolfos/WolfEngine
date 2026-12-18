using System.Numerics;

namespace WolfEngine.Animation;

/// <summary>
/// A role a bone plays in a humanoid rig. The body comes first, from the pelvis up the spine to the head, then the arms
/// and legs, then the fingers, each finger a chain numbered from the hand out. Side-specific roles end in their side.
/// </summary>
public enum HumanoidBone
{
	Pelvis = 0,
	SpineLower = 1,
	SpineMiddle = 2,
	SpineUpper = 3,
	Neck = 4,
	Head = 5,
	Jaw = 6,
	EyeLeft = 7,
	EyeRight = 8,

	ClavicleLeft = 9,
	UpperArmLeft = 10,
	ForearmLeft = 11,
	HandLeft = 12,
	ClavicleRight = 13,
	UpperArmRight = 14,
	ForearmRight = 15,
	HandRight = 16,

	ThighLeft = 17,
	CalfLeft = 18,
	FootLeft = 19,
	ToeLeft = 20,
	ThighRight = 21,
	CalfRight = 22,
	FootRight = 23,
	ToeRight = 24,

	Thumb1Left = 25,
	Thumb2Left = 26,
	Thumb3Left = 27,
	Index1Left = 28,
	Index2Left = 29,
	Index3Left = 30,
	Middle1Left = 31,
	Middle2Left = 32,
	Middle3Left = 33,
	Ring1Left = 34,
	Ring2Left = 35,
	Ring3Left = 36,
	Pinky1Left = 37,
	Pinky2Left = 38,
	Pinky3Left = 39,

	Thumb1Right = 40,
	Thumb2Right = 41,
	Thumb3Right = 42,
	Index1Right = 43,
	Index2Right = 44,
	Index3Right = 45,
	Middle1Right = 46,
	Middle2Right = 47,
	Middle3Right = 48,
	Ring1Right = 49,
	Ring2Right = 50,
	Ring3Right = 51,
	Pinky1Right = 52,
	Pinky2Right = 53,
	Pinky3Right = 54
}

/// <summary>The fixed structure of a humanoid rig: which roles exist, which are required and how they nest.</summary>
internal static class HumanoidBones
{
	/// <summary>Number of <see cref="HumanoidBone"/> roles.</summary>
	public const int Count = 55;

	private const int FingerCount = 5;
	private const int BonesPerFinger = 3;

	private static readonly HumanoidBone[] RequiredRoles =
	[
		HumanoidBone.Pelvis,
		HumanoidBone.SpineLower,
		HumanoidBone.Head,
		HumanoidBone.UpperArmLeft,
		HumanoidBone.ForearmLeft,
		HumanoidBone.HandLeft,
		HumanoidBone.UpperArmRight,
		HumanoidBone.ForearmRight,
		HumanoidBone.HandRight,
		HumanoidBone.ThighLeft,
		HumanoidBone.CalfLeft,
		HumanoidBone.FootLeft,
		HumanoidBone.ThighRight,
		HumanoidBone.CalfRight,
		HumanoidBone.FootRight
	];

	private static readonly int[] Parents = CreateParents();

	/// <summary>
	/// The roles a humanoid rig must map: the pelvis, the lowest spine bone and the head, and each arm and leg down to its
	/// hand or foot. Retargeting needs these to carry a pose over at all.
	/// </summary>
	public static IReadOnlyList<HumanoidBone> Required => RequiredRoles;

	public static bool IsRequired(HumanoidBone role)
	{
		return Array.IndexOf(RequiredRoles, role) >= 0;
	}

	/// <summary>
	/// The role directly above <paramref name="role"/> in a full humanoid hierarchy, such as Neck above Head and
	/// SpineUpper above Neck; false for Pelvis. A rig that leaves the parent unmapped nests the role under the parent's
	/// own parent instead.
	/// </summary>
	public static bool TryGetParent(HumanoidBone role, out HumanoidBone parent)
	{
		var index = Parents[(int)role];
		parent = index >= 0 ? (HumanoidBone)index : default;

		return index >= 0;
	}

	/// <summary>Reads a role by its <see cref="HumanoidBone"/> name, ignoring case.</summary>
	public static bool TryParse(string? name, out HumanoidBone role)
	{
		role = default;
		if (string.IsNullOrWhiteSpace(name))
		{
			return false;
		}

		// Enum.TryParse also reads numbers and comma-separated combinations; neither names a role.
		if (name.All(char.IsLetterOrDigit) == false || char.IsLetter(name[0]) == false)
		{
			return false;
		}

		return Enum.TryParse(name, ignoreCase: true, out role) && Enum.IsDefined(role);
	}

	private static int[] CreateParents()
	{
		var parents = new int[Count];
		Set(HumanoidBone.Pelvis, null);
		Set(HumanoidBone.SpineLower, HumanoidBone.Pelvis);
		Set(HumanoidBone.SpineMiddle, HumanoidBone.SpineLower);
		Set(HumanoidBone.SpineUpper, HumanoidBone.SpineMiddle);
		Set(HumanoidBone.Neck, HumanoidBone.SpineUpper);
		Set(HumanoidBone.Head, HumanoidBone.Neck);
		Set(HumanoidBone.Jaw, HumanoidBone.Head);
		Set(HumanoidBone.EyeLeft, HumanoidBone.Head);
		Set(HumanoidBone.EyeRight, HumanoidBone.Head);

		SetArm(HumanoidBone.ClavicleLeft);
		SetArm(HumanoidBone.ClavicleRight);
		SetLeg(HumanoidBone.ThighLeft);
		SetLeg(HumanoidBone.ThighRight);

		for (var finger = 0; finger < FingerCount; finger++)
		{
			SetFinger(HumanoidBone.Thumb1Left + finger * BonesPerFinger, HumanoidBone.HandLeft);
			SetFinger(HumanoidBone.Thumb1Right + finger * BonesPerFinger, HumanoidBone.HandRight);
		}

		return parents;

		void Set(HumanoidBone role, HumanoidBone? parent)
		{
			parents[(int)role] = parent.HasValue ? (int)parent.Value : -1;
		}

		// Clavicle, upper arm, forearm and hand are consecutive roles.
		void SetArm(HumanoidBone clavicle)
		{
			Set(clavicle, HumanoidBone.SpineUpper);
			Set(clavicle + 1, clavicle);
			Set(clavicle + 2, clavicle + 1);
			Set(clavicle + 3, clavicle + 2);
		}

		// Thigh, calf, foot and toe are consecutive roles.
		void SetLeg(HumanoidBone thigh)
		{
			Set(thigh, HumanoidBone.Pelvis);
			Set(thigh + 1, thigh);
			Set(thigh + 2, thigh + 1);
			Set(thigh + 3, thigh + 2);
		}

		void SetFinger(HumanoidBone first, HumanoidBone hand)
		{
			Set(first, hand);
			Set(first + 1, first);
			Set(first + 2, first + 1);
		}
	}
}

/// <summary>The outcome of <see cref="HumanoidRig.Build"/>: the role mapping as bone indices, or why it is not valid.</summary>
public sealed class HumanoidRigBuildResult
{
	internal HumanoidRigBuildResult(int[]? boneIndices, List<string> errors, List<string> warnings)
	{
		BoneIndices = boneIndices;
		Errors = errors;
		Warnings = warnings;
	}

	/// <summary>The result for a skeleton with no humanoid mapping at all: no rig, and nothing wrong.</summary>
	public static HumanoidRigBuildResult None => new(null, [], []);

	/// <summary>
	/// The bone index per <see cref="HumanoidBone"/> role, -1 where a role is unmapped, ready to pass to
	/// <see cref="Skeleton"/>; null when <see cref="Errors"/> is not empty, or for <see cref="None"/>.
	/// </summary>
	public int[]? BoneIndices { get; }

	/// <summary>Why the mapping does not describe a humanoid: missing required roles, unknown bones, broken nesting.</summary>
	public List<string> Errors { get; }

	/// <summary>Entries that were ignored, such as role names that are not <see cref="HumanoidBone"/> roles.</summary>
	public List<string> Warnings { get; }

	public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Which bone of a <see cref="Skeleton"/> plays each <see cref="HumanoidBone"/> role. Two skeletons that both have
/// one can share clips, clip sets and bone masks through humanoid retargeting, whatever their bone names,
/// proportions and bone orientations.
/// </summary>
/// <remarks>
/// <para>
/// A valid rig maps every required role, uses each bone for at most one role, and nests
/// every mapped role's bone below the bone of its nearest mapped parent role.
/// </para>
/// <para>
/// Retargeting carries each role's rotation away from the rig's reference pose (<see cref="ReferencePoseLocal"/>), so
/// two rigs should share the same reference pose, normally a T-pose facing +Z. A rig given none uses the skeleton's
/// bind pose. A character whose bind pose is not a T-pose, such as a model bound in an A-pose or a prefab saved
/// mid-animation, needs its T-pose as the reference pose.
/// </para>
/// </remarks>
public sealed class HumanoidRig
{
	private readonly int[] _boneIndices;
	private readonly int[] _rolesByBone;
	private readonly BoneTransform[]? _referencePoseLocal;

	private HumanoidRig(int[] boneIndices, int boneCount, BoneTransform[]? referencePoseLocal)
	{
		_boneIndices = boneIndices;
		_referencePoseLocal = referencePoseLocal;
		_rolesByBone = new int[boneCount];
		Array.Fill(_rolesByBone, -1);
		for (var role = 0; role < boneIndices.Length; role++)
		{
			if (boneIndices[role] >= 0)
			{
				_rolesByBone[boneIndices[role]] = role;
				MappedCount++;
			}
		}
	}

	/// <summary>The bone index per <see cref="HumanoidBone"/> role, -1 where a role is unmapped.</summary>
	public IReadOnlyList<int> BoneIndices => _boneIndices;

	/// <summary>Number of roles mapped to a bone.</summary>
	public int MappedCount { get; }

	/// <summary>
	/// The pose retargeting measures this rig's animation from, as a local transform per bone of the skeleton, normally a
	/// T-pose facing +Z; null when the skeleton's bind pose is the reference pose. Only the reference rotations of mapped
	/// bones and their ancestors, and the reference positions down to the hips and legs, are used.
	/// </summary>
	public IReadOnlyList<BoneTransform>? ReferencePoseLocal => _referencePoseLocal;

	/// <summary>The bone playing <paramref name="role"/>, or -1 when the rig leaves it unmapped.</summary>
	public int GetBoneIndex(HumanoidBone role)
	{
		return _boneIndices[(int)role];
	}

	/// <summary>The role <paramref name="boneIndex"/> plays; false for a bone that plays none.</summary>
	public bool TryGetRole(int boneIndex, out HumanoidBone role)
	{
		var index = boneIndex >= 0 && boneIndex < _rolesByBone.Length ? _rolesByBone[boneIndex] : -1;
		role = index >= 0 ? (HumanoidBone)index : default;

		return index >= 0;
	}

	/// <summary>
	/// The role of <paramref name="role"/>'s nearest mapped ancestor, skipping parents the rig leaves unmapped; false
	/// for Pelvis.
	/// </summary>
	public bool TryGetMappedParent(HumanoidBone role, out HumanoidBone parent)
	{
		var current = role;
		while (HumanoidBones.TryGetParent(current, out parent))
		{
			if (_boneIndices[(int)parent] >= 0)
			{
				return true;
			}

			current = parent;
		}

		return false;
	}

	/// <summary>
	/// Resolves a mapping from role names (<see cref="HumanoidBone"/> names) to bone
	/// names against a skeleton's bones, and checks that it describes a humanoid. Entries with an empty bone name are
	/// unmapped roles.
	/// </summary>
	/// <param name="boneNames">The skeleton's bone names. A duplicated name resolves to its first bone, as clips do.</param>
	/// <param name="parentIndices">The skeleton's parent index per bone, -1 for a root.</param>
	/// <param name="bonesByRole">Bone name by role name.</param>
	public static HumanoidRigBuildResult Build(
		IReadOnlyList<string> boneNames,
		IReadOnlyList<int> parentIndices,
		IReadOnlyDictionary<string, string> bonesByRole)
	{
		ArgumentNullException.ThrowIfNull(boneNames);
		ArgumentNullException.ThrowIfNull(parentIndices);
		ArgumentNullException.ThrowIfNull(bonesByRole);

		var errors = new List<string>();
		var warnings = new List<string>();
		var bonesByName = new Dictionary<string, int>(boneNames.Count, StringComparer.Ordinal);
		for (var i = 0; i < boneNames.Count; i++)
		{
			bonesByName.TryAdd(boneNames[i], i);
		}

		var boneIndices = new int[HumanoidBones.Count];
		Array.Fill(boneIndices, -1);
		foreach (var (roleName, boneName) in bonesByRole.OrderBy(entry => entry.Key, StringComparer.Ordinal))
		{
			if (HumanoidBones.TryParse(roleName, out var role) == false)
			{
				warnings.Add($"'{roleName}' is not a humanoid role; it was ignored.");
				continue;
			}

			if (string.IsNullOrEmpty(boneName))
			{
				continue;
			}

			if (boneIndices[(int)role] >= 0)
			{
				errors.Add($"{role} is mapped twice.");
				continue;
			}

			if (bonesByName.TryGetValue(boneName, out var bone) == false)
			{
				errors.Add($"{role} maps to '{boneName}', which is not a bone of the skeleton.");
				continue;
			}

			boneIndices[(int)role] = bone;
		}

		Validate(boneIndices, boneNames, parentIndices, errors);

		return new HumanoidRigBuildResult(errors.Count == 0 ? boneIndices : null, errors, warnings);
	}

	/// <summary>Creates the rig for a skeleton from a validated bone index per role.</summary>
	/// <param name="referencePoseLocal">
	/// The rig's reference pose, a local transform per bone; null or empty when the bind pose is the reference pose.
	/// </param>
	/// <exception cref="ArgumentException">
	/// The indices do not describe a valid humanoid rig of the skeleton, or the reference pose is not one transform per bone.
	/// </exception>
	internal static HumanoidRig Create(
		int[] boneIndices,
		IReadOnlyList<string> boneNames,
		IReadOnlyList<int> parentIndices,
		BoneTransform[]? referencePoseLocal = null)
	{
		if (boneIndices.Length != HumanoidBones.Count)
		{
			throw new ArgumentException(
				$"A humanoid rig needs a bone index for each of the {HumanoidBones.Count} roles, but has {boneIndices.Length}.",
				nameof(boneIndices));
		}

		for (var role = 0; role < boneIndices.Length; role++)
		{
			if (boneIndices[role] < -1 || boneIndices[role] >= boneNames.Count)
			{
				throw new ArgumentException(
					$"Humanoid role {(HumanoidBone)role} has bone index {boneIndices[role]}, outside the skeleton's {boneNames.Count} bones.",
					nameof(boneIndices));
			}
		}

		var errors = new List<string>();
		Validate(boneIndices, boneNames, parentIndices, errors);
		if (errors.Count > 0)
		{
			throw new ArgumentException($"The humanoid rig is not valid: {string.Join(" ", errors)}", nameof(boneIndices));
		}

		BoneTransform[]? reference = null;
		if (referencePoseLocal is { Length: > 0 })
		{
			if (referencePoseLocal.Length != boneNames.Count)
			{
				throw new ArgumentException(
					$"A humanoid reference pose needs a transform for each of the skeleton's {boneNames.Count} bones, but has {referencePoseLocal.Length}.",
					nameof(referencePoseLocal));
			}

			reference = new BoneTransform[referencePoseLocal.Length];
			for (var i = 0; i < reference.Length; i++)
			{
				var bone = referencePoseLocal[i];
				var rotation = bone.Rotation.LengthSquared() > 0
					? Quaternion.Normalize(bone.Rotation)
					: Quaternion.Identity;
				reference[i] = new BoneTransform(bone.Position, rotation, bone.Scale);
			}
		}

		return new HumanoidRig((int[])boneIndices.Clone(), boneNames.Count, reference);
	}

	/// <summary>
	/// Maps a bone of <paramref name="from"/> to <paramref name="to"/>: through its humanoid role when both skeletons
	/// map that role, otherwise by name. Returns -1 when neither finds a bone.
	/// </summary>
	public static int MapBone(Skeleton from, int fromBone, Skeleton to)
	{
		ArgumentNullException.ThrowIfNull(from);
		ArgumentNullException.ThrowIfNull(to);
		if (fromBone < 0 || fromBone >= from.BoneCount)
		{
			return -1;
		}

		if (from.Humanoid is { } source &&
		    to.Humanoid is { } target &&
		    source.TryGetRole(fromBone, out var role) &&
		    target.GetBoneIndex(role) >= 0)
		{
			return target.GetBoneIndex(role);
		}

		return to.TryGetBoneIndex(from.BoneNames[fromBone], out var named) ? named : -1;
	}

	private static void Validate(
		int[] boneIndices,
		IReadOnlyList<string> boneNames,
		IReadOnlyList<int> parentIndices,
		List<string> errors)
	{
		var missing = HumanoidBones.Required
			.Where(role => boneIndices[(int)role] < 0)
			.ToList();
		if (missing.Count > 0)
		{
			errors.Add($"Required roles are unmapped: {string.Join(", ", missing)}.");
		}

		var rolesByBone = new Dictionary<int, HumanoidBone>();
		for (var role = 0; role < boneIndices.Length; role++)
		{
			var bone = boneIndices[role];
			if (bone < 0)
			{
				continue;
			}

			if (rolesByBone.TryAdd(bone, (HumanoidBone)role) == false)
			{
				errors.Add($"Bone '{boneNames[bone]}' plays both {rolesByBone[bone]} and {(HumanoidBone)role}.");
			}
		}

		for (var role = 0; role < boneIndices.Length; role++)
		{
			var bone = boneIndices[role];
			if (bone < 0)
			{
				continue;
			}

			// The nearest mapped parent role must be an ancestor bone; retargeting walks the hierarchy in that order.
			var parentRole = (HumanoidBone)role;
			var parentBone = -1;
			while (HumanoidBones.TryGetParent(parentRole, out parentRole))
			{
				parentBone = boneIndices[(int)parentRole];
				if (parentBone >= 0)
				{
					break;
				}
			}

			if (parentBone < 0 || parentBone == bone)
			{
				continue;
			}

			if (IsAncestor(parentIndices, parentBone, bone) == false)
			{
				errors.Add(
					$"{(HumanoidBone)role} ('{boneNames[bone]}') is not below {parentRole} ('{boneNames[parentBone]}') in the skeleton.");
			}
		}
	}

	private static bool IsAncestor(IReadOnlyList<int> parentIndices, int ancestor, int bone)
	{
		for (var parent = parentIndices[bone]; parent >= 0; parent = parentIndices[parent])
		{
			if (parent == ancestor)
			{
				return true;
			}
		}

		return false;
	}
}
