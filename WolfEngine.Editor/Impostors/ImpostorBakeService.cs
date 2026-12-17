using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StbImageWriteSharp;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Editor.Tooling.Impostors;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Impostors;

internal sealed class ImpostorBakeOptions
{
	public int FramesPerSide { get; init; } = 12;

	/// <summary>Width and height of the albedo and normal-and-depth atlases; the ORM atlas is half as wide.</summary>
	public int AtlasResolution { get; init; } = 1024;
	public ImpostorProjection Projection { get; init; } = ImpostorProjection.Hemisphere;
	public int Supersampling { get; init; } = 2;

	/// <summary>
	/// The entity to make the impostor level, such as an imported billboard. Empty uses the entity already drawing an
	/// impostor, or adds a level.
	/// </summary>
	public Guid ReplaceEntityId { get; init; }

	/// <summary>
	/// When a level is added, its threshold as a fraction of the previous last threshold, or of the screen height when
	/// the prefab had no <see cref="LodGroup"/>.
	/// </summary>
	public float AddedLevelScreenSize { get; init; } = 0.5f;
}

/// <param name="Level">The <see cref="LodGroup"/> level the impostor draws at.</param>
/// <param name="AddedLevel">True when the bake added that level, false when it replaced an entity's renderer.</param>
/// <param name="Coverage">Fraction of the frames' texels the object covers.</param>
internal sealed record ImpostorBakeReport(
	string PrefabPath,
	string ImpostorEntityId,
	string MaterialPath,
	string MaterialId,
	int Level,
	bool AddedLevel,
	int RendererCount,
	int TriangleCount,
	float[] Center,
	float Radius,
	int FramesPerSide,
	int AtlasResolution,
	string Projection,
	float Coverage,
	double BakeMilliseconds,
	string[] Warnings);

/// <summary>
/// Bakes a prefab's octahedral impostor and makes it the prefab's last level of detail. The prefab's level-0 renderers
/// are baked by <see cref="ImpostorBaker"/> into three atlases and an Impostor material, written in an
/// <c>Impostors</c> folder beside the prefab; the impostor level's entity then draws the built-in impostor card with
/// that material, its transform mapping the unit sphere to the baked bounds. Baking again keeps every id and writes
/// nothing that did not change. See docs/impostors.md.
/// </summary>
internal sealed class ImpostorBakeService
{
	private const string MeshRendererType = "WolfEngine.MeshRenderer";
	private const string LodGroupType = "WolfEngine.LodGroup";
	private const string LodGroupMemberType = "WolfEngine.LodGroupMember";

	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IMaterialAssetStore _materialAssetStore;

	/// <summary>
	/// Texture sources by node id, read from their <c>.meta</c> files, for textures the asset index does not hold yet.
	/// Built on the first such texture of a bake and dropped when the next bake starts.
	/// </summary>
	private Dictionary<Guid, (string RelativePath, TextureSemantic Semantic)>? _unindexedTextures;

