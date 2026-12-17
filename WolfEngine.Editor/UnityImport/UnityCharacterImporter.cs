using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UnityImport;

/// <summary>What <see cref="UnityCharacterImporter.ImportCharacter"/> wrote for one character.</summary>
/// <param name="ModelAsset">The imported glTF's model.</param>
/// <param name="SkeletonAsset">
/// The skeleton the prefab's Animator and renderers use, which clips for the character bind to. Characters with the
/// same rig share one: see <paramref name="SkeletonOwner"/>.
/// </param>
/// <param name="PrefabAsset">The prefab: the Unity hierarchy down to the Animator, and a child of it per skinned renderer.</param>
/// <param name="RootEntity">The prefab's root entity, which carries the Unity prefab root's scale.</param>
/// <param name="AnimatorEntity">
/// The entity of the Unity Animator's GameObject, which holds the <see cref="Animator"/> and whose space the skeleton is
/// in; the root entity when the rig is placed in the prefab root.
/// </param>
/// <param name="PrefabPath">The prefab's path in the project.</param>
/// <param name="RendererEntities">The prefab entity of each skinned renderer, by its Unity path from the prefab root.</param>
/// <param name="SkeletonOwner">
/// The key of the character whose model holds <paramref name="SkeletonAsset"/>: this character's own, the first in the
/// export with the same rig, or null for a skeleton the caller named.
/// </param>
/// <param name="Warnings">What the import approximated.</param>
/// <param name="Skipped">What the import left out.</param>
public sealed record UnityImportedCharacter(
	Guid ModelAsset,
	Guid SkeletonAsset,
	Guid PrefabAsset,
	Guid RootEntity,
	Guid AnimatorEntity,
	string PrefabPath,
	IReadOnlyDictionary<string, Guid> RendererEntities,
	string? SkeletonOwner,
	IReadOnlyList<string> Warnings,
	IReadOnlyList<string> Skipped);

/// <summary>What <see cref="UnityCharacterImporter.ImportMaterial"/> imported.</summary>
/// <param name="MaterialAsset">The material, or <see cref="Guid.Empty"/> when the export has no such material.</param>
/// <param name="Path">The material's path in the project.</param>
/// <param name="Warnings">What the import approximated.</param>
/// <param name="Skipped">What the import left out.</param>
public sealed record UnityImportedMaterial(
	Guid MaterialAsset,
	string Path,
	IReadOnlyList<string> Warnings,
	IReadOnlyList<string> Skipped);

/// <summary>
/// Imports a skinned character from a Unity character export (<c>characters.json</c>, as the exporter's
/// <c>CharacterExporter</c> writes it): its glTF through the normal model import, its materials converted from the
/// exported Unity materials, and a prefab that mirrors the Unity prefab down to its Animator, with the
/// <see cref="Animator"/> there and a <see cref="SkinnedMeshRenderer"/> child of it per Unity skinned renderer.
/// </summary>
/// <remarks>
/// <para>
/// Everything is written under the target folder at the path its Unity asset has under <c>Assets</c>, so the project
/// mirrors the Unity project: <c>Prefabs/NPCs/Goblin.prefab</c> becomes <c>Prefabs/NPCs/Goblin.gltf</c> and
/// <c>Goblin.prefab.json</c>, and a material or texture keeps its own Unity folder. Characters imported into the same
/// target folder share their materials and textures.
/// </para>
/// <para>
/// Characters with the same rig (the same bones, in the same order, with the same names and parents, resting within a
/// tolerance of each other) share one skeleton, so they share clips, masks and clip sets too: the skeleton of the first
/// such character in the export, whose model is imported for it if it is not yet. A caller can name another skeleton instead. Either is used only when the character's own imported
/// skeleton matches it bone for bone, since the meshes' bone indices and binds address the skeleton they were imported
/// with.
/// </para>
/// <para>
/// Importing again keeps every id. The model and its meshes keep theirs through the glTF's meta file, and the prefab's
/// ids are derived from its path. Materials and textures already at their path are kept as they are, so tuning done
/// since is not undone; delete one to convert it again. The prefab's generated entities are rewritten, keeping the
/// components added to them since, and everything else in it is kept: the Animator's graph and clip set, and entities
/// added since.
/// </para>
/// <para>
/// The prefab root keeps only the Unity prefab root's scale, since a character is placed wherever it spawns. Below it,
/// the transforms down to the Animator's GameObject are entities with their Unity local transforms, so gameplay can move
/// them as it does in Unity, such as a child turned to face the way the character walks. The skeleton is in the
/// Animator's space.
/// </para>
/// </remarks>
public sealed class UnityCharacterImporter
{
	private const string IdNamespace = "WolfEngine.UnityCharacterImporter:";

	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IMaterialAssetStore _materialAssetStore;
	private readonly Dictionary<string, (DateTime WriteTime, UnityCharacterExport Export)> _exports = new(StringComparer.Ordinal);

