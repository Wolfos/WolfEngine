using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UnityImport;

/// <param name="RendererCount">Mesh renderers the prefab draws with; zero for one that only held, say, a particle system.</param>
/// <param name="UnsupportedComponents">Unity components on its nodes that nothing converts, such as particle systems.</param>
public sealed record UnityConvertedPrefab(Guid PrefabId, int RendererCount, IReadOnlyList<string> UnsupportedComponents)
{
	/// <summary>Per Unity prefab node, the id of the prefab entity it became; empty for a node left out.</summary>
	[JsonIgnore]
	public IReadOnlyList<Guid> NodeEntityIds { get; init; } = [];

	/// <summary>
	/// Components put on an entity other than their node's, such as a second collider, by prefab node index, Unity type
	/// name and index among that type, with the id of the prefab entity holding them.
	/// </summary>
	[JsonIgnore]
	public IReadOnlyDictionary<(int Node, string Type, int Index), Guid> ComponentEntityIds { get; init; } =
		new Dictionary<(int Node, string Type, int Index), Guid>();
}

/// <summary>
/// Rebuilds exported Unity prefabs as WolfEngine prefabs: their meshes from the exported glTF, their materials converted
/// from the exported Unity materials, their hierarchy, renderers and LOD group from Unity's own data, their colliders,
/// lights and fog volumes, and their game components through the converters a game passes in.
/// </summary>
/// <remarks>
/// The exported meshes are in Unity's space once imported, so Unity's local transforms apply to them unchanged. A
/// renderer with several submeshes becomes one child entity per submesh, since a WolfEngine renderer draws one mesh with
/// one material. Assets are written under the target folder in <c>Meshes</c>, <c>Materials</c>, <c>Textures</c> and
/// <c>Prefabs</c>; prefabs keep their Unity file names.
/// <para>
/// Inactive nodes become disabled entities, so a game can switch them on, except in prefabs drawn as terrain trees or
/// detail, which leave them out. Colliders and rigidbodies become WolfEngine colliders and rigidbodies, lights and fog
/// convert as <see cref="UnityLightConversion"/> and <see cref="UnityFogConversion"/> describe, and game components as
/// <see cref="IUnityComponentConverter"/> does.
/// </para>
/// </remarks>
public sealed class UnityPrefabImporter
{
	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IMaterialAssetStore _materialAssetStore;
	private readonly IPrefabAssetCreator _prefabAssetCreator;
	private readonly IEditorSceneFactory _sceneFactory;
	private readonly UnityNodeComponentConversion _nodes;