	public ImpostorBakeService(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		IMaterialAssetStore materialAssetStore)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_materialAssetStore = materialAssetStore ?? throw new ArgumentNullException(nameof(materialAssetStore));
	}

	public ImpostorBakeReport BakePrefab(string prefabRelativePath, ImpostorBakeOptions options)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(prefabRelativePath);
		ArgumentNullException.ThrowIfNull(options);

		var stopwatch = Stopwatch.StartNew();
		var warnings = new List<string>();
		_unindexedTextures = null;
		var relativePath = prefabRelativePath.Replace('\\', '/').TrimStart('/');
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		var prefab = PrefabAssetFile.Load(absolutePath);
		var entities = prefab.Entities.ToDictionary(entity => entity.EntityId);
		if (entities.TryGetValue(prefab.RootEntityId, out var root) == false)
		{
			throw new InvalidOperationException($"Prefab '{relativePath}' has no root entity.");
		}

		var resolved = new Dictionary<Guid, SavedEntity>();
		foreach (var entity in prefab.Entities)
		{
			resolved[entity.EntityId] = EditorPrefabUtility.TryResolvePrefabSourceEntity(_projectService, entity, out var source)
				? EditorPrefabUtility.MergePrefabSourceEntity(entity, source)
				: entity;
		}

		var folder = $"{Path.GetDirectoryName(relativePath)!.Replace('\\', '/')}/Impostors";
		var baseName = Path.GetFileName(relativePath)[..^PrefabAssetFile.FileExtension.Length] + "_Impostor";
		var materialPath = $"{folder}/{baseName}{MaterialAsset.FileExtension}";
		var toRoot = new Dictionary<Guid, Matrix4x4>();
		var group = ReadLodGroup(resolved[root.EntityId]);
		var levelCount = group is { } existingGroup ? existingGroup.ScreenSizes.Length + 1 : 1;
		var target = FindTarget(prefab, resolved, options.ReplaceEntityId, ReadExistingNodeId(materialPath));
		var renderers = new List<ImpostorBakeRenderer>();
		var triangleCount = 0;
		var textures = new Dictionary<Guid, ImpostorBakeTexture?>();
		foreach (var entity in prefab.Entities)
		{
			var current = resolved[entity.EntityId];
			if (entity.EntityId == target?.EntityId || TryReadRenderer(current, out var meshId, out var materialId) == false)
			{
				continue;
			}

			var member = ReadMember(current);
			if (member is { } range && range.FirstLevel > 0)
			{
				continue;
			}

			var material = LoadMaterial(materialId);
			if (material?.MaterialType == MaterialAssetType.Impostor)
			{
				continue;
			}

			if (TryLoadMesh(meshId, out var mesh) == false)
			{
				warnings.Add($"Entity '{current.Name}' has no imported mesh '{meshId}'; it is left out of the impostor.");
				continue;
			}

			var transform = GetToRoot(entity.EntityId, prefab.RootEntityId, resolved, toRoot);
			renderers.Add(new ImpostorBakeRenderer(mesh, CreateBakeMaterial(material, textures, warnings), transform));
			triangleCount += mesh.Indices.Length / 3;
		}

		if (renderers.Count == 0)
		{
			throw new InvalidOperationException($"Prefab '{relativePath}' has no level-0 mesh renderer to bake an impostor from.");
		}

		ThrowIfReadOnly(
			relativePath,
			$"{folder}/{baseName}_Albedo.png",
			$"{folder}/{baseName}_NormalDepth.png",
			$"{folder}/{baseName}_Orm.png",
			materialPath);

		var result = ImpostorBaker.Bake(renderers, new ImpostorBakeSettings
		{
			FramesPerSide = options.FramesPerSide,
			AtlasResolution = options.AtlasResolution,
			Projection = options.Projection,
			Supersampling = options.Supersampling
		});

		var albedoId = WriteTexture($"{folder}/{baseName}_Albedo.png", result.AlbedoAlpha, TextureSemantic.BaseColorTransparent, 0.5f);
		var normalId = WriteTexture($"{folder}/{baseName}_NormalDepth.png", result.NormalDepth, TextureSemantic.MetallicRoughness, 0.0f);
		var ormId = WriteTexture($"{folder}/{baseName}_Orm.png", result.Orm, TextureSemantic.MetallicRoughness, 0.0f);
		var impostorMaterialId = WriteMaterial(materialPath, result, albedoId, normalId, ormId);

		var cardToRoot = Matrix4x4.CreateScale(result.Radius) * Matrix4x4.CreateTranslation(result.Center);
		int level;
		bool addedLevel;
		Guid impostorEntityId;
		if (target is not null)
		{
			impostorEntityId = target.EntityId;
			level = ReadMember(resolved[target.EntityId])?.FirstLevel ?? Math.Max(0, levelCount - 1);
			addedLevel = false;
			RetargetEntity(prefab, target, cardToRoot, impostorMaterialId, resolved, toRoot);
		}
		else
		{
			level = levelCount;
			addedLevel = true;
			impostorEntityId = AddImpostorLevel(prefab, root, resolved, group, result, cardToRoot, impostorMaterialId, options, warnings);
		}

		WritePrefabIfChanged(absolutePath, prefab);
		_projectService.RefreshAssetSource(relativePath);
		stopwatch.Stop();

		return new ImpostorBakeReport(
			relativePath,
			impostorEntityId.ToString("D"),
			materialPath,
			impostorMaterialId.ToString("D"),
			level,
			addedLevel,
			renderers.Count,
			triangleCount,
			[result.Center.X, result.Center.Y, result.Center.Z],
			result.Radius,
			result.FramesPerSide,
			result.AlbedoAlpha.Width,
			result.Projection.ToString(),
			result.Coverage,
			stopwatch.Elapsed.TotalMilliseconds,
			warnings.ToArray());
	}

	/// <summary>
	/// The entity to turn into the impostor level: the one asked for, or one already drawing this prefab's impostor
	/// material or any other Impostor material.
	/// </summary>
	private SavedEntity? FindTarget(
		PrefabAssetFile prefab,
		Dictionary<Guid, SavedEntity> resolved,
		Guid requested,
		Guid ownMaterialId)
	{
		if (requested != Guid.Empty)
		{
			return prefab.Entities.FirstOrDefault(entity => entity.EntityId == requested)
			       ?? throw new InvalidOperationException($"The prefab has no entity '{requested}'.");
		}

		foreach (var entity in prefab.Entities)
		{
			if (TryReadRenderer(resolved[entity.EntityId], out _, out var materialId) == false)
			{
				continue;
			}

			if ((ownMaterialId != Guid.Empty && materialId == ownMaterialId) ||
			    LoadMaterial(materialId)?.MaterialType == MaterialAssetType.Impostor)
			{
				return entity;
			}
		}

		return null;
	}

	/// <summary>
	/// Gives an entity the impostor card and material, keeping its level range, and moves it so the card's unit sphere
	/// lands on the baked bounds.
	/// </summary>
	private static void RetargetEntity(
		PrefabAssetFile prefab,
		SavedEntity target,
		Matrix4x4 cardToRoot,
		Guid materialId,
		Dictionary<Guid, SavedEntity> resolved,
		Dictionary<Guid, Matrix4x4> toRoot)
	{
		if (target.PrefabSourcePath.Count > 0)
		{
			throw new InvalidOperationException($"Entity '{target.Name}' belongs to a nested prefab; bake that prefab instead.");
		}

		if (prefab.Entities.Any(entity => entity.ParentEntityId == target.EntityId))
		{
			throw new InvalidOperationException($"Entity '{target.Name}' has children, which moving it to the impostor's bounds would move too.");
		}

		if (target.EntityId == prefab.RootEntityId)
		{
			throw new InvalidOperationException("The impostor level cannot be the prefab's root.");
		}

		var parentToRoot = GetToRoot(target.ParentEntityId!.Value, prefab.RootEntityId, resolved, toRoot);
		Matrix4x4.Invert(parentToRoot, out var rootToParent);
		target.LocalTransform = cardToRoot * rootToParent;
		SetComponent(target, MeshRendererType, typeof(MeshRenderer), CreateRendererData(materialId));
	}

	/// <summary>
	/// Adds a child drawing the impostor at a new last level. A prefab without a group gets one, measured on the baked
	/// bounds, with its renderers at level 0; open-ended level ranges are closed so they stop at the impostor.
	/// </summary>
	private Guid AddImpostorLevel(
		PrefabAssetFile prefab,
		SavedEntity root,
		Dictionary<Guid, SavedEntity> resolved,
		LodGroup? group,
		ImpostorBakeResult result,
		Matrix4x4 cardToRoot,
		Guid materialId,
		ImpostorBakeOptions options,
		List<string> warnings)
	{
		var screenSizes = group?.ScreenSizes ?? [];
		if (screenSizes.Length + 1 > GpuDrawLodLevelLimit)
		{
			throw new InvalidOperationException($"The prefab's group already has {screenSizes.Length + 1} levels, the most a group can have.");
		}

		var level = screenSizes.Length + 1;
		var threshold = screenSizes.Length > 0
			? screenSizes[^1] * Math.Clamp(options.AddedLevelScreenSize, 0.01f, 0.99f)
			: Math.Clamp(options.AddedLevelScreenSize, 0.01f, 0.99f);
		var updatedGroup = new LodGroup
		{
			ScreenSizes = [.. screenSizes, threshold],
			BoundsCenter = group?.BoundsCenter ?? result.Center,
			BoundsRadius = group?.BoundsRadius ?? result.Radius / ImpostorBaker.RadiusPadding
		};
		if (root.PrefabSourcePath.Count > 0)
		{
			warnings.Add("The prefab's root is a nested prefab instance; its LOD group was overridden here.");
		}

		SetComponent(root, LodGroupType, typeof(LodGroup), JsonSerializer.SerializeToElement(updatedGroup, AssetJson.SerializerOptions));

		foreach (var entity in prefab.Entities)
		{
			if (TryReadRenderer(resolved[entity.EntityId], out _, out _) == false)
			{
				continue;
			}

			var member = ReadMember(resolved[entity.EntityId]);
			var updated = member ?? new LodGroupMember { FirstLevel = 0, LastLevel = level - 1 };
			if (updated.LastLevel < 0 || updated.LastLevel >= level)
			{
				updated.LastLevel = level - 1;
			}

			if (member is { } existing && existing.FirstLevel == updated.FirstLevel && existing.LastLevel == updated.LastLevel)
			{
				continue;
			}

			SetComponent(entity, LodGroupMemberType, typeof(LodGroupMember), JsonSerializer.SerializeToElement(updated, AssetJson.SerializerOptions));
		}

		var impostor = new SavedEntity
		{
			EntityId = CreateStableId(root.EntityId, "impostor"),
			ParentEntityId = root.EntityId,
			HasName = true,
			Name = "Impostor",
			Enabled = true,
			LocalTransform = cardToRoot
		};
		SetComponent(impostor, MeshRendererType, typeof(MeshRenderer), CreateRendererData(materialId));
		SetComponent(
			impostor,
			LodGroupMemberType,
			typeof(LodGroupMember),
			JsonSerializer.SerializeToElement(new LodGroupMember { FirstLevel = level, LastLevel = level }, AssetJson.SerializerOptions));
		prefab.Entities.Add(impostor);

		return impostor.EntityId;
	}

	/// <summary>Mirrors GpuDrawLod.MaxLevel + 1: the levels a group can switch between.</summary>
	private const int GpuDrawLodLevelLimit = 8;

	private static JsonElement CreateRendererData(Guid materialId)
	{
		var renderer = new MeshRenderer
		{
			MeshAsset = BuiltInEngineAssets.ImpostorCardMesh,
			MaterialAsset = new AssetRef<Material> { NodeId = materialId }
		};

		return JsonSerializer.SerializeToElement(renderer, AssetJson.SerializerOptions);
	}

	private static void SetComponent(SavedEntity entity, string typeName, Type type, JsonElement data)
	{
		var existing = entity.Components.FirstOrDefault(component => IsComponent(component, typeName));
		if (existing is not null)
		{
			existing.Data = data;
			return;
		}

		var qualifiedName = type.AssemblyQualifiedName ?? type.FullName ?? typeName;
		entity.Components.Add(new SavedComponent
		{
			Type = qualifiedName,
			TypeId = qualifiedName,
			Data = data
		});
		if (entity.PrefabSourcePath.Count > 0)
		{
			entity.PrefabOverrides.ComponentTypeIds.Add(qualifiedName);
		}
	}

	private static bool IsComponent(SavedComponent component, string typeName)
	{
		var name = string.IsNullOrWhiteSpace(component.TypeId) ? component.Type : component.TypeId;
		var comma = name.IndexOf(',');

		return string.Equals(comma < 0 ? name : name[..comma], typeName, StringComparison.Ordinal);
	}

	private static bool TryReadRenderer(SavedEntity entity, out Guid meshId, out Guid materialId)
	{
		meshId = Guid.Empty;
		materialId = Guid.Empty;
		var component = entity.Components.FirstOrDefault(candidate => IsComponent(candidate, MeshRendererType));
		if (component is null || entity.Enabled == false)
		{
			return false;
		}

		meshId = ReadNodeId(component.Data, "MeshAsset");
		materialId = ReadNodeId(component.Data, "MaterialAsset");

		return meshId != Guid.Empty;
	}

	private static Guid ReadNodeId(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object ||
		    data.TryGetProperty(property, out var reference) == false ||
		    reference.ValueKind != JsonValueKind.Object ||
		    reference.TryGetProperty("NodeId", out var nodeId) == false)
		{
			return Guid.Empty;
		}

		return nodeId.TryGetGuid(out var id) ? id : Guid.Empty;
	}

	private static LodGroupMember? ReadMember(SavedEntity entity)
	{
		var component = entity.Components.FirstOrDefault(candidate => IsComponent(candidate, LodGroupMemberType));
		if (component is null)
		{
			return null;
		}

		return component.Data.Deserialize<LodGroupMember>(AssetJson.SerializerOptions);
	}

	private static LodGroup? ReadLodGroup(SavedEntity entity)
	{
		var component = entity.Components.FirstOrDefault(candidate => IsComponent(candidate, LodGroupType));
		if (component is null)
		{
			return null;
		}

		var group = component.Data.Deserialize<LodGroup>(AssetJson.SerializerOptions);
		group.ScreenSizes ??= [];

		return group;
	}

	/// <summary>An entity's transform into the root's local space; the root's own placement is left out.</summary>
	private static Matrix4x4 GetToRoot(
		Guid entityId,
		Guid rootId,
		Dictionary<Guid, SavedEntity> entities,
		Dictionary<Guid, Matrix4x4> cache)
	{
		if (entityId == rootId)
		{
			return Matrix4x4.Identity;
		}

		if (cache.TryGetValue(entityId, out var cached))
		{
			return cached;
		}

		var entity = entities[entityId];
		var local = entity.LocalTransform ?? Matrix4x4.Identity;
		var parent = entity.ParentEntityId is { } parentId && entities.ContainsKey(parentId)
			? GetToRoot(parentId, rootId, entities, cache)
			: Matrix4x4.Identity;
		var result = local * parent;
		cache[entityId] = result;

		return result;
	}

	private MaterialAsset? LoadMaterial(Guid materialId)
	{
		if (materialId == Guid.Empty || _projectService.TryGetAsset(materialId, out var entry) == false)
		{
			return null;
		}

		var path = string.IsNullOrWhiteSpace(entry.RelativeAssetPath) ? entry.RelativeSourcePath : entry.RelativeAssetPath;
		var absolute = _projectService.GetAbsoluteAssetPath(materialId, path);

		return File.Exists(absolute) ? _materialAssetStore.LoadAsset(absolute) : null;
	}

	private bool TryLoadMesh(Guid meshId, out ImpostorBakeMesh mesh)
	{
		mesh = null!;
		if (_projectService.TryGetAsset(meshId, out var entry) == false ||
		    entry.TryGetSummary<MeshAssetSummary>(out var summary) == false)
		{
			return false;
		}

		if (summary.CanonicalMeshNodeId != Guid.Empty)
		{
			return TryLoadMesh(summary.CanonicalMeshNodeId, out mesh);
		}

		var absolute = _projectService.GetAbsoluteAssetPath(meshId, summary.RelativeImportedMeshPath);
		if (File.Exists(absolute) == false)
		{
			return false;
		}

		var file = ImportedMeshSerializer.Read(absolute);
		mesh = new ImpostorBakeMesh
		{
			Positions = file.Vertices.Select(vertex => new Vector3(vertex.X, vertex.Y, vertex.Z)).ToArray(),
			Normals = file.Normals,
			Tangents = file.Tangents,
			Uvs = file.UVs,
			Indices = file.Indices
		};

		return true;
	}

	private ImpostorBakeMaterial CreateBakeMaterial(
		MaterialAsset? material,
		Dictionary<Guid, ImpostorBakeTexture?> textures,
		List<string> warnings)
	{
		if (material is null)
		{
			return new ImpostorBakeMaterial();
		}

		var alphaTested = material.MaterialType is MaterialAssetType.AlphaTest or MaterialAssetType.Foliage;

		return new ImpostorBakeMaterial
		{
			BaseColor = new Vector4(material.BaseColor.R, material.BaseColor.G, material.BaseColor.B, material.BaseColor.A),
			MetallicFactor = material.MetallicFactor,
			RoughnessFactor = material.RoughnessFactor,
			NormalScale = material.NormalScale,
			UvOffsetScale = material.UvOffsetScale,
			AlphaCutoff = alphaTested ? Math.Max(material.AlphaCutoff, 1e-4f) : 0.0f,
			DoubleSided = material.RendersDoubleSided(),
			Albedo = LoadTexture(material.Textures.Albedo.NodeId, textures, warnings),
			Orm = LoadTexture(material.Textures.Orm.NodeId, textures, warnings),
			Normal = LoadTexture(material.Textures.Normal.NodeId, textures, warnings),
			Foliage = material.GetFoliageShading()
		};
	}

	/// <summary>
	/// Reads a texture's source, decoded as the engine samples the imported texture: from sRGB only when its semantic
	/// imports as sRGB, which albedo does with or without alpha.
	/// </summary>
	private ImpostorBakeTexture? LoadTexture(
		Guid textureId,
		Dictionary<Guid, ImpostorBakeTexture?> textures,
		List<string> warnings)
	{
		if (textureId == Guid.Empty)
		{
			return null;
		}

		if (textures.TryGetValue(textureId, out var known))
		{
			return known;
		}

		ImpostorBakeTexture? texture = null;
		string? source = null;
		string? absolute = null;
		var srgb = false;
		if (_projectService.TryGetAsset(textureId, out var entry))
		{
			var hasSummary = entry.TryGetSummary<TextureAssetSummary>(out var summary);
			source = hasSummary && string.IsNullOrWhiteSpace(summary.RelativeSourceAssetPath) == false
				? summary.RelativeSourceAssetPath
				: entry.RelativeSourcePath;
			srgb = hasSummary && StbImageLoader.IsSrgb(summary.Semantic);
			absolute = _projectService.GetAbsoluteAssetPath(textureId, source);
		}
		else if (TryFindUnindexedTexture(textureId, out var unindexed))
		{
			// A headless import defers the textures it writes until an editor can compress them, so a bake in the same
			// import finds them on disk but not in the index.
			source = unindexed.RelativePath;
			srgb = StbImageLoader.IsSrgb(unindexed.Semantic);
			absolute = _projectService.GetAbsolutePath(source);
		}

		if (absolute is not null && File.Exists(absolute))
		{
			try
			{
				texture = new ImpostorBakeTexture(RgbaImage.Load(absolute), srgb);
			}
			catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
			{
				warnings.Add($"Texture '{source}' could not be read: {exception.Message}");
			}
		}

		if (texture is null)
		{
			warnings.Add($"Texture '{textureId}' has no readable source; the bake uses the default in its place.");
		}

		textures[textureId] = texture;

		return texture;
	}

	private bool TryFindUnindexedTexture(Guid textureId, out (string RelativePath, TextureSemantic Semantic) texture)
	{
		_unindexedTextures ??= ReadTextureMetadata();

		return _unindexedTextures.TryGetValue(textureId, out texture);
	}

	/// <summary>Every texture source under the project's <c>Assets</c> folder, by node id, with its semantic.</summary>
	private Dictionary<Guid, (string RelativePath, TextureSemantic Semantic)> ReadTextureMetadata()
	{
		var textures = new Dictionary<Guid, (string RelativePath, TextureSemantic Semantic)>();
		var assetsFolder = _projectService.GetAbsolutePath("Assets");
		if (Directory.Exists(assetsFolder) == false)
		{
			return textures;
		}

		var projectRoot = Path.GetDirectoryName(assetsFolder)!;
		foreach (var metaPath in Directory.EnumerateFiles(assetsFolder, "*.meta", SearchOption.AllDirectories))
		{
			AssetSourceMetaFile metadata;
			try
			{
				metadata = _metadataStore.Load(metaPath);
			}
			catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
			{
				continue;
			}

			if (string.Equals(metadata.ImporterId, AssetImporterIds.Texture, StringComparison.Ordinal) == false)
			{
				continue;
			}

			var semantic = metadata.TryGetImportSettings<TextureImportSettings>(out var settings)
				? settings.TextureSemantic
				: TextureSemantic.BaseColor;
			var relativePath = Path.GetRelativePath(projectRoot, metaPath[..^".meta".Length]).Replace('\\', '/');
			foreach (var subAsset in metadata.SubAssets)
			{
				textures[subAsset.NodeId] = (relativePath, semantic);
			}
		}

		return textures;
	}

	/// <summary>Writes a texture source and its metadata, keeping the node id of one already there.</summary>
	private Guid WriteTexture(string relativePath, RgbaImage image, TextureSemantic semantic, float alphaCoverageCutoff)
	{
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
		WriteBytesIfChanged(absolutePath, EncodePng(image));

		var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
		var metadata = LoadOrCreateMetadata(relativePath, AssetImporterIds.Texture, AssetType.Texture2D, Path.GetFileNameWithoutExtension(relativePath));
		var settings = metadata.TryGetImportSettings<TextureImportSettings>(out var existing) ? existing : new TextureImportSettings();
		settings.TextureSemantic = semantic;
		settings.PreserveAlphaCoverage = alphaCoverageCutoff > 0.0f;
		settings.AlphaCoverageCutoff = alphaCoverageCutoff > 0.0f ? alphaCoverageCutoff : 0.5f;
		metadata.SetImportSettings(settings);
		_metadataStore.Save(metaPath, metadata);
		_projectService.RefreshAssetSource(relativePath);

		return metadata.SubAssets[0].NodeId;
	}

	private Guid WriteMaterial(string relativePath, ImpostorBakeResult result, Guid albedoId, Guid normalId, Guid ormId)
	{
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		var material = File.Exists(absolutePath)
			? _materialAssetStore.LoadAsset(absolutePath)
			: _materialAssetStore.CreateDefault(MaterialAssetType.Impostor);
		material.MaterialType = MaterialAssetType.Impostor;
		material.Impostor = new ImpostorMaterialSettings
		{
			FramesPerSide = result.FramesPerSide,
			Projection = result.Projection,
			AtlasCoverage = result.AtlasCoverage
		};
		material.Textures.Albedo = new AssetRef<Texture> { NodeId = albedoId };
		material.Textures.Normal = new AssetRef<Texture> { NodeId = normalId };
		material.Textures.Orm = new AssetRef<Texture> { NodeId = ormId };
		material.Textures.Emissive = default;
		_materialAssetStore.SaveAsset(absolutePath, material);

		var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
		var metadata = LoadOrCreateMetadata(relativePath, AssetImporterIds.Material, AssetType.Material, Path.GetFileName(relativePath)[..^MaterialAsset.FileExtension.Length]);
		_metadataStore.Save(metaPath, metadata);
		_projectService.RefreshAssetSource(relativePath);

		return metadata.SubAssets[0].NodeId;
	}

	/// <summary>The node id in the metadata of a source written by an earlier bake, or empty.</summary>
	private Guid ReadExistingNodeId(string relativePath)
	{
		var metaPath = AssetFileExtensions.GetMetaPath(_projectService.GetAbsolutePath(relativePath));
		if (File.Exists(metaPath) == false)
		{
			return Guid.Empty;
		}

		var metadata = _metadataStore.Load(metaPath);

		return metadata.SubAssets.Count > 0 ? metadata.SubAssets[0].NodeId : Guid.Empty;
	}

	/// <summary>
	/// The meta file already beside a source, which keeps its ids and settings, or a new one whose ids derive from the
	/// path through <see cref="UnityImportIds"/>, so a bake into an empty folder, such as a Unity re-import that cleared
	/// it, writes the same ids every time.
	/// </summary>
	private AssetSourceMetaFile LoadOrCreateMetadata(string relativePath, string importerId, AssetType type, string name)
	{
		var metaPath = AssetFileExtensions.GetMetaPath(_projectService.GetAbsolutePath(relativePath));
		if (File.Exists(metaPath))
		{
			var existing = _metadataStore.Load(metaPath);
			if (existing.SubAssets.Count > 0 && existing.SubAssets[0].NodeId != Guid.Empty)
			{
				return existing;
			}
		}

		return UnityImportIds.CreateMetadata(_projectService, _metadataStore, relativePath, importerId, type, name);
	}

	/// <summary>
	/// Fails before anything is written when a file the bake would overwrite is read-only, so a bake never stops halfway
	/// with some of its files new and some old. Git LFS checks lockable files out read-only until they are locked.
	/// </summary>
	private void ThrowIfReadOnly(params string[] relativePaths)
	{
		var readOnly = new List<string>();
		foreach (var relativePath in relativePaths)
		{
			var absolutePath = _projectService.GetAbsolutePath(relativePath);
			if (File.Exists(absolutePath) &&
			    File.GetAttributes(absolutePath).HasFlag(FileAttributes.ReadOnly))
			{
				readOnly.Add(relativePath);
			}

			var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
			if (File.Exists(metaPath) &&
			    File.GetAttributes(metaPath).HasFlag(FileAttributes.ReadOnly))
			{
				readOnly.Add(AssetFileExtensions.GetRelativeMetaPath(relativePath));
			}
		}

		if (readOnly.Count == 0) return;

		throw new InvalidOperationException(
			$"{readOnly.Count} file(s) the bake would overwrite are read-only: {string.Join(", ", readOnly)}. " +
			"Git LFS checks lockable files out read-only until they are locked; lock them with 'git lfs lock <path>' " +
			"(or make them writable) and bake again. Nothing was written.");
	}

	private static byte[] EncodePng(RgbaImage image)
	{
		using var stream = new MemoryStream();
		new ImageWriter().WritePng(image.Pixels, image.Width, image.Height, ColorComponents.RedGreenBlueAlpha, stream);

		return stream.ToArray();
	}

	private static void WriteBytesIfChanged(string absolutePath, byte[] bytes)
	{
		if (File.Exists(absolutePath) && File.ReadAllBytes(absolutePath).AsSpan().SequenceEqual(bytes))
		{
			return;
		}

		File.WriteAllBytes(absolutePath, bytes);
	}

	private static void WritePrefabIfChanged(string absolutePath, PrefabAssetFile prefab)
	{
		var json = JsonSerializer.Serialize(prefab, AssetJson.SerializerOptions);
		if (File.Exists(absolutePath) && string.Equals(File.ReadAllText(absolutePath), json, StringComparison.Ordinal))
		{
			return;
		}

		File.WriteAllText(absolutePath, json);
	}

	/// <summary>A GUID derived from another and a purpose, so a re-bake adds the same entity it added before.</summary>
	private static Guid CreateStableId(Guid owner, string purpose)
	{
		var bytes = MD5.HashData(Encoding.UTF8.GetBytes($"WolfEngine.Impostor:{owner:D}:{purpose}"));

		return new Guid(bytes);
	}
}
