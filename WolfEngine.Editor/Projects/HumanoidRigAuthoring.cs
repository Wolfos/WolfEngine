using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

/// <summary>What <see cref="HumanoidRigAuthoring.SetMapping"/> did.</summary>
/// <param name="Changed">Whether the mapping differed from the stored one, so it was written and the model reimported.</param>
/// <param name="IsHumanoid">Whether the stored mapping describes a humanoid, so the skeleton now has a <see cref="Skeleton.Humanoid"/> rig.</param>
/// <param name="Errors">Why the mapping does not describe a humanoid; it is stored anyway, so it can be completed later.</param>
/// <param name="Warnings">Entries that were left out, such as names that are not humanoid roles.</param>
public sealed record HumanoidRigAuthoringResult(
	bool Changed,
	bool IsHumanoid,
	IReadOnlyList<string> Errors,
	IReadOnlyList<string> Warnings);

/// <summary>
/// Reads and writes the humanoid description of an imported skeleton. The description is authored in the import
/// settings of the model the skeleton comes from (<see cref="ModelImportSettings.HumanoidRigs"/>), so it survives
/// reimport, and compiled into the skeleton when the model imports.
/// </summary>
public static class HumanoidRigAuthoring
{
	/// <summary>The humanoid rig the import settings give a skeleton sub-asset; <see cref="HumanoidRigBuildResult.None"/> when they describe none.</summary>
	/// <param name="settings">The import settings of the skeleton's model.</param>
	/// <param name="nodeKey">The skeleton's sub-asset key, such as <c>skeleton:0</c>.</param>
	public static HumanoidRigBuildResult Compile(
		ModelImportSettings settings,
		string nodeKey,
		IReadOnlyList<string> boneNames,
		IReadOnlyList<int> parentIndices)
	{
		ArgumentNullException.ThrowIfNull(settings);
		ArgumentNullException.ThrowIfNull(nodeKey);

		if (settings.HumanoidRigs is null ||
		    settings.HumanoidRigs.TryGetValue(nodeKey, out var rig) == false ||
		    rig?.Bones is null ||
		    rig.Bones.Count == 0)
		{
			return HumanoidRigBuildResult.None;
		}

		return HumanoidRig.Build(boneNames, parentIndices, rig.Bones);
	}

	/// <summary>
	/// The reference pose the import settings give a skeleton sub-asset's humanoid rig, a local transform per bone, with
	/// the bind transform for every bone the stored pose leaves out; empty when they store none, so the bind pose is the
	/// reference pose. Stored bones the skeleton does not have are ignored.
	/// </summary>
	/// <param name="settings">The import settings of the skeleton's model.</param>
	/// <param name="nodeKey">The skeleton's sub-asset key, such as <c>skeleton:0</c>.</param>
	public static BoneTransform[] CompileReferencePose(
		ModelImportSettings settings,
		string nodeKey,
		IReadOnlyList<string> boneNames,
		IReadOnlyList<BoneTransform> bindPoseLocal)
	{
		ArgumentNullException.ThrowIfNull(settings);
		ArgumentNullException.ThrowIfNull(nodeKey);
		ArgumentNullException.ThrowIfNull(boneNames);
		ArgumentNullException.ThrowIfNull(bindPoseLocal);

		if (settings.HumanoidRigs is null ||
		    settings.HumanoidRigs.TryGetValue(nodeKey, out var rig) == false ||
		    rig?.ReferencePose is null ||
		    rig.ReferencePose.Count == 0)
		{
			return [];
		}

		var pose = bindPoseLocal.ToArray();
		var found = 0;
		for (var i = 0; i < boneNames.Count; i++)
		{
			if (rig.ReferencePose.TryGetValue(boneNames[i], out var bone) == false ||
			    TryRead(bone, out var transform) == false)
			{
				continue;
			}

			pose[i] = transform;
			found++;
		}

		return found > 0 ? pose : [];
	}

	/// <summary>The stored mapping of a skeleton asset, bone name by role name; empty when it has none.</summary>
	/// <exception cref="ArgumentException"><paramref name="skeletonAsset"/> is not a skeleton of the open project.</exception>
	public static IReadOnlyDictionary<string, string> GetMapping(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		Guid skeletonAsset)
	{
		ArgumentNullException.ThrowIfNull(projectService);
		ArgumentNullException.ThrowIfNull(metadataStore);

		var entry = GetSkeletonEntry(projectService, skeletonAsset);
		var metadata = metadataStore.Load(projectService.GetAbsoluteAssetPath(skeletonAsset, entry.RelativeMetaPath));
		var settings = metadata.GetImportSettingsOrDefault(() => new ModelImportSettings());
		if (settings.HumanoidRigs is null ||
		    settings.HumanoidRigs.TryGetValue(entry.NodeKey, out var rig) == false ||
		    rig?.Bones is null)
		{
			return new Dictionary<string, string>(StringComparer.Ordinal);
		}

		return new Dictionary<string, string>(rig.Bones, StringComparer.Ordinal);
	}