	public UnityPrefabImporter(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		IMaterialAssetStore materialAssetStore,
		IPrefabAssetCreator prefabAssetCreator,
		IEditorSceneFactory sceneFactory)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_materialAssetStore = materialAssetStore ?? throw new ArgumentNullException(nameof(materialAssetStore));
		_prefabAssetCreator = prefabAssetCreator ?? throw new ArgumentNullException(nameof(prefabAssetCreator));
		_sceneFactory = sceneFactory ?? throw new ArgumentNullException(nameof(sceneFactory));
		_nodes = new UnityNodeComponentConversion(GetMeshes);
	}

	/// <summary>
	/// Converts the prefabs at <paramref name="prefabPaths"/>, each once. Those also in
	/// <paramref name="groundCoverPrefabPaths"/> are terrain detail, whose foliage materials shade and move as ground
	/// cover rather than as trees.
	/// </summary>
	/// <param name="foliagePrefabPaths">Prefabs drawn as terrain trees or detail, which leave inactive nodes out.</param>
	/// <param name="converters">A game's converters for its components; null converts the built-in components only.</param>
	/// <param name="localLightIntensityScale">See <see cref="UnitySceneImportRequest.LocalLightIntensityScale"/>.</param>
	/// <returns>The WolfEngine prefab each Unity prefab path became.</returns>
	public IReadOnlyDictionary<string, UnityConvertedPrefab> Import(
		UnitySceneExport export,
		string unityProjectPath,
		string targetFolder,
		IEnumerable<string> prefabPaths,
		ICollection<string> warnings,
		IReadOnlySet<string>? groundCoverPrefabPaths = null,
		IReadOnlySet<string>? foliagePrefabPaths = null,
		UnityComponentConverters? converters = null,
		float localLightIntensityScale = UnitySceneImportRequest.DefaultLocalLightIntensityScale)
	{
		ArgumentNullException.ThrowIfNull(export);
		ArgumentNullException.ThrowIfNull(warnings);

		var session = CreateSession(export, unityProjectPath, targetFolder, warnings, converters, localLightIntensityScale);
		var converted = Import(session, prefabPaths, groundCoverPrefabPaths, foliagePrefabPaths);
		ReportMaterialApproximations(session);
		foreach (var (approximation, count) in session.Approximations)
		{
			warnings.Add($"Approximated {count}×: {approximation}.");
		}

		return converted;
	}

	internal static UnityImportSession CreateSession(
		UnitySceneExport export,
		string unityProjectPath,
		string targetFolder,
		ICollection<string> warnings,
		UnityComponentConverters? converters,
		float localLightIntensityScale,
		float directionalLightIntensityScale = UnityLightConversion.DaylightIntensityScale)
	{
		return new UnityImportSession(
			export,
			unityProjectPath,
			ProjectPathUtility.NormalizeAssetsFolderPath(targetFolder),
			warnings,
			converters,
			localLightIntensityScale,
			directionalLightIntensityScale);
	}

	internal IReadOnlyDictionary<string, UnityConvertedPrefab> Import(
		UnityImportSession session,
		IEnumerable<string> prefabPaths,
		IReadOnlySet<string>? groundCoverPrefabPaths,
		IReadOnlySet<string>? foliagePrefabPaths)
	{
		var prefabsByPath = session.Export.Prefabs.ToDictionary(prefab => prefab.Path, StringComparer.Ordinal);
		var converted = new Dictionary<string, UnityConvertedPrefab>(StringComparer.Ordinal);
		foreach (var path in prefabPaths.Distinct(StringComparer.Ordinal))
		{
			if (prefabsByPath.TryGetValue(path, out var prefab) == false)
			{
				session.Warnings.Add($"Prefab '{path}' is not in the export.");
				continue;
			}

			session.Role = groundCoverPrefabPaths?.Contains(path) == true ? UnityPrefabRole.GroundCover : UnityPrefabRole.Tree;
			var isFoliage = foliagePrefabPaths?.Contains(path) == true;
			var prefabResult = ImportPrefab(session, prefab, isFoliage);
			UnityImpostorConversion.Convert(_projectService, session, prefab, prefabResult);
			converted.Add(path, prefabResult);
			session.ConvertedPrefabs[path] = prefabResult;
		}

		return converted;
	}

	internal static void ReportMaterialApproximations(UnityImportSession session)
	{
		foreach (var (material, notes) in session.MaterialApproximations)
		{
			session.Warnings.Add($"Material '{material}': {string.Join("; ", notes)}.");
		}
	}

	private UnityConvertedPrefab ImportPrefab(UnityImportSession session, UnityPrefabExport prefab, bool isFoliage)
	{
		var scene = _sceneFactory.New();
		var world = scene.World;
		var rendererCount = 0;
		var unsupported = new SortedSet<string>(StringComparer.Ordinal);
		var levels = GetRendererLevels(prefab);
		var entities = new Entity[prefab.Nodes.Count];
		var map = new UnityNodeEntityMap();
		var nodeActive = new Dictionary<Entity, bool>();
		for (var i = 0; i < prefab.Nodes.Count; i++)
		{
			var node = prefab.Nodes[i];
			if (isFoliage && IsActive(prefab, i) == false)
			{
				continue;
			}

			if (node.Parent >= 0 && entities[node.Parent] == default)
			{
				continue;
			}

			var name = i == 0 ? Path.GetFileNameWithoutExtension(prefab.Path) : node.Name;
			var entity = world.CreateEntity(
				name,
				UnitySpace.ToVector3(node.Position),
				UnitySpace.ToQuaternion(node.Rotation),
				UnitySpace.ToVector3(node.Scale));
			entities[i] = entity;
			if (node.Parent >= 0)
			{
				world.SetParent(entity, entities[node.Parent]);
			}

			if (node.Renderer is { } renderer)
			{
				rendererCount += AddRenderers(session, scene, entity, node.Name, renderer, levels.GetValueOrDefault(i));
			}

			unsupported.UnionWith(node.OtherComponents);
			map.AddNode(node.Id, entity);
			nodeActive[entity] = node.Active;
		}

		if (prefab.LodGroup is { } group)
		{
			AddLodGroup(session, scene, prefab, group, entities);
		}

		for (var i = 0; i < prefab.Nodes.Count; i++)
		{
			if (entities[i] != default)
			{
				_nodes.AddBuiltIns(session, world, entities[i], prefab.Nodes[i], map);
			}
		}

		var resolver = new UnityReferenceResolver(session, map, GetMeshes);
		for (var i = 0; i < prefab.Nodes.Count; i++)
		{
			if (entities[i] != default)
			{
				UnityNodeComponentConversion.RunConverters(
					session,
					world,
					entities[i],
					prefab.Nodes[i],
					UnityComponentSite.PrefabAsset,
					resolver,
					_ => true);
			}
		}

		var subtree = new List<Entity>();
		UnityNodeComponentConversion.CollectSubtree(world, entities[0], subtree);
		UnityNodeComponentConversion.ApplyActiveStates(world, nodeActive, subtree);

		var fileName = session.ReserveName("prefab", SanitizeFileName(Path.GetFileNameWithoutExtension(prefab.Path)));
		var relativePath = $"{session.TargetFolder}/Prefabs/{fileName}{PrefabAssetFile.FileExtension}";
		UnityImportIds.AssignEntityIds(scene, relativePath, map.GetNodeKeys());
		var metadata = UnityImportIds.CreateMetadata(
			_projectService,
			_metadataStore,
			relativePath,
			AssetImporterIds.EditorPrefab,
			AssetType.Prefab,
			fileName);
		var result = _prefabAssetCreator.SaveEntityAsPrefab(scene, entities[0], relativePath, metadata);
		if (result.Success == false || result.AssetId is not { } id)
		{
			throw new InvalidOperationException($"Could not save prefab '{prefab.Path}': {result.ErrorMessage}");
		}

		return new UnityConvertedPrefab(id, rendererCount, unsupported.ToArray())
		{
			NodeEntityIds = entities.Select(entity => entity == default ? Guid.Empty : scene.EntityIds.GetValueOrDefault(entity)).ToArray(),
			ComponentEntityIds = GetComponentEntityIds(prefab, map, scene)
		};
	}

	private static Dictionary<(int Node, string Type, int Index), Guid> GetComponentEntityIds(
		UnityPrefabExport prefab,
		UnityNodeEntityMap map,
		EditorScene scene)
	{
		var nodeIndices = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var i = 0; i < prefab.Nodes.Count; i++)
		{
			if (prefab.Nodes[i].Id is { } id)
			{
				nodeIndices[id] = i;
			}
		}

		var ids = new Dictionary<(int Node, string Type, int Index), Guid>();
		foreach (var (slot, entity) in map.ComponentEntities)
		{
			if (nodeIndices.TryGetValue(slot.NodeId, out var node) && scene.EntityIds.TryGetValue(entity, out var entityId))
			{
				ids[(node, slot.Type, slot.Index)] = entityId;
			}
		}

		return ids;
	}

	private static bool IsActive(UnityPrefabExport prefab, int index)
	{
		while (index >= 0)
		{
			if (prefab.Nodes[index].Active == false) return false;

			index = prefab.Nodes[index].Parent;
		}

		return true;
	}

	/// <summary>The first and last Unity LOD each renderer node draws in. Unity's culled range past the last LOD is dropped.</summary>
	private static Dictionary<int, (int First, int Last)?> GetRendererLevels(UnityPrefabExport prefab)
	{
		var levels = new Dictionary<int, (int First, int Last)?>();
		if (prefab.LodGroup is not { } group) return levels;

		for (var level = 0; level < group.Lods.Count; level++)
		{
			foreach (var node in group.Lods[level].RendererNodes)
			{
				var current = levels.GetValueOrDefault(node);
				levels[node] = current is { } range
					? (Math.Min(range.First, level), Math.Max(range.Last, level))
					: (level, level);
			}
		}

		return levels;
	}

	/// <returns>How many renderers were added.</returns>
	/// <summary>
	/// Adds a mesh renderer per submesh: on the node's entity for one submesh, else on a child entity per submesh named
	/// <c>&lt;node&gt;_sub&lt;index&gt;</c>. Each is disabled when the Unity renderer is. Returns how many were added.
	/// </summary>
	internal int AddRenderers(
		UnityImportSession session,
		EditorScene scene,
		Entity entity,
		string nodeName,
		UnityRendererExport renderer,
		(int First, int Last)? levels)
	{
		var meshes = GetMeshes(session, renderer.Mesh);
		if (meshes.Count == 0)
		{
			session.Warnings.Add($"Mesh '{renderer.Mesh}' of '{nodeName}' is not in the export.");
			return 0;
		}

		var added = 0;
		for (var submesh = 0; submesh < meshes.Count; submesh++)
		{
			if (meshes[submesh] is not { } meshId)
			{
				continue;
			}

			var materialKey = submesh < renderer.Materials.Count ? renderer.Materials[submesh] : renderer.Materials.LastOrDefault();
			var target = entity;
			if (meshes.Count > 1)
			{
				target = scene.World.CreateEntity($"{nodeName}_sub{submesh}", Vector3.Zero, Quaternion.Identity, Vector3.One);
				scene.World.SetParent(target, entity);
			}

			scene.World.AddComponent(target, new MeshRenderer
			{
				MeshAsset = new AssetRef<Mesh> { NodeId = meshId },
				MaterialAsset = materialKey is null ? default : new AssetRef<Material> { NodeId = GetMaterial(session, materialKey) }
			});

			// A renderer disabled in Unity, such as an original a mesh combiner baked into a combined mesh, is kept
			// disabled, so an instance can switch it back on and the prefab stays whole.
			if (renderer.Enabled == false)
			{
				scene.World.SetEnabled<MeshRenderer>(target, false);
			}
			if (levels is { } range)
			{
				scene.World.AddComponent(target, new LodGroupMember
				{
					FirstLevel = range.First,
					LastLevel = range.Last
				});
			}

			added++;
		}

		return added;
	}

	/// <summary>
	/// Unity's thresholds carry over, since both engines measure the bounds' projected size as a share of the screen
	/// height. Unity measures its group size, the largest axis of the bounds, so the WolfEngine radius is half of it.
	/// </summary>
	private static void AddLodGroup(UnityImportSession session, EditorScene scene, UnityPrefabExport prefab, UnityLodGroupExport group, Entity[] entities)
	{
		if (group.Lods.Count < 2) return;

		if (group.Node != 0)
		{
			session.Warnings.Add($"Prefab '{prefab.Path}' has its LOD group below the root; it is kept there, but placed foliage only reads a root group.");
		}

		if (group.Node >= entities.Length || entities[group.Node] == default) return;

		scene.World.AddComponent(entities[group.Node], new LodGroup
		{
			ScreenSizes = group.Lods.Take(group.Lods.Count - 1).Select(lod => lod.ScreenRelativeTransitionHeight).ToArray(),
			BoundsCenter = UnitySpace.ToVector3(group.LocalReferencePoint),
			BoundsRadius = group.Size * 0.5f
		});
	}

	/// <summary>Imports a mesh's glTF once and returns its submeshes' node ids, in submesh order.</summary>
	internal IReadOnlyList<Guid?> GetMeshes(UnityImportSession session, string meshKey)
	{
		if (session.Meshes.TryGetValue(meshKey, out var known)) return known;

		var meshes = new List<Guid?>();
		var exported = session.Export.Meshes.FirstOrDefault(mesh => mesh.Key == meshKey);
		if (exported is null)
		{
			session.Meshes.Add(meshKey, meshes);
			return meshes;
		}

		var relativeGltf = $"{session.TargetFolder}/Meshes/{Path.GetFileName(exported.File)}";
		var absoluteGltf = _projectService.GetAbsolutePath(relativeGltf);
		Directory.CreateDirectory(Path.GetDirectoryName(absoluteGltf)!);
		var sourceGltf = Path.Combine(session.Export.FolderPath, exported.File);
		File.Copy(sourceGltf, absoluteGltf, overwrite: true);
		File.Copy(Path.ChangeExtension(sourceGltf, ".bin"), Path.ChangeExtension(absoluteGltf, ".bin"), overwrite: true);
		_projectService.RefreshAssetSource(relativeGltf);

		var metadata = _metadataStore.Load(AssetFileExtensions.GetMetaPath(absoluteGltf));
		var byName = metadata.SubAssets
			.Where(subAsset => subAsset.Type == AssetType.Mesh)
			.ToDictionary(subAsset => subAsset.Name, subAsset => subAsset.NodeId, StringComparer.Ordinal);
		for (var submesh = 0; submesh < exported.SubMeshCount; submesh++)
		{
			meshes.Add(byName.TryGetValue($"sub{submesh}", out var id) ? id : null);
		}

		session.Meshes.Add(meshKey, meshes);

		return meshes;
	}

	private Guid GetMaterial(UnityImportSession session, string materialKey)
	{
		// A material shared by a tree and ground cover becomes two, since they shade and move differently.
		var cacheKey = $"{materialKey}|{session.Role}";
		if (session.Materials.TryGetValue(cacheKey, out var known)) return known;

		var exported = session.Export.Materials.FirstOrDefault(material => material.Key == materialKey);
		if (exported is null)
		{
			session.Warnings.Add($"Material '{materialKey}' is not in the export; its renderers use the default material.");
			session.Materials.Add(cacheKey, Guid.Empty);
			return Guid.Empty;
		}

		var plan = UnityMaterialConversion.Describe(
			exported,
			session.Role,
			(unityPath, cutoff) => AlbedoCutsOut(session, unityPath, cutoff));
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

		var albedoSemantic = plan.Type == MaterialAssetType.Opaque ? TextureSemantic.BaseColor : TextureSemantic.BaseColorTransparent;
		// Box-filtered mips lose alpha-tested coverage with distance, the faster the higher the cutoff, so an
		// alpha-tested albedo preserves it at the cutoff its material tests against. Unity's own setting is not used:
		// it preserves coverage at the texture's reference value, which the pack's leaf materials do not test at.
		var coverageCutoff = plan.Type is MaterialAssetType.AlphaTest or MaterialAssetType.Foliage
			? Math.Clamp(plan.AlphaCutoff, 0.01f, 0.99f)
			: 0.0f;
		material.Textures.Albedo = WriteTexture(session, plan.AlbedoPath, "Albedo", albedoSemantic, image => image, coverageCutoff);
		if (coverageCutoff > 0.0f &&
		    string.IsNullOrWhiteSpace(plan.AlbedoPath) == false &&
		    material.Textures.Albedo.NodeId == Guid.Empty)
		{
			// Its cutout lives in the albedo's alpha, so without the texture every card draws whole in the base colour.
			session.Warnings.Add($"Material '{plan.Name}' alpha-tests against albedo '{plan.AlbedoPath}', which did not import; its cards draw solid.");
		}

		material.Textures.Normal = WriteTexture(session, plan.NormalPath, "Normal", TextureSemantic.Normal, image => image);
		if (plan.Mask is { } mask)
		{
			material.Textures.Orm = WriteTexture(session, mask.Path, $"ORM{RangeTag(mask)}", TextureSemantic.MetallicRoughness, image => CreateOrm(image, mask));
		}

		var fileName = session.ReserveName("material", SanitizeFileName(exported.Name));
		var relativePath = $"{session.TargetFolder}/Materials/{fileName}{MaterialAsset.FileExtension}";
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
		var metadata = UnityImportIds.CreateMetadata(
			_projectService,
			_metadataStore,
			relativePath,
			AssetImporterIds.Material,
			AssetType.Material,
			fileName);
		var nodeId = metadata.SubAssets[0].NodeId;
		_materialAssetStore.SaveAsset(absolutePath, material);
		_metadataStore.Save(AssetFileExtensions.GetMetaPath(absolutePath), metadata);
		_projectService.RefreshAssetSource(relativePath);
		session.Materials.Add(cacheKey, nodeId);

		return nodeId;
	}

	/// <summary>
	/// Writes a Water material for a Unity water material, with its normal map and foam texture, and returns its node id.
	/// A material already at that path is kept as it is, so importing again does not undo tuning done since.
	/// </summary>
	public Guid ImportWaterMaterial(
		UnitySceneExport export,
		string unityProjectPath,
		string targetFolder,
		UnityWaterMaterialPlan plan,
		ICollection<string> warnings)
	{
		ArgumentNullException.ThrowIfNull(export);
		ArgumentNullException.ThrowIfNull(plan);
		ArgumentNullException.ThrowIfNull(warnings);

		var session = CreateSession(export, unityProjectPath, targetFolder, warnings, null, UnitySceneImportRequest.DefaultLocalLightIntensityScale);
		var fileName = SanitizeFileName(plan.Name);
		var relativePath = $"{session.TargetFolder}/Materials/{fileName}{MaterialAsset.FileExtension}";
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
		var existingId = Guid.Empty;
		if (File.Exists(metaPath))
		{
			var existing = _metadataStore.Load(metaPath).SubAssets.FirstOrDefault(entry => entry.Type == AssetType.Material);
			existingId = existing?.NodeId ?? Guid.Empty;
			if (File.Exists(absolutePath) && existingId != Guid.Empty)
			{
				return existingId;
			}
		}

		var material = _materialAssetStore.CreateDefault(MaterialAssetType.Water);
		material.BaseColor = new ColorRGBA(plan.ScatterColor.X, plan.ScatterColor.Y, plan.ScatterColor.Z, 1.0f);
		material.NormalScale = plan.NormalScale;
		material.MetallicFactor = 0.0f;
		material.RoughnessFactor = plan.Roughness;
		material.Water = plan.Water;
		material.Textures.Normal = WriteTexture(session, plan.NormalPath, "Normal", TextureSemantic.Normal, image => image);
		material.Textures.Albedo = WriteTexture(session, plan.FoamPath, "Foam", TextureSemantic.BaseColor, image => image);

		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);

		// A replacing import deletes the files it wrote and keeps their meta files, so the material keeps its id.
		var nodeId = existingId != Guid.Empty ? existingId : Guid.NewGuid();
		_materialAssetStore.SaveAsset(absolutePath, material);
		_metadataStore.Save(metaPath, CreateMaterialMetadata(fileName, nodeId));
		_projectService.RefreshAssetSource(relativePath);
		if (plan.Approximations.Count > 0)
		{
			warnings.Add($"Water material '{plan.Name}': {string.Join("; ", plan.Approximations)}.");
		}

		return nodeId;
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

	/// <summary>
	/// Materials sharing a mask with different ranges need different ORM maps, so the ranges name the file, through a hash
	/// that is the same on every import.
	/// </summary>
	private static string RangeTag(UnityMaskConversion mask)
	{
		var identity = mask.MetallicRange == new Vector2(0.0f, 1.0f) &&
		               mask.OcclusionRange == new Vector2(0.0f, 1.0f) &&
		               mask.SmoothnessRange == new Vector2(0.0f, 1.0f);
		if (identity) return string.Empty;

		var ranges = string.Join(
			",",
			new[] { mask.MetallicRange, mask.OcclusionRange, mask.SmoothnessRange }
				.SelectMany(range => new[] { range.X, range.Y })
				.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(ranges));

		return $"_{Convert.ToHexString(hash, 0, 4).ToLowerInvariant()}";
	}

	/// <summary>
	/// Whether a Unity texture has a texel whose alpha falls under <paramref name="cutoff"/>. One that is missing or can't
	/// be read counts as cutting out, which keeps its material alpha-tested as Unity has it; writing the texture reports it.
	/// </summary>
	private static bool AlbedoCutsOut(UnityImportSession session, string unityPath, float cutoff)
	{
		if (session.TextureMinimumAlpha.TryGetValue(unityPath, out var minimum) == false)
		{
			minimum = ReadMinimumAlpha(session, unityPath);
			session.TextureMinimumAlpha.Add(unityPath, minimum);
		}

		return minimum is null || minimum.Value / 255.0f < cutoff;
	}

	private static byte? ReadMinimumAlpha(UnityImportSession session, string unityPath)
	{
		var source = Path.Combine(session.UnityProjectPath, unityPath);
		if (File.Exists(source) == false) return null;
		if (UnityImageFiles.TryLoad(source, unityPath, new List<string>(), out var image) == false) return null;

		var minimum = byte.MaxValue;
		var pixels = image.Pixels;
		for (var offset = 3; offset < pixels.Length; offset += 4)
		{
			minimum = Math.Min(minimum, pixels[offset]);
		}

		return minimum;
	}

	private AssetRef<Texture> WriteTexture(
		UnityImportSession session,
		string? unityPath,
		string kind,
		TextureSemantic semantic,
		Func<RgbaImage, RgbaImage> convert,
		float alphaCoverageCutoff = 0.0f)
	{
		if (string.IsNullOrWhiteSpace(unityPath)) return default;

		var key = $"{unityPath}|{kind}|{semantic}|{alphaCoverageCutoff:0.###}";
		if (session.Textures.TryGetValue(key, out var known))
		{
			return new AssetRef<Texture> { NodeId = known };
		}

		var source = Path.Combine(session.UnityProjectPath, unityPath);
		if (File.Exists(source) == false)
		{
			session.Warnings.Add($"Texture '{unityPath}' was not found in the Unity project.");
			session.Textures.Add(key, Guid.Empty);
			return default;
		}

		if (UnityImageFiles.TryLoad(source, unityPath, session.Warnings, out var image) == false)
		{
			session.Textures.Add(key, Guid.Empty);
			return default;
		}

		var fileName = session.ReserveName("texture", $"{SanitizeFileName(Path.GetFileNameWithoutExtension(unityPath))}_{kind}");
		var relativePath = $"{session.TargetFolder}/Textures/{fileName}.png";
		var ids = UnityImportIds.GetAssetIds(_projectService, _metadataStore, relativePath);
		GeneratedTextureWriter.Write(
			_projectService,
			_metadataStore,
			convert(image),
			relativePath,
			semantic,
			alphaCoverageCutoff);
		var nodeId = UnityImportIds.Restamp(_projectService, _metadataStore, relativePath, ids);
		_projectService.RefreshAssetSource(relativePath);
		session.Textures.Add(key, nodeId);

		return new AssetRef<Texture> { NodeId = nodeId };
	}

	private static AssetSourceMetaFile CreateMaterialMetadata(string name, Guid nodeId)
	{
		return new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = AssetImporterIds.Material,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = nodeId,
					Type = AssetType.Material,
					Name = name
				}
			]
		};
	}

	private static string SanitizeFileName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var cleaned = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();

		return cleaned.Length == 0 ? "Imported" : cleaned;
	}
}