	public UnityCharacterImporter(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		IMaterialAssetStore materialAssetStore)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_materialAssetStore = materialAssetStore ?? throw new ArgumentNullException(nameof(materialAssetStore));
	}

	/// <summary>
	/// Imports the character <paramref name="characterKey"/> from the export in <paramref name="exportFolder"/> into
	/// <paramref name="targetFolder"/>, a folder under <c>Assets</c>.
	/// </summary>
	/// <param name="unityProjectPath">
	/// The Unity project textures are read from; by default the one the export was written from.
	/// </param>
	/// <param name="skeletonAsset">
	/// A skeleton to bind the character to, such as one imported from an earlier export with the same rig. By default the
	/// character shares the skeleton of the first character in the export with the same rig.
	/// </param>
	/// <exception cref="ArgumentException">The export has no such character.</exception>
	/// <exception cref="InvalidDataException">The character's glTF is missing, or imports without a skeleton.</exception>
	public UnityImportedCharacter ImportCharacter(
		string exportFolder,
		string characterKey,
		string targetFolder,
		string? unityProjectPath = null,
		Guid? skeletonAsset = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(exportFolder);
		ArgumentException.ThrowIfNullOrWhiteSpace(characterKey);

		var export = LoadExport(exportFolder);
		var character = export.Characters.FirstOrDefault(candidate => string.Equals(candidate.Key, characterKey, StringComparison.Ordinal))
			?? throw new ArgumentException($"The export in '{exportFolder}' has no character '{characterKey}'.", nameof(characterKey));
		var session = new Session(
			export,
			character,
			ProjectPathUtility.NormalizeAssetsFolderPath(targetFolder),
			string.IsNullOrWhiteSpace(unityProjectPath) ? export.UnityProjectPath : unityProjectPath);

		var model = ImportModel(session);
		CheckSkeleton(session, model);
		var skeleton = ChooseSkeleton(session, model, skeletonAsset);
		DescribeHumanoid(session, skeleton.Id);
		var prefab = WritePrefab(session, model, skeleton.Id);
		AddMaterialWarnings(session);

		return new UnityImportedCharacter(
			model.ModelId,
			skeleton.Id,
			prefab.PrefabId,
			prefab.RootEntityId,
			prefab.AnimatorEntityId,
			prefab.RelativePath,
			prefab.RendererEntities,
			skeleton.Owner,
			session.Warnings,
			session.Skipped);
	}

	/// <summary>
	/// Imports a material of the export no renderer has to use, such as one gameplay swaps in, the way a character's own
	/// materials are: a material already at its path is kept.
	/// </summary>
	/// <param name="materialKey">The material's key in the export: its Unity path.</param>
	public UnityImportedMaterial ImportMaterial(
		string exportFolder,
		string materialKey,
		string targetFolder,
		string? unityProjectPath = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(exportFolder);
		ArgumentException.ThrowIfNullOrWhiteSpace(materialKey);

		var export = LoadExport(exportFolder);
		var session = new Session(
			export,
			new UnityCharacterPrefabExport(),
			ProjectPathUtility.NormalizeAssetsFolderPath(targetFolder),
			string.IsNullOrWhiteSpace(unityProjectPath) ? export.UnityProjectPath : unityProjectPath);
		var material = GetMaterial(session, materialKey);
		AddMaterialWarnings(session);

		return new UnityImportedMaterial(material, GetMaterialPath(session, materialKey), session.Warnings, session.Skipped);
	}

	private static void AddMaterialWarnings(Session session)
	{
		foreach (var (material, notes) in session.MaterialApproximations)
		{
			session.Warnings.Add($"Material '{material}': {string.Join("; ", notes)}.");
		}
	}

	private static string GetMaterialPath(Session session, string materialKey)
	{
		return GetMirroredPath(session.TargetFolder, materialKey) + MaterialAsset.FileExtension;
	}

	/// <summary>
	/// Gives the skeleton the prefab uses the humanoid description of the character's Unity avatar, so animation made for
	/// another humanoid skeleton, such as clips baked onto another character, plays on it: the avatar's mapping, and its
	/// configured pose as the reference pose, since Unity measures humanoid animation from that pose rather than from the
	/// prefab's, which may be an A-pose or a pose saved mid-animation. Characters sharing a skeleton share its rig and so
	/// its avatar; the model is only reimported when the description changes.
	/// </summary>
	private void DescribeHumanoid(Session session, Guid skeletonId)
	{
		var humanoid = session.Character.Humanoid;
		if (humanoid is null || humanoid.Count == 0)
		{
			return;
		}

		var referencePose = ReadReferencePose(session);
		try
		{
			var result = HumanoidRigAuthoring.SetDescription(_projectService, _metadataStore, skeletonId, humanoid, referencePose);
			session.Warnings.AddRange(result.Warnings.Select(warning => $"Humanoid avatar: {warning}"));
			if (result.IsHumanoid == false)
			{
				session.Warnings.Add(
					$"The skeleton is not humanoid, so it cannot play other humanoid skeletons' animation: {string.Join(" ", result.Errors)}");
			}
		}
		catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException)
		{
			session.Warnings.Add($"The humanoid avatar was not applied to the skeleton: {exception.Message}");
		}
	}

	/// <summary>
	/// The avatar's reference pose by bone name; empty for an export without one, so the bind pose is the reference pose.
	/// </summary>
	private static Dictionary<string, BoneTransform> ReadReferencePose(Session session)
	{
		var pose = new Dictionary<string, BoneTransform>(StringComparer.Ordinal);
		var exported = session.Character.ReferencePose;
		if (exported is null || exported.Count == 0)
		{
			session.Warnings.Add(
				"The export has no reference pose for the humanoid avatar, so it retargets from the prefab's pose; export again with a current exporter.");
			return pose;
		}

		var invalid = 0;
		foreach (var (boneName, bone) in exported.OrderBy(entry => entry.Key, StringComparer.Ordinal))
		{
			if (bone?.Position is not { Length: 3 } ||
			    bone.Rotation is not { Length: 4 } ||
			    bone.Scale is not { Length: 3 })
			{
				invalid++;
				continue;
			}

			pose[boneName] = new BoneTransform(
				UnitySpace.ToVector3(bone.Position),
				UnitySpace.ToQuaternion(bone.Rotation),
				UnitySpace.ToVector3(bone.Scale));
		}

		if (invalid > 0)
		{
			session.Warnings.Add($"{invalid} bones of the humanoid reference pose are incomplete; they keep their rest pose.");
		}

		return pose;
	}

	/// <summary>
	/// Where an asset converted from the Unity asset at <paramref name="unityPath"/> goes: its path under
	/// <c>Assets</c>, without its extension, under <paramref name="targetFolder"/>. A built-in Unity asset
	/// (<c>builtin:Name</c>) goes under <c>Builtin</c>.
	/// </summary>
	public static string GetMirroredPath(string targetFolder, string unityPath)
	{
		ArgumentNullException.ThrowIfNull(targetFolder);
		ArgumentNullException.ThrowIfNull(unityPath);

		const string builtinPrefix = "builtin:";
		const string assetsPrefix = "Assets/";
		var relative = unityPath.Replace('\\', '/');
		if (relative.StartsWith(builtinPrefix, StringComparison.Ordinal))
		{
			relative = "Builtin/" + relative[builtinPrefix.Length..];
		}
		else if (relative.StartsWith(assetsPrefix, StringComparison.Ordinal))
		{
			relative = relative[assetsPrefix.Length..];
		}

		var segments = relative
			.Split('/', StringSplitOptions.RemoveEmptyEntries)
			.Select(SanitizeFileName)
			.ToArray();
		if (segments.Length == 0)
		{
			return $"{targetFolder}/Imported";
		}

		segments[^1] = Path.GetFileNameWithoutExtension(segments[^1]) is { Length: > 0 } name ? name : segments[^1];

		return $"{targetFolder}/{string.Join('/', segments)}";
	}

	private UnityCharacterExport LoadExport(string exportFolder)
	{
		var fullPath = Path.GetFullPath(exportFolder);
		var writeTime = File.GetLastWriteTimeUtc(Path.Combine(fullPath, UnityCharacterExport.FileName));
		if (_exports.TryGetValue(fullPath, out var cached) && cached.WriteTime == writeTime)
		{
			return cached.Export;
		}

		var export = UnityCharacterExport.Load(fullPath);
		_exports[fullPath] = (writeTime, export);

		return export;
	}

	/// <summary>Copies the character's glTF and its buffer into the project, imports it and reads the model it became.</summary>
	private ImportedModel ImportModel(Session session)
	{
		var character = session.Character;
		var sourceGltf = Path.Combine(session.Export.FolderPath, character.File);
		if (File.Exists(sourceGltf) == false)
		{
			throw new InvalidDataException($"Character '{character.Key}' has no glTF at '{sourceGltf}'.");
		}

		var gltf = JsonNode.Parse(File.ReadAllText(sourceGltf))
			?? throw new InvalidDataException($"'{sourceGltf}' is empty.");
		var buffer = gltf["buffers"]?[0]
			?? throw new InvalidDataException($"'{sourceGltf}' has no buffer.");
		var sourceUri = buffer["uri"]?.GetValue<string>()
			?? throw new InvalidDataException($"The buffer of '{sourceGltf}' has no URI.");
		var sourceBin = Path.Combine(Path.GetDirectoryName(sourceGltf)!, sourceUri);

		// The buffer is renamed after the model, with only file-safe characters, so its URI needs no escaping.
		var binName = MakeFileSafe(session.BaseName) + ".bin";
		buffer["uri"] = binName;

		var relativeGltf = GetModelPath(session);
		var absoluteGltf = _projectService.GetAbsolutePath(relativeGltf);
		Directory.CreateDirectory(Path.GetDirectoryName(absoluteGltf)!);
		File.Copy(sourceBin, Path.Combine(Path.GetDirectoryName(absoluteGltf)!, binName), overwrite: true);
		File.WriteAllText(absoluteGltf, gltf.ToJsonString(), new UTF8Encoding(false));
		_projectService.RefreshAssetSource(relativeGltf);

		var metadata = _metadataStore.Load(AssetFileExtensions.GetMetaPath(absoluteGltf));
		var modelId = metadata.SubAssets.FirstOrDefault(subAsset => subAsset.Type == AssetType.Model3D)?.NodeId
			?? throw new InvalidDataException($"'{relativeGltf}' imported without a model.");
		var skeletons = metadata.SubAssets.Where(subAsset => subAsset.Type == AssetType.Skeleton).ToList();
		if (skeletons.Count == 0)
		{
			throw new InvalidDataException($"'{relativeGltf}' imported without a skeleton.");
		}

		if (skeletons.Count > 1)
		{
			session.Warnings.Add($"'{relativeGltf}' imported with {skeletons.Count} skeletons; the prefab uses the first.");
		}

		if (_projectService.TryGetAsset(modelId, out var modelEntry) == false)
		{
			throw new InvalidDataException($"'{relativeGltf}' imported, but its model is not in the asset database.");
		}

		var summary = modelEntry.GetRequiredSummary<Model3DAssetSummary>();
		var modelJson = File.ReadAllText(_projectService.GetAbsolutePath(summary.RelativeImportedModelPath));
		var model = JsonSerializer.Deserialize<ImportedModelAssetFile>(modelJson, AssetJson.SerializerOptions)
			?? throw new InvalidDataException($"The model of '{relativeGltf}' is empty.");

		return new ImportedModel(modelId, skeletons[0].NodeId, model, relativeGltf);
	}

	/// <summary>Where a character's glTF goes in the project: next to its prefab, named after the Unity prefab.</summary>
	private static string GetModelPath(Session session)
	{
		return $"{session.ModelFolder}/{SanitizeFileName(session.BaseName)}.gltf";
	}

	/// <summary>
	/// The skeleton the prefab uses: <paramref name="requested"/> when given, or else the skeleton of the first character
	/// in the export with the same rig, whose model is imported first when it is not in the project yet. Either is used
	/// only when the model's own skeleton matches it; otherwise the model's own is, with a warning.
	/// </summary>
	private SharedSkeleton ChooseSkeleton(Session session, ImportedModel model, Guid? requested)
	{
		var own = new SharedSkeleton(model.SkeletonId, session.Character.Key);
		if (requested is { } requestedId)
		{
			if (requestedId == Guid.Empty || requestedId == model.SkeletonId)
			{
				return own;
			}

			return Matches(session, model, requestedId, $"skeleton {requestedId}")
				? new SharedSkeleton(requestedId, null)
				: own;
		}

		var owner = session.Export.FindRigOwner(session.Character);
		if (ReferenceEquals(owner, session.Character))
		{
			return own;
		}

		var ownerSession = new Session(session.Export, owner, session.TargetFolder, session.UnityProjectPath);
		var ownerSkeleton = FindImportedSkeleton(ownerSession);
		if (ownerSkeleton is null)
		{
			try
			{
				ownerSkeleton = ImportModel(ownerSession).SkeletonId;
			}
			catch (Exception exception) when (exception is InvalidDataException or IOException)
			{
				session.Warnings.Add($"'{owner.Name}' has the same rig, but its model could not be imported for its skeleton ({exception.Message}); the prefab uses its own.");
				return own;
			}

			session.Warnings.AddRange(ownerSession.Warnings.Select(warning => $"Importing '{owner.Name}' for its skeleton: {warning}"));
		}

		return Matches(session, model, ownerSkeleton.Value, $"the skeleton of '{owner.Name}', which has the same rig,")
			? new SharedSkeleton(ownerSkeleton.Value, owner.Key)
			: own;
	}

	/// <summary>The skeleton of a character's model already imported into the project, or null.</summary>
	private Guid? FindImportedSkeleton(Session session)
	{
		var absoluteGltf = _projectService.GetAbsolutePath(GetModelPath(session));
		var metaPath = AssetFileExtensions.GetMetaPath(absoluteGltf);
		if (File.Exists(absoluteGltf) == false || File.Exists(metaPath) == false)
		{
			return null;
		}

		var skeletonId = _metadataStore.Load(metaPath).SubAssets.FirstOrDefault(subAsset => subAsset.Type == AssetType.Skeleton)?.NodeId;
		if (skeletonId is not { } id || _projectService.TryGetAsset(id, out _) == false)
		{
			return null;
		}

		return id;
	}

	/// <summary>Whether the model's own skeleton matches <paramref name="skeletonId"/>, so its meshes can be driven by it.</summary>
	private bool Matches(Session session, ImportedModel model, Guid skeletonId, string description)
	{
		if (_projectService.TryGetAsset(skeletonId, out var entry) == false || entry.Type != AssetType.Skeleton)
		{
			session.Warnings.Add($"The prefab cannot use {description}: it is not a skeleton in the project. It uses its own.");
			return false;
		}

		var own = ReadSkeleton(model.SkeletonId);
		var shared = SkeletonSerializer.Read(_projectService.GetAbsolutePath(entry.RelativeAssetPath));
		if (own is null)
		{
			session.Warnings.Add($"The prefab cannot use {description}: the skeleton of '{model.RelativePath}' is not in the project to compare. It uses its own.");
			return false;
		}

		var mismatch = DescribeMismatch(own, shared);
		if (mismatch is not null)
		{
			session.Warnings.Add($"The prefab cannot use {description}: {mismatch}. It uses its own.");
			return false;
		}

		return true;
	}

	private ImportedSkeletonAssetFile? ReadSkeleton(Guid skeletonId)
	{
		if (_projectService.TryGetAsset(skeletonId, out var entry) == false)
		{
			return null;
		}

		return SkeletonSerializer.Read(_projectService.GetAbsolutePath(entry.RelativeAssetPath));
	}

	/// <summary>
	/// Why meshes imported with <paramref name="own"/> cannot be driven by <paramref name="shared"/>, or null when they
	/// can: the same bones in the same order, with the same parents, rest pose and binds. The top bone's name is not
	/// compared, since the model import names it after the file.
	/// </summary>
	internal static string? DescribeMismatch(ImportedSkeletonAssetFile own, ImportedSkeletonAssetFile shared)
	{
		ArgumentNullException.ThrowIfNull(own);
		ArgumentNullException.ThrowIfNull(shared);

		if (own.BoneNames.Length != shared.BoneNames.Length ||
		    own.ParentIndices.Length != shared.ParentIndices.Length ||
		    own.BindPoseLocal.Length != shared.BindPoseLocal.Length ||
		    own.InverseBindMatrices.Length != shared.InverseBindMatrices.Length)
		{
			return $"it has {shared.BoneNames.Length} bones where its own has {own.BoneNames.Length}";
		}

		for (var i = 0; i < own.BoneNames.Length; i++)
		{
			if (i > 0 && string.Equals(own.BoneNames[i], shared.BoneNames[i], StringComparison.Ordinal) == false)
			{
				return $"its bone {i} is '{shared.BoneNames[i]}' where its own is '{own.BoneNames[i]}'";
			}

			if (own.ParentIndices[i] != shared.ParentIndices[i])
			{
				return $"bone '{own.BoneNames[i]}' has another parent";
			}

			if (RestsAlike(own.BindPoseLocal[i], shared.BindPoseLocal[i]) == false)
			{
				return $"bone '{own.BoneNames[i]}' rests elsewhere";
			}

			if (MatricesAlike(own.InverseBindMatrices[i], shared.InverseBindMatrices[i]) == false)
			{
				return $"bone '{own.BoneNames[i]}' is bound elsewhere";
			}
		}

		return null;
	}

	private static bool RestsAlike(BoneTransform a, BoneTransform b)
	{
		const float relativeTolerance = 1e-4f;
		const float rotationTolerance = 1e-6f;

		var positionScale = MathF.Max(1.0f, MathF.Max(a.Position.Length(), b.Position.Length()));
		var scaleScale = MathF.Max(1.0f, MathF.Max(a.Scale.Length(), b.Scale.Length()));

		return Vector3.Distance(a.Position, b.Position) <= relativeTolerance * positionScale &&
		       Vector3.Distance(a.Scale, b.Scale) <= relativeTolerance * scaleScale &&
		       1.0f - MathF.Abs(Quaternion.Dot(a.Rotation, b.Rotation)) <= rotationTolerance;
	}

	private static bool MatricesAlike(Matrix4x4 a, Matrix4x4 b)
	{
		const float relativeTolerance = 1e-3f;

		ReadOnlySpan<float> first =
		[
			a.M11, a.M12, a.M13, a.M14,
			a.M21, a.M22, a.M23, a.M24,
			a.M31, a.M32, a.M33, a.M34,
			a.M41, a.M42, a.M43, a.M44
		];
		ReadOnlySpan<float> second =
		[
			b.M11, b.M12, b.M13, b.M14,
			b.M21, b.M22, b.M23, b.M24,
			b.M31, b.M32, b.M33, b.M34,
			b.M41, b.M42, b.M43, b.M44
		];
		var scale = 1.0f;
		var difference = 0.0f;
		for (var i = 0; i < first.Length; i++)
		{
			scale = MathF.Max(scale, MathF.Max(MathF.Abs(first[i]), MathF.Abs(second[i])));
			difference = MathF.Max(difference, MathF.Abs(first[i] - second[i]));
		}

		return difference <= relativeTolerance * scale;
	}

	/// <summary>Clips bind to bones by name, so every exported bone must be in the skeleton under its own name.</summary>
	private void CheckSkeleton(Session session, ImportedModel model)
	{
		if (_projectService.TryGetAsset(model.SkeletonId, out var entry) == false)
		{
			session.Warnings.Add($"The skeleton of '{model.RelativePath}' is not in the asset database; its bones were not checked.");
			return;
		}

		var skeleton = SkeletonSerializer.Read(_projectService.GetAbsolutePath(entry.RelativeAssetPath));
		var names = new HashSet<string>(skeleton.BoneNames, StringComparer.Ordinal);
		var missing = session.Character.Bones
			.Select(bone => bone.Name)
			.Where(name => names.Contains(name) == false)
			.ToList();
		if (missing.Count > 0)
		{
			session.Warnings.Add(
				$"The skeleton of '{model.RelativePath}' lacks {missing.Count} exported bones ({string.Join(", ", missing.Take(5))}); clips cannot drive them.");
		}
	}

	private WrittenPrefab WritePrefab(Session session, ImportedModel model, Guid skeletonId)
	{
		var character = session.Character;
		var relativePath = $"{session.ModelFolder}/{SanitizeFileName(session.BaseName)}{PrefabAssetFile.FileExtension}";
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		var existing = LoadExistingPrefab(absolutePath, session);
		var rootId = CreateId($"{relativePath}:root");

		var prefab = new PrefabAssetFile
		{
			RootEntityId = rootId
		};
		var animatorEntity = AddHierarchy(session, prefab, existing, relativePath, rootId);
		var animatorId = animatorEntity.EntityId;
		animatorEntity.Components.Insert(0, CreateAnimator(existing, animatorId, skeletonId));

		// The prefab is written without a world, so renderers name the Animator's entity by a stand-in entity that
		// serializes as its id.
		var animatorStandIn = new Entity(1, 1);
		Guid? ResolveEntity(Entity entity) => entity == animatorStandIn ? animatorId : null;

		var meshNodes = model.File.Nodes.Where(node => node.Meshes.Count > 0).ToList();
		var exportedRendererCount = character.Renderers.Count(renderer => renderer.Submeshes.Count > 0);
		var rendererEntities = new Dictionary<string, Guid>(StringComparer.Ordinal);
		foreach (var renderer in character.Renderers)
		{
			var node = FindModelNode(meshNodes, renderer.GltfNode, exportedRendererCount);
			if (node is null)
			{
				session.Skipped.Add($"Renderer '{renderer.Node}': its mesh node '{renderer.GltfNode}' is not in the imported model.");
				continue;
			}

			var entityId = AddRenderer(
				session,
				prefab,
				skeletonId,
				animatorId,
				animatorStandIn,
				ResolveEntity,
				renderer,
				node,
				relativePath);
			if (rendererEntities.TryAdd(renderer.Node, entityId) == false)
			{
				session.Warnings.Add($"Two renderers have the path '{renderer.Node}'; only the first is listed by path.");
			}
		}

		AddKeptEntities(existing, prefab);

		var prefabId = SavePrefab(relativePath, absolutePath, prefab);

		return new WrittenPrefab(prefabId, rootId, animatorId, relativePath, rendererEntities);
	}

	/// <summary>
	/// Adds the prefab root and an entity for each transform from it down to the rig's space, each with its Unity local
	/// transform, and returns the rig's space's entity. The root keeps only its scale. The components an existing prefab
	/// has on these entities are kept, except its Animator, which the caller writes.
	/// </summary>
	private static SavedEntity AddHierarchy(
		Session session,
		PrefabAssetFile prefab,
		PrefabAssetFile? existing,
		string relativePrefabPath,
		Guid rootId)
	{
		var character = session.Character;
		var nodes = session.NodesByPath;
		var rootScale = nodes.TryGetValue(string.Empty, out var rootNode)
			? UnitySpace.ToVector3(rootNode.Scale)
			: Vector3.One;
		var root = new SavedEntity
		{
			EntityId = rootId,
			HasName = true,
			Name = character.Name,
			LocalTransform = Matrix4x4.CreateScale(rootScale)
		};
		root.Components.AddRange(GetKeptComponents(existing, rootId));
		prefab.Entities.Add(root);

		var current = root;
		var path = string.Empty;
		foreach (var segment in character.RigSpace.Split('/', StringSplitOptions.RemoveEmptyEntries))
		{
			path = path.Length == 0 ? segment : $"{path}/{segment}";
			if (nodes.TryGetValue(path, out var node) == false)
			{
				session.Warnings.Add($"The rig's space '{character.RigSpace}' is not in the exported hierarchy past '{current.Name}'; its Animator is placed there.");
				break;
			}

			var entityId = CreateId($"{relativePrefabPath}:node:{path}");
			var entity = new SavedEntity
			{
				EntityId = entityId,
				ParentEntityId = current.EntityId,
				HasName = true,
				Name = node.Name,
				Enabled = node.Active,
				LocalTransform = Matrix4x4.CreateScale(UnitySpace.ToVector3(node.Scale)) *
				                 Matrix4x4.CreateFromQuaternion(UnitySpace.ToQuaternion(node.Rotation)) *
				                 Matrix4x4.CreateTranslation(UnitySpace.ToVector3(node.Position))
			};
			entity.Components.AddRange(GetKeptComponents(existing, entityId));
			prefab.Entities.Add(entity);
			current = entity;
		}

		return current;
	}

	/// <summary>
	/// Whether a renderer is active in Unity once its Animator's GameObject is: its own GameObject and every ancestor below
	/// the rig's space, which the prefab flattens. The ancestors from the prefab root down to the rig's space are entities
	/// of their own, enabled as Unity has them.
	/// </summary>
	private static bool IsActiveBelowRigSpace(Session session, UnitySkinnedRendererExport renderer)
	{
		var character = session.Character;
		var prefix = character.RigSpace.Length == 0 ? string.Empty : character.RigSpace + "/";
		if (renderer.Node.StartsWith(prefix, StringComparison.Ordinal) == false)
		{
			return renderer.Active;
		}

		var segments = renderer.Node[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
		var path = character.RigSpace;
		foreach (var segment in segments)
		{
			path = path.Length == 0 ? segment : $"{path}/{segment}";
			if (session.NodesByPath.TryGetValue(path, out var node) == false)
			{
				return renderer.Active;
			}

			if (node.Active == false)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Adds a renderer's entity under the Animator's, at its origin: the skin is in the Animator's space wherever the
	/// renderer's entity sits, and there its bounds are in the same space as the skeleton's.
	/// </summary>
	/// <returns>The renderer's entity.</returns>
	private Guid AddRenderer(
		Session session,
		PrefabAssetFile prefab,
		Guid skeletonId,
		Guid animatorId,
		Entity animatorStandIn,
		Func<Entity, Guid?> resolveEntity,
		UnitySkinnedRendererExport renderer,
		ImportedModelAssetNode node,
		string relativePrefabPath)
	{
		var name = GetRendererName(session.Character, renderer);

		// The GameObject's active state goes on the entity and the renderer's own enabled state on its component, as in
		// Unity, so switching a part's entity on shows it only if its renderer is on too.
		var active = IsActiveBelowRigSpace(session, renderer);
		var entityId = CreateId($"{relativePrefabPath}:renderer:{renderer.GltfNode}");
		var entity = new SavedEntity
		{
			EntityId = entityId,
			ParentEntityId = animatorId,
			HasName = true,
			Name = name,
			Enabled = active,
			LocalTransform = Matrix4x4.Identity
		};
		prefab.Entities.Add(entity);

		if (node.Meshes.Count != renderer.Submeshes.Count)
		{
			session.Warnings.Add(
				$"Renderer '{renderer.Node}' was exported with {renderer.Submeshes.Count} submeshes but imported with {node.Meshes.Count} meshes; they are paired in order.");
		}

		var count = Math.Min(node.Meshes.Count, renderer.Submeshes.Count);
		for (var primitive = 0; primitive < count; primitive++)
		{
			var mesh = node.Meshes[primitive];
			var materialKey = GetMaterialKey(renderer, renderer.Submeshes[primitive]);
			var materialId = GetMaterial(session, materialKey);
			var component = CreateComponent(new SkinnedMeshRenderer
			{
				MeshAsset = new AssetRef<Mesh> { NodeId = mesh.MeshNodeId },

				// A skinned renderer without a material draws nothing, so a missing Unity material falls back to the model's own.
				MaterialAsset = new AssetRef<Material> { NodeId = materialId != Guid.Empty ? materialId : mesh.MaterialNodeId },
				SkeletonAsset = new AssetRef<Skeleton> { NodeId = skeletonId },
				AnimatorEntity = animatorStandIn,
				MeshBindToRig = node.SkinBindToRig ?? Matrix4x4.Identity,
				BoundsExpansion = SkinnedMeshRenderer.DefaultBoundsExpansion
			}, resolveEntity);
			component.Enabled = renderer.Enabled;

			if (count == 1)
			{
				entity.Components.Add(component);
				continue;
			}

			// A WolfEngine renderer draws one mesh with one material, so each submesh gets an entity of its own.
			var submeshEntity = new SavedEntity
			{
				EntityId = CreateId($"{relativePrefabPath}:renderer:{renderer.GltfNode}:sub{renderer.Submeshes[primitive]}"),
				ParentEntityId = entityId,
				HasName = true,
				Name = $"{name}_sub{renderer.Submeshes[primitive]}",
				Enabled = active,
				LocalTransform = Matrix4x4.Identity
			};
			submeshEntity.Components.Add(component);
			prefab.Entities.Add(submeshEntity);
		}

		if (renderer.BlendShapeCount > 0)
		{
			session.Skipped.Add($"Renderer '{renderer.Node}': {renderer.BlendShapeCount} blend shapes.");
		}

		if (renderer.CastShadows == false)
		{
			session.Warnings.Add($"Renderer '{renderer.Node}' casts no shadow in Unity; WolfEngine skinned renderers always do.");
		}

		return entityId;
	}

	/// <summary>
	/// A renderer's entity name: its GameObject's, or when another renderer's GameObject has the same one, as much of its
	/// path as tells them apart, such as <c>Head_Male/Left eye</c>, since the prefab flattens their hierarchy.
	/// </summary>
	internal static string GetRendererName(UnityCharacterPrefabExport character, UnitySkinnedRendererExport renderer)
	{
		var segments = renderer.Node.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length == 0)
		{
			return renderer.GltfNode;
		}

		var name = segments[^1];
		for (var i = segments.Length - 2; i >= 0 && IsShared(name); i--)
		{
			name = $"{segments[i]}/{name}";
		}

		return name;

		bool IsShared(string ending)
		{
			return character.Renderers.Any(other =>
				ReferenceEquals(other, renderer) == false &&
				($"/{other.Node}").EndsWith($"/{ending}", StringComparison.Ordinal));
		}
	}

	/// <summary>Unity draws a submesh past the last material with no material; WolfEngine uses the last one.</summary>
	private static string? GetMaterialKey(UnitySkinnedRendererExport renderer, int submesh)
	{
		if (renderer.Materials.Count == 0)
		{
			return null;
		}

		return submesh < renderer.Materials.Count ? renderer.Materials[submesh] : renderer.Materials[^1];
	}

	/// <summary>
	/// Finds the model node a renderer became. The model import names a lone root node after the model file rather than
	/// its glTF node, so with one renderer its one mesh node is it.
	/// </summary>
	private static ImportedModelAssetNode? FindModelNode(
		IReadOnlyList<ImportedModelAssetNode> meshNodes,
		string gltfNode,
		int exportedRendererCount)
	{
		var byName = meshNodes.FirstOrDefault(node => string.Equals(node.Name, gltfNode, StringComparison.Ordinal));
		if (byName is not null)
		{
			return byName;
		}

		return meshNodes.Count == 1 && exportedRendererCount == 1 ? meshNodes[0] : null;
	}

	private PrefabAssetFile? LoadExistingPrefab(string absolutePath, Session session)
	{
		if (File.Exists(absolutePath) == false)
		{
			return null;
		}

		try
		{
			return PrefabAssetFile.Load(absolutePath);
		}
		catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException)
		{
			session.Warnings.Add($"The existing prefab '{absolutePath}' could not be read ({exception.Message}); it is replaced.");
			return null;
		}
	}

	/// <summary>
	/// The Animator, keeping the graph, clip set and any other settings an existing prefab's Animator has: the one on the
	/// same entity, or else the first, as a prefab imported before the Animator moved to its own entity has on its root.
	/// </summary>
	private static SavedComponent CreateAnimator(PrefabAssetFile? existing, Guid animatorId, Guid skeletonId)
	{
		var skeleton = new AssetRef<Skeleton> { NodeId = skeletonId };
		var existingAnimator = FindExistingAnimator(existing, animatorId);
		if (existingAnimator is null || existingAnimator.Data.ValueKind != JsonValueKind.Object)
		{
			return CreateComponent(Animator.Create(skeleton, default), _ => null);
		}

		var data = JsonNode.Parse(existingAnimator.Data.GetRawText())!.AsObject();
		data[nameof(Animator.SkeletonAsset)] = JsonSerializer.SerializeToNode(skeleton, AssetJson.SerializerOptions);

		return new SavedComponent
		{
			Type = ProjectTypeResolverUtility.GetTypeName(typeof(Animator)),
			TypeId = ProjectTypeResolverUtility.GetStableTypeId(typeof(Animator)),
			Data = JsonSerializer.SerializeToElement(data, AssetJson.SerializerOptions)
		};
	}

	private static SavedComponent? FindExistingAnimator(PrefabAssetFile? existing, Guid animatorId)
	{
		if (existing is null)
		{
			return null;
		}

		var onSameEntity = existing.Entities
			.Where(entity => entity.EntityId == animatorId)
			.SelectMany(entity => entity.Components)
			.FirstOrDefault(IsAnimator);

		return onSameEntity ?? existing.Entities.SelectMany(entity => entity.Components).FirstOrDefault(IsAnimator);
	}

	/// <summary>The components an existing prefab has on a generated entity, other than an Animator.</summary>
	private static IEnumerable<SavedComponent> GetKeptComponents(PrefabAssetFile? existing, Guid entityId)
	{
		return existing?.Entities
			.Where(entity => entity.EntityId == entityId)
			.SelectMany(entity => entity.Components)
			.Where(component => IsAnimator(component) == false) ?? [];
	}

	/// <summary>Keeps the entities an existing prefab has that the import did not generate, under their own parents.</summary>
	private static void AddKeptEntities(PrefabAssetFile? existing, PrefabAssetFile prefab)
	{
		if (existing is null)
		{
			return;
		}

		var present = prefab.Entities.Select(entity => entity.EntityId).ToHashSet();
		var generated = new HashSet<Guid>(present);
		var removed = existing.Entities
			.Where(entity => entity.EntityId == existing.RootEntityId)
			.Select(entity => entity.EntityId)
			.ToHashSet();
		foreach (var entity in existing.Entities)
		{
			if (generated.Contains(entity.EntityId) || removed.Contains(entity.EntityId))
			{
				continue;
			}

			// A generated entity left out this time takes the entities under it with it.
			var parentId = entity.ParentEntityId == existing.RootEntityId ? prefab.RootEntityId : entity.ParentEntityId;
			if (parentId is not { } parent || present.Contains(parent) == false)
			{
				removed.Add(entity.EntityId);
				continue;
			}

			entity.ParentEntityId = parent;
			prefab.Entities.Add(entity);
			present.Add(entity.EntityId);
		}
	}

	private static bool IsAnimator(SavedComponent component)
	{
		return string.Equals(component.TypeId, ProjectTypeResolverUtility.GetStableTypeId(typeof(Animator)), StringComparison.Ordinal);
	}

	private static SavedComponent CreateComponent<T>(T component, Func<Entity, Guid?> resolveEntity)
		where T : struct, IEntityComponent
	{
		return new SavedComponent
		{
			Type = ProjectTypeResolverUtility.GetTypeName(typeof(T)),
			TypeId = ProjectTypeResolverUtility.GetStableTypeId(typeof(T)),
			Data = EditorEntityReferenceUtility.SerializeValue(component, typeof(T), resolveEntity)
		};
	}

	/// <summary>Writes the prefab, keeping the ids of an existing prefab's meta file, and returns its node id.</summary>
	private Guid SavePrefab(string relativePath, string absolutePath, PrefabAssetFile prefab)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
		var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
		var prefabId = File.Exists(metaPath)
			? _metadataStore.Load(metaPath).SubAssets.FirstOrDefault(subAsset => subAsset.Type == AssetType.Prefab)?.NodeId
			: null;
		if (prefabId is not { } id || id == Guid.Empty)
		{
			id = CreateId($"{relativePath}:prefab");
			_metadataStore.Save(metaPath, new AssetSourceMetaFile
			{
				SourceId = CreateId($"{relativePath}:source"),
				ImporterId = AssetImporterIds.EditorPrefab,
				ImporterVersion = 1,
				SubAssets =
				[
					new AssetSubAssetManifestEntry
					{
						Key = "main",
						NodeId = id,
						Type = AssetType.Prefab,
						Name = Path.GetFileName(relativePath)[..^PrefabAssetFile.FileExtension.Length]
					}
				]
			});
		}

		File.WriteAllText(absolutePath, JsonSerializer.Serialize(prefab, AssetJson.SerializerOptions), new UTF8Encoding(false));
		_projectService.RefreshAssetSource(relativePath);

		return id;
	}

	/// <summary>
	/// Converts a Unity material, or returns the one already at its path. Missing materials are reported and return
	/// <see cref="Guid.Empty"/>.
	/// </summary>
	private Guid GetMaterial(Session session, string? materialKey)
	{
		if (materialKey is null)
		{
			return Guid.Empty;
		}

		if (session.Materials.TryGetValue(materialKey, out var known))
		{
			return known;
		}

		var exported = session.Export.Materials.FirstOrDefault(material => material.Key == materialKey);
		if (exported is null)
		{
			session.Skipped.Add($"Material '{materialKey}' is not in the export; its renderers use the model's default material.");
			session.Materials.Add(materialKey, Guid.Empty);
			return Guid.Empty;
		}

		var relativePath = GetMaterialPath(session, materialKey);
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		if (TryGetExistingNodeId(absolutePath, AssetType.Material, out var existingId))
		{
			session.Materials.Add(materialKey, existingId);
			return existingId;
		}

		var plan = UnityMaterialConversion.Describe(exported);
		if (plan.Approximations.Count > 0)
		{
			session.MaterialApproximations[plan.Name] = plan.Approximations;
		}

		var material = _materialAssetStore.CreateDefault(plan.Type);
		material.AlphaCutoff = plan.AlphaCutoff;
		material.DoubleSided = plan.DoubleSided;
		material.BaseColor = new ColorRGBA(plan.BaseColor.X, plan.BaseColor.Y, plan.BaseColor.Z, plan.BaseColor.W);
		material.UvOffsetScale = plan.UvOffsetScale;
		material.NormalScale = plan.NormalScale;
		material.MetallicFactor = plan.MetallicFactor;
		material.RoughnessFactor = plan.RoughnessFactor;
		material.Wind = plan.Wind;
		if (plan.Foliage is { } foliage)
		{
			material.Foliage = foliage;
		}

		var opaque = plan.Type == MaterialAssetType.Opaque;
		var coverageCutoff = plan.Type is MaterialAssetType.AlphaTest or MaterialAssetType.Foliage
			? Math.Clamp(plan.AlphaCutoff, 0.01f, 0.99f)
			: 0.0f;
		// The albedo's semantic and coverage cutoff change the texture written, so they name it too.
		var albedoKind = "Albedo";
		if (opaque == false)
		{
			albedoKind = coverageCutoff > 0.0f
				? $"Albedo_Cutoff{(int)MathF.Round(coverageCutoff * 100.0f):D2}"
				: "AlbedoAlpha";
		}

		material.Textures.Albedo = WriteTexture(
			session,
			plan.AlbedoPath,
			albedoKind,
			opaque ? TextureSemantic.BaseColor : TextureSemantic.BaseColorTransparent,
			image => image,
			coverageCutoff);
		material.Textures.Normal = WriteTexture(session, plan.NormalPath, "Normal", TextureSemantic.Normal, image => image);
		if (plan.Mask is { } mask)
		{
			material.Textures.Orm = WriteTexture(session, mask.Path, $"ORM{RangeTag(mask)}", TextureSemantic.MetallicRoughness, image => CreateOrm(image, mask));
		}

		var nodeId = CreateId($"{relativePath}:material");
		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
		_materialAssetStore.SaveAsset(absolutePath, material);
		_metadataStore.Save(AssetFileExtensions.GetMetaPath(absolutePath), new AssetSourceMetaFile
		{
			SourceId = CreateId($"{relativePath}:source"),
			ImporterId = AssetImporterIds.Material,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = nodeId,
					Type = AssetType.Material,
					Name = Path.GetFileName(relativePath)[..^MaterialAsset.FileExtension.Length]
				}
			]
		});
		_projectService.RefreshAssetSource(relativePath);
		session.Materials.Add(materialKey, nodeId);

		return nodeId;
	}

	/// <summary>Converts a Unity texture, or returns the one already at its path. Unreadable textures are reported.</summary>
	private AssetRef<Texture> WriteTexture(
		Session session,
		string? unityPath,
		string kind,
		TextureSemantic semantic,
		Func<RgbaImage, RgbaImage> convert,
		float alphaCoverageCutoff = 0.0f)
	{
		if (string.IsNullOrWhiteSpace(unityPath))
		{
			return default;
		}

		var relativePath = $"{GetMirroredPath(session.TargetFolder, unityPath)}_{kind}.png";
		if (TryGetExistingNodeId(_projectService.GetAbsolutePath(relativePath), AssetType.Texture2D, out var existingId))
		{
			return new AssetRef<Texture> { NodeId = existingId };
		}

		if (string.IsNullOrWhiteSpace(session.UnityProjectPath))
		{
			session.Skipped.Add($"Texture '{unityPath}': no Unity project to read it from.");
			return default;
		}

		var source = Path.Combine(session.UnityProjectPath, unityPath);
		if (File.Exists(source) == false)
		{
			session.Skipped.Add($"Texture '{unityPath}' was not found in the Unity project.");
			return default;
		}

		RgbaImage image;
		try
		{
			image = convert(RgbaImage.Load(source));
		}
		catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or NotSupportedException)
		{
			session.Skipped.Add($"Texture '{unityPath}' could not be read: {exception.Message}");
			return default;
		}

		var nodeId = GeneratedTextureWriter.Write(_projectService, _metadataStore, image, relativePath, semantic, alphaCoverageCutoff);
		_projectService.RefreshAssetSource(relativePath);

		return new AssetRef<Texture> { NodeId = nodeId };
	}

	private bool TryGetExistingNodeId(string absolutePath, AssetType type, out Guid nodeId)
	{
		nodeId = Guid.Empty;
		var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
		if (File.Exists(absolutePath) == false || File.Exists(metaPath) == false)
		{
			return false;
		}

		nodeId = _metadataStore.Load(metaPath).SubAssets.FirstOrDefault(subAsset => subAsset.Type == type)?.NodeId ?? Guid.Empty;

		return nodeId != Guid.Empty;
	}

	/// <summary>Unity mask maps hold metallic, occlusion, a detail mask and smoothness; ORM holds occlusion, roughness and metallic.</summary>
	private static RgbaImage CreateOrm(RgbaImage mask, UnityMaskConversion conversion)
	{
		var output = new RgbaImage(mask.Width, mask.Height);
		for (var y = 0; y < mask.Height; y++)
		{
			for (var x = 0; x < mask.Width; x++)
			{
				var pixel = mask[x, y];
				var smoothness = Remap(pixel.A, conversion.SmoothnessRange);
				output[x, y] = new RgbaPixel(
					Remap(pixel.G, conversion.OcclusionRange),
					(byte)(255 - smoothness),
					Remap(pixel.R, conversion.MetallicRange));
			}
		}

		return output;
	}

	private static byte Remap(byte value, Vector2 range)
	{
		var remapped = range.X + ((value / 255.0f) * (range.Y - range.X));

		return (byte)Math.Clamp((int)MathF.Round(remapped * 255.0f), 0, 255);
	}

	/// <summary>Materials sharing a mask with different ranges need different ORM maps, so the ranges name the file.</summary>
	private static string RangeTag(UnityMaskConversion mask)
	{
		var identity = mask.MetallicRange == new Vector2(0.0f, 1.0f) &&
		               mask.OcclusionRange == new Vector2(0.0f, 1.0f) &&
		               mask.SmoothnessRange == new Vector2(0.0f, 1.0f);
		if (identity) return string.Empty;

		var text = string.Join(
			",",
			mask.MetallicRange.X,
			mask.MetallicRange.Y,
			mask.OcclusionRange.X,
			mask.OcclusionRange.Y,
			mask.SmoothnessRange.X,
			mask.SmoothnessRange.Y);
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));

		return $"_{Convert.ToHexString(hash, 0, 4).ToLowerInvariant()}";
	}

	/// <summary>A stable id derived from <paramref name="text"/>, so importing again writes the same ids.</summary>
	private static Guid CreateId(string text)
	{
		return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(IdNamespace + text)).AsSpan(0, 16));
	}

	private static string SanitizeFileName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var cleaned = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();

		return cleaned.Length == 0 ? "Imported" : cleaned;
	}

	private static string MakeFileSafe(string name)
	{
		var safe = new string(name
			.Select(character => char.IsAsciiLetterOrDigit(character) || character == '_' || character == '-' ? character : '_')
			.ToArray());

		return safe.Length == 0 ? "Imported" : safe;
	}

	private sealed record ImportedModel(Guid ModelId, Guid SkeletonId, ImportedModelAssetFile File, string RelativePath);

	private sealed record WrittenPrefab(
		Guid PrefabId,
		Guid RootEntityId,
		Guid AnimatorEntityId,
		string RelativePath,
		IReadOnlyDictionary<string, Guid> RendererEntities);

	/// <param name="Owner">The key of the character whose model holds the skeleton, or null for one the caller named.</param>
	private sealed record SharedSkeleton(Guid Id, string? Owner);

	private sealed class Session(UnityCharacterExport export, UnityCharacterPrefabExport character, string targetFolder, string? unityProjectPath)
	{
		public UnityCharacterExport Export { get; } = export;
		public UnityCharacterPrefabExport Character { get; } = character;
		public string TargetFolder { get; } = targetFolder;
		public string? UnityProjectPath { get; } = unityProjectPath;
		public List<string> Warnings { get; } = [];
		public List<string> Skipped { get; } = [];
		public Dictionary<string, Guid> Materials { get; } = new(StringComparer.Ordinal);
		public Dictionary<string, IReadOnlyList<string>> MaterialApproximations { get; } = new(StringComparer.Ordinal);

		/// <summary>The prefab's hierarchy by Unity path; of siblings sharing a name, the first.</summary>
		public Dictionary<string, UnityCharacterNodeExport> NodesByPath => _nodesByPath ??= IndexNodes(Character);

		private Dictionary<string, UnityCharacterNodeExport>? _nodesByPath;

		/// <summary>The name the model and prefab are written under: the Unity prefab's file name.</summary>
		public string BaseName => Path.GetFileNameWithoutExtension(Character.PrefabPath) is { Length: > 0 } name ? name : Character.Name;

		/// <summary>The folder the model and prefab are written to: the Unity prefab's folder, mirrored.</summary>
		public string ModelFolder
		{
			get
			{
				var mirrored = GetMirroredPath(TargetFolder, string.IsNullOrEmpty(Character.PrefabPath) ? Character.Name : Character.PrefabPath);
				var separator = mirrored.LastIndexOf('/');

				return separator > 0 ? mirrored[..separator] : TargetFolder;
			}
		}

		private static Dictionary<string, UnityCharacterNodeExport> IndexNodes(UnityCharacterPrefabExport character)
		{
			var nodes = new Dictionary<string, UnityCharacterNodeExport>(StringComparer.Ordinal);
			foreach (var node in character.Nodes)
			{
				nodes.TryAdd(node.Path, node);
			}

			return nodes;
		}
	}
}