	/// <summary>
	/// Sets which bone plays each humanoid role of an imported skeleton, by role name (<see cref="HumanoidBone"/>, the
	/// names of Unity's <c>HumanBodyBones</c>) and bone name. Writes the mapping into its model's import settings and
	/// reimports the model when it changed; an empty mapping removes the description. An incomplete or otherwise
	/// invalid mapping is stored as well, and reported, but the skeleton is not a humanoid until it is valid. A stored
	/// reference pose is kept; see <see cref="SetDescription"/>.
	/// </summary>
	/// <exception cref="ArgumentException"><paramref name="skeletonAsset"/> is not a skeleton of the open project.</exception>
	/// <exception cref="InvalidOperationException">The skeleton belongs to a read-only mount.</exception>
	public static HumanoidRigAuthoringResult SetMapping(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		Guid skeletonAsset,
		IReadOnlyDictionary<string, string> bonesByRole)
	{
		return SetDescription(projectService, metadataStore, skeletonAsset, bonesByRole, null);
	}

	/// <summary>
	/// Sets the whole humanoid description of an imported skeleton: which bone plays each role, as
	/// <see cref="SetMapping"/> does, and the reference pose retargeting measures its animation from
	/// (<see cref="HumanoidRig.ReferencePoseLocal"/>), such as a Unity avatar's T-pose. Writes both into its model's
	/// import settings and reimports the model when either changed.
	/// </summary>
	/// <param name="referencePose">
	/// Local transforms by bone name; bones left out keep their bind transform. Null keeps the stored reference pose, and
	/// an empty one removes it, so the bind pose is the reference pose. Bones the skeleton does not have are reported and
	/// left out.
	/// </param>
	/// <exception cref="ArgumentException"><paramref name="skeletonAsset"/> is not a skeleton of the open project.</exception>
	/// <exception cref="InvalidOperationException">The skeleton belongs to a read-only mount.</exception>
	public static HumanoidRigAuthoringResult SetDescription(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		Guid skeletonAsset,
		IReadOnlyDictionary<string, string> bonesByRole,
		IReadOnlyDictionary<string, BoneTransform>? referencePose)
	{
		ArgumentNullException.ThrowIfNull(projectService);
		ArgumentNullException.ThrowIfNull(metadataStore);
		ArgumentNullException.ThrowIfNull(bonesByRole);

		var entry = GetSkeletonEntry(projectService, skeletonAsset);
		var warnings = new List<string>();

		// Store roles under their HumanoidBone names, leaving out unmapped roles and names that are not roles.
		var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var (roleName, boneName) in bonesByRole.OrderBy(pair => pair.Key, StringComparer.Ordinal))
		{
			if (HumanoidBones.TryParse(roleName, out var role) == false)
			{
				warnings.Add($"'{roleName}' is not a humanoid role; it was ignored.");
				continue;
			}

			if (string.IsNullOrWhiteSpace(boneName))
			{
				continue;
			}

			if (normalized.TryAdd(role.ToString(), boneName) == false)
			{
				warnings.Add($"{role} is given twice; the first bone, '{normalized[role.ToString()]}', is kept.");
			}
		}

		var skeleton = SkeletonSerializer.Read(projectService.GetAbsoluteAssetPath(skeletonAsset, entry.RelativeAssetPath));
		var built = normalized.Count > 0
			? HumanoidRig.Build(skeleton.BoneNames, skeleton.ParentIndices, normalized)
			: HumanoidRigBuildResult.None;
		warnings.AddRange(built.Warnings);

		var metaPath = projectService.GetAbsoluteAssetPath(skeletonAsset, entry.RelativeMetaPath);
		var metadata = metadataStore.Load(metaPath);
		var settings = metadata.GetImportSettingsOrDefault(() => new ModelImportSettings());
		settings.HumanoidRigs ??= new Dictionary<string, HumanoidRigSettings>(StringComparer.Ordinal);
		settings.HumanoidRigs.TryGetValue(entry.NodeKey, out var stored);
		var current = stored?.Bones ?? new Dictionary<string, string>(StringComparer.Ordinal);
		var currentPose = stored?.ReferencePose ?? new Dictionary<string, HumanoidReferenceBone>(StringComparer.Ordinal);
		var pose = referencePose is null
			? currentPose
			: NormalizeReferencePose(referencePose, skeleton.BoneNames, warnings);

		// A skeleton without a mapping has no rig to give a reference pose.
		if (normalized.Count == 0)
		{
			pose = new Dictionary<string, HumanoidReferenceBone>(StringComparer.Ordinal);
		}

		var changed = SameMapping(current, normalized) == false || SameReferencePose(currentPose, pose) == false;
		if (changed)
		{
			if (projectService.IsAssetReadOnly(skeletonAsset))
			{
				throw new InvalidOperationException($"Skeleton '{entry.Name}' belongs to a read-only mount.");
			}

			if (normalized.Count == 0)
			{
				settings.HumanoidRigs.Remove(entry.NodeKey);
			}
			else
			{
				settings.HumanoidRigs[entry.NodeKey] = new HumanoidRigSettings
				{
					Bones = normalized,
					ReferencePose = pose
				};
			}

			metadata.SetImportSettings(settings);
			metadataStore.Save(metaPath, metadata);
			projectService.RefreshAssetSource(entry.RelativeSourcePath);
		}

		return new HumanoidRigAuthoringResult(
			changed,
			built.BoneIndices is not null,
			built.Errors,
			warnings);
	}

	/// <summary>The reference pose as stored: every bone the skeleton has, in its bone order, with finite values.</summary>
	private static Dictionary<string, HumanoidReferenceBone> NormalizeReferencePose(
		IReadOnlyDictionary<string, BoneTransform> referencePose,
		IReadOnlyList<string> boneNames,
		List<string> warnings)
	{
		var pose = new Dictionary<string, HumanoidReferenceBone>(StringComparer.Ordinal);
		foreach (var boneName in boneNames)
		{
			if (pose.ContainsKey(boneName) ||
			    referencePose.TryGetValue(boneName, out var transform) == false)
			{
				continue;
			}

			var bone = new HumanoidReferenceBone
			{
				Position = [transform.Position.X, transform.Position.Y, transform.Position.Z],
				Rotation = [transform.Rotation.X, transform.Rotation.Y, transform.Rotation.Z, transform.Rotation.W],
				Scale = [transform.Scale.X, transform.Scale.Y, transform.Scale.Z]
			};
			if (TryRead(bone, out _) == false)
			{
				warnings.Add($"The reference pose of bone '{boneName}' is not a valid transform; the bone keeps its bind transform.");
				continue;
			}

			pose.Add(boneName, bone);
		}

		var unknown = referencePose.Keys
			.Where(boneName => pose.ContainsKey(boneName) == false && boneNames.Contains(boneName) == false)
			.OrderBy(boneName => boneName, StringComparer.Ordinal)
			.ToList();
		if (unknown.Count > 0)
		{
			warnings.Add(
				$"The reference pose names {unknown.Count} bones the skeleton does not have, which were left out: {string.Join(", ", unknown.Take(5))}{(unknown.Count > 5 ? ", ..." : string.Empty)}.");
		}

		return pose;
	}

	private static bool TryRead(HumanoidReferenceBone? bone, out BoneTransform transform)
	{
		transform = BoneTransform.Identity;
		if (bone?.Position is not { Length: 3 } position ||
		    bone.Rotation is not { Length: 4 } rotation ||
		    bone.Scale is not { Length: 3 } scale)
		{
			return false;
		}

		if (position.Concat(rotation).Concat(scale).All(float.IsFinite) == false)
		{
			return false;
		}

		var quaternion = new Quaternion(rotation[0], rotation[1], rotation[2], rotation[3]);
		if (quaternion.LengthSquared() < 1e-12f)
		{
			return false;
		}

		transform = new BoneTransform(
			new Vector3(position[0], position[1], position[2]),
			Quaternion.Normalize(quaternion),
			new Vector3(scale[0], scale[1], scale[2]));

		return true;
	}

	private static bool SameReferencePose(
		IReadOnlyDictionary<string, HumanoidReferenceBone> a,
		IReadOnlyDictionary<string, HumanoidReferenceBone> b)
	{
		if (a.Count != b.Count)
		{
			return false;
		}

		foreach (var (boneName, bone) in a)
		{
			if (b.TryGetValue(boneName, out var other) == false ||
			    bone.Position.SequenceEqual(other.Position) == false ||
			    bone.Rotation.SequenceEqual(other.Rotation) == false ||
			    bone.Scale.SequenceEqual(other.Scale) == false)
			{
				return false;
			}
		}

		return true;
	}

	private static AssetDatabaseEntry GetSkeletonEntry(IEditorProjectService projectService, Guid skeletonAsset)
	{
		if (projectService.TryGetAsset(skeletonAsset, out var entry) == false || entry.Type != AssetType.Skeleton)
		{
			throw new ArgumentException($"Asset {skeletonAsset} is not a skeleton of the open project.", nameof(skeletonAsset));
		}

		return entry;
	}

	private static bool SameMapping(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
	{
		if (a.Count != b.Count)
		{
			return false;
		}

		foreach (var (role, bone) in a)
		{
			if (b.TryGetValue(role, out var other) == false || string.Equals(bone, other, StringComparison.Ordinal) == false)
			{
				return false;
			}
		}

		return true;
	}
}
