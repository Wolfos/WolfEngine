using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Importing;
using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Audio;
using WolfEngine.Dialogue;
using ImportImageLoader = WolfEngine.Importing.IImageLoader;

namespace WolfEngine.Editor.Projects;

public interface IProjectAssetPipelineService
{
	internal void InitializeProject(string projectRootPath);
	internal AssetDatabase RefreshProject(string projectRootPath);
	internal AssetDatabase RebuildProject(string projectRootPath);
	AssetDatabase RefreshProjectIncremental(string projectRootPath);
	internal AssetPipelineRefreshResult RefreshProjectIncrementalWithChanges(string projectRootPath) =>
		new(RefreshProjectIncremental(projectRootPath), Array.Empty<Guid>());
	internal IReadOnlyCollection<Guid> ExpandInvalidationClosure(string projectRootPath, IEnumerable<Guid> changedNodeIds);
	internal void RemoveDeletedSource(string projectRootPath, string relativeSourcePath);
	internal void RemoveDeletedSourcesUnderFolder(string projectRootPath, string relativeFolderPath);

	/// <summary>Imports one source again, or removes it from the Library when its file is gone.</summary>
	/// <returns>
	/// What happened to the source. <see cref="AssetSourceImportStatus.Deferred"/> means it needs a service this pipeline
	/// was created without; see <see cref="GetDeferredSources"/>.
	/// </returns>
	AssetSourceImportStatus ReimportSource(string projectRootPath, string relativeSourcePath);

	/// <summary>
	/// The sources in the project that this pipeline deferred because they need a service it was created without, such as
	/// GPU texture compression in a tool that has no renderer, sorted by path. Each keeps its <c>.meta</c> but has no
	/// Library records, so the next refresh by a pipeline that has the service, such as the editor's when it opens the
	/// project, imports it.
	/// </summary>
	IReadOnlyList<DeferredAssetSource> GetDeferredSources(string projectRootPath) => [];

	internal AssetDatabase LoadDatabase(string projectRootPath);
	internal IReadOnlyList<AssetDependencyRecord> GetDependencies(string projectRootPath) => [];
	internal string ImporterVersionFingerprint => string.Empty;
	bool TryGetAsset(string projectRootPath, Guid nodeId, out AssetDatabaseEntry asset);
	bool TryGetPrimaryNodeIdForRelativeSourcePath(string projectRootPath, string relativeSourcePath, out Guid nodeId);
	internal void AssignSceneCellAssetIds(
		string projectRootPath,
		string relativeScenePath,
		EditorSceneAssetFile sceneAsset,
		string globalCellPath,
		IReadOnlyDictionary<Int2, string> spatialCellPaths);
	internal AssetImportResult ImportExternalSource(string projectRootPath, string absoluteSourcePath);
	void InstantiateImportedModel(string projectRootPath, Guid modelNodeId, World world, Vector3? spawnPosition = null);

	/// <summary>Places a linked instance of a prefab in the scene.</summary>
	/// <returns>The instance's root entity, or the default entity when the prefab is empty.</returns>
	Entity InstantiatePrefab(string projectRootPath, Guid prefabNodeId, EditorScene scene, Vector3? spawnPosition = null);
	void InstantiateImportedModel(IAssetCatalog catalog, Guid modelNodeId, World world, Vector3? spawnPosition = null)
	{
		ArgumentNullException.ThrowIfNull(catalog);
		InstantiateImportedModel(catalog.GetAsset(modelNodeId).Mount.RootPath, modelNodeId, world, spawnPosition);
	}
	Entity InstantiatePrefab(IAssetCatalog catalog, Guid prefabNodeId, EditorScene scene, Vector3? spawnPosition = null)
	{
		ArgumentNullException.ThrowIfNull(catalog);
		return InstantiatePrefab(catalog.GetAsset(prefabNodeId).Mount.RootPath, prefabNodeId, scene, spawnPosition);
	}
}

internal readonly record struct AssetPipelineRefreshResult(
	AssetDatabase Database,
	IReadOnlyCollection<Guid> ReimportedNodeIds);

internal sealed class ProjectAssetPipelineService : IProjectAssetPipelineService
{
	private readonly IAssetPipelineIndex _index;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly ImportImageLoader _imageLoader;
	private readonly IDataAssetStore _dataAssetStore;
	private readonly IMaterialAssetStore _materialAssetStore;
	private readonly IThreeDFileImporter _threeDFileImporter;
	private readonly IFontCompiler? _fontCompiler;
	private readonly IComputeShaderCompiler? _computeShaderCompiler;
	private readonly ITextureGpuCompressionService? _textureGpuCompressionService;
	private readonly IProjectTypeResolver? _typeResolver;
	private readonly IEditorNotificationService? _notificationService;
	private readonly IReadOnlyList<AssetImporterDescriptor> _importers;
	private readonly DeferredAssetSourceRegistry _deferredSources = new();
	private Stopwatch? _libraryBuildStopwatch;

	/// <param name="textureGpuCompressionService">
	/// Compresses textures to block-compressed formats on the GPU. Null in a tool that has no renderer: a source with a
	/// texture that needs it is then deferred, see <see cref="AssetSourceImportStatus.Deferred"/>.
	/// </param>
	public ProjectAssetPipelineService(
		IAssetPipelineIndex index,
		IAssetMetadataStore metadataStore,
		ImportImageLoader imageLoader,
		IDataAssetStore dataAssetStore,
		IMaterialAssetStore materialAssetStore,
		IThreeDFileImporter threeDFileImporter,
		ITextureGpuCompressionService? textureGpuCompressionService = null,
		IProjectTypeResolver? typeResolver = null,
		IEditorNotificationService? notificationService = null,
		IFontCompiler? fontCompiler = null,
		IComputeShaderCompiler? computeShaderCompiler = null)
	{
		_index = index ?? throw new ArgumentNullException(nameof(index));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_imageLoader = imageLoader ?? throw new ArgumentNullException(nameof(imageLoader));
		_dataAssetStore = dataAssetStore ?? throw new ArgumentNullException(nameof(dataAssetStore));
		_materialAssetStore = materialAssetStore ?? throw new ArgumentNullException(nameof(materialAssetStore));
		_threeDFileImporter = threeDFileImporter ?? throw new ArgumentNullException(nameof(threeDFileImporter));
		_textureGpuCompressionService = textureGpuCompressionService;
		_typeResolver = typeResolver;
		_notificationService = notificationService;
		_fontCompiler = fontCompiler;
		_computeShaderCompiler = computeShaderCompiler;
		_importers = CreateImporters();
	}

	public void InitializeProject(string projectRootPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		Directory.CreateDirectory(AssetPipelinePaths.GetAssetsPath(projectRootPath));
		Directory.CreateDirectory(AssetPipelinePaths.GetLibraryPath(projectRootPath));
		Directory.CreateDirectory(AssetPipelinePaths.GetImportedRoot(projectRootPath));
		Directory.CreateDirectory(AssetPipelinePaths.GetArtifactsRoot(projectRootPath));
		_index.Initialize(projectRootPath);
	}

	public AssetDatabase RefreshProject(string projectRootPath)
	{
		return RebuildProject(projectRootPath);
	}

	public AssetDatabase RebuildProject(string projectRootPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		BeginLibraryBuildDiagnostics("Rebuild started.");
		try
		{
			LogLibraryBuildStage("Recreating Library directory.");
			RecreateLibrary(projectRootPath);
			LogLibraryBuildStage("Library directory recreated; beginning source import.");
			var database = ImportAllSupportedSources(projectRootPath, loadExistingSources: false);
			LogLibraryBuildStage($"Rebuild completed with {database.Assets.Count} asset nodes.");
			return database;
		}
		catch
		{
			LogLibraryBuildStage("Rebuild failed.");
			throw;
		}
		finally
		{
			_libraryBuildStopwatch = null;
		}
	}

	public AssetDatabase RefreshProjectIncremental(string projectRootPath)
	{
		return RefreshProjectIncrementalWithChanges(projectRootPath).Database;
	}

	public AssetPipelineRefreshResult RefreshProjectIncrementalWithChanges(string projectRootPath)
	{
		var reimportedSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var database = ImportAllSupportedSources(projectRootPath, loadExistingSources: true, reimportedSourcePaths);
		var reimportedNodeIds = database.Assets
			.Where(asset => reimportedSourcePaths.Contains(asset.RelativeSourcePath))
			.Select(asset => asset.Id)
			.ToArray();
		return new AssetPipelineRefreshResult(database, reimportedNodeIds);
	}

	public IReadOnlyCollection<Guid> ExpandInvalidationClosure(string projectRootPath, IEnumerable<Guid> changedNodeIds)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentNullException.ThrowIfNull(changedNodeIds);

		InitializeProject(projectRootPath);

		var invalidatedNodeIds = changedNodeIds
			.Where(nodeId => nodeId != Guid.Empty)
			.ToHashSet();
		if (invalidatedNodeIds.Count == 0)
		{
			return [];
		}

		var reverseDependencies = new Dictionary<Guid, List<Guid>>();
		foreach (var dependency in _index.GetDependencies(projectRootPath))
		{
			if (reverseDependencies.TryGetValue(dependency.ToNodeId, out var dependents) == false)
			{
				dependents = [];
				reverseDependencies[dependency.ToNodeId] = dependents;
			}

			dependents.Add(dependency.FromNodeId);
		}

		var queue = new Queue<Guid>(invalidatedNodeIds);
		while (queue.Count > 0)
		{
			var nodeId = queue.Dequeue();
			if (reverseDependencies.TryGetValue(nodeId, out var dependents) == false)
			{
				continue;
			}

			for (var i = 0; i < dependents.Count; i++)
			{
				if (invalidatedNodeIds.Add(dependents[i]))
				{
					queue.Enqueue(dependents[i]);
				}
			}
		}

		return invalidatedNodeIds.ToArray();
	}

	public void RemoveDeletedSource(string projectRootPath, string relativeSourcePath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentException.ThrowIfNullOrWhiteSpace(relativeSourcePath);
		InitializeProject(projectRootPath);

		var normalizedRelativePath = NormalizeRelativePath(relativeSourcePath);
		_deferredSources.Remove(projectRootPath, normalizedRelativePath);
		if (_index.TryGetSourceByRelativePath(projectRootPath, normalizedRelativePath, out var existingSource) == false)
		{
			return;
		}

		DeleteSourceArtifacts(projectRootPath, existingSource.SourceId);
		_index.DeleteSource(projectRootPath, existingSource.SourceId);
	}

	public void RemoveDeletedSourcesUnderFolder(string projectRootPath, string relativeFolderPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentException.ThrowIfNullOrWhiteSpace(relativeFolderPath);
		InitializeProject(projectRootPath);

		var normalizedFolderPath = NormalizeRelativePath(relativeFolderPath).TrimEnd('/');
		_deferredSources.RemoveUnderFolder(projectRootPath, normalizedFolderPath);
		var sourcesToDelete = _index.GetSources(projectRootPath)
			.Where(source =>
				source.RelativeSourcePath.StartsWith(normalizedFolderPath + "/", StringComparison.OrdinalIgnoreCase))
			.ToList();

		for (var i = 0; i < sourcesToDelete.Count; i++)
		{
			DeleteSourceArtifacts(projectRootPath, sourcesToDelete[i].SourceId);
			_index.DeleteSource(projectRootPath, sourcesToDelete[i].SourceId);
		}
	}

	public AssetSourceImportStatus ReimportSource(string projectRootPath, string relativeSourcePath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentException.ThrowIfNullOrWhiteSpace(relativeSourcePath);
		InitializeProject(projectRootPath);

		var normalizedRelativePath = NormalizeRelativePath(relativeSourcePath);
		_index.TryGetSourceByRelativePath(projectRootPath, normalizedRelativePath, out var existingSource);
		var absoluteSourcePath = GetAbsolutePath(projectRootPath, normalizedRelativePath);
		if (File.Exists(absoluteSourcePath) == false)
		{
			_deferredSources.Remove(projectRootPath, normalizedRelativePath);
			if (existingSource is not null)
			{
				DeleteSourceArtifacts(projectRootPath, existingSource.SourceId);
				_index.DeleteSource(projectRootPath, existingSource.SourceId);
			}

			return AssetSourceImportStatus.Removed;
		}

		if (TryGetImporterForPath(normalizedRelativePath, out _) == false)
		{
			throw new InvalidOperationException($"Unsupported asset source '{normalizedRelativePath}'.");
		}

		var status = ImportSource(projectRootPath, absoluteSourcePath, normalizedRelativePath, existingSource);
		if (status == AssetSourceImportStatus.Deferred)
		{
			// A deferred rig is out of the index until it is imported, and that refresh rebinds the sources bound to it.
			return status;
		}

        var rigIds = _metadataStore.Load(absoluteSourcePath + ".meta").SubAssets.Where(a => a.Type == AssetType.Skeleton).Select(a => a.NodeId).ToHashSet();
        if (rigIds.Count > 0 && !IsRigBoundSource(absoluteSourcePath))
            foreach (var source in _index.GetSources(projectRootPath))
            {
                var path = GetAbsolutePath(projectRootPath, source.RelativeSourcePath);
                if (path == absoluteSourcePath || !IsRigBoundSource(path)) continue;
                if (rigIds.Contains(_metadataStore.Load(path + ".meta").GetImportSettingsOrDefault(() => new ModelImportSettings()).AnimationSkeletonId))
                    ImportSource(projectRootPath, path, source.RelativeSourcePath, source);
            }

		return status;
	}

	public IReadOnlyList<DeferredAssetSource> GetDeferredSources(string projectRootPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);

		return _deferredSources.Get(projectRootPath);
	}

	public AssetDatabase LoadDatabase(string projectRootPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		_index.Initialize(projectRootPath);
		var nodes = _index.GetNodes(projectRootPath);
		return new AssetDatabase
		{
			Assets = nodes.Select(node => CreateDatabaseEntry(projectRootPath, node)).ToList()
		};
	}

	IReadOnlyList<AssetDependencyRecord> IProjectAssetPipelineService.GetDependencies(string projectRootPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		return _index.GetDependencies(projectRootPath);
	}

	public string ImporterVersionFingerprint => string.Join(';', _importers
		.OrderBy(importer => importer.Id, StringComparer.Ordinal)
		.Select(importer => $"{importer.Id}:{importer.Version}"));

	public bool TryGetAsset(string projectRootPath, Guid nodeId, out AssetDatabaseEntry asset)
	{
		if (_index.TryGetNode(projectRootPath, nodeId, out var node) == false)
		{
			asset = null!;
			return false;
		}

		asset = CreateDatabaseEntry(projectRootPath, node);
		return true;
	}

	public bool TryGetPrimaryNodeIdForRelativeSourcePath(string projectRootPath, string relativeSourcePath,
		out Guid nodeId)
	{
		nodeId = Guid.Empty;
		if (_index.TryGetSourceByRelativePath(projectRootPath, relativeSourcePath, out var source) == false)
		{
			return false;
		}

		var nodes = _index.GetNodes(projectRootPath)
			.Where(candidate => candidate.SourceId == source.SourceId)
			.OrderBy(candidate => candidate.NodeKey, StringComparer.Ordinal)
			.ToList();
		var primary =
			nodes.FirstOrDefault(candidate => string.Equals(candidate.NodeKey, "main", StringComparison.Ordinal))
			?? nodes.FirstOrDefault(candidate => string.Equals(candidate.NodeKey, "scene", StringComparison.Ordinal))
			?? nodes.FirstOrDefault();
		if (primary is null)
		{
			return false;
		}

		nodeId = primary.NodeId;
		return true;
	}

	public void AssignSceneCellAssetIds(
		string projectRootPath,
		string relativeScenePath,
		EditorSceneAssetFile sceneAsset,
		string globalCellPath,
		IReadOnlyDictionary<Int2, string> spatialCellPaths)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentException.ThrowIfNullOrWhiteSpace(relativeScenePath);
		ArgumentNullException.ThrowIfNull(sceneAsset);
		ArgumentException.ThrowIfNullOrWhiteSpace(globalCellPath);
		ArgumentNullException.ThrowIfNull(spatialCellPaths);

		var sceneName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(relativeScenePath));
		sceneAsset.GlobalCellId = AssignSceneCellAssetId(
			projectRootPath,
			globalCellPath,
			EditorSceneAssetFile.GetGlobalCellAssetName(sceneName));

		for (var i = 0; i < sceneAsset.SpatialCells.Count; i++)
		{
			var spatialCell = sceneAsset.SpatialCells[i];
			var coordinates = spatialCell.ToCoordinates();
			if (spatialCellPaths.TryGetValue(coordinates, out var spatialCellPath) == false)
			{
				throw new InvalidOperationException($"Missing save path for scene cell '{coordinates.X}, {coordinates.Y}'.");
			}

			spatialCell.CellId = AssignSceneCellAssetId(
				projectRootPath,
				spatialCellPath,
				EditorSceneAssetFile.GetSpatialCellAssetName(sceneName, coordinates));
		}
	}

	private Guid AssignSceneCellAssetId(string projectRootPath, string relativeCellPath, string assetName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(relativeCellPath);

		InitializeProject(projectRootPath);
		var absoluteCellPath = GetAbsolutePath(projectRootPath, relativeCellPath);
		var absoluteMetaPath = AssetFileExtensions.GetMetaPath(absoluteCellPath);
		var metadata = LoadOrCreateMetadata(absoluteMetaPath, relativeCellPath);
		metadata.ImporterId = AssetImporterIds.SceneCell;
		metadata.ImporterVersion = 1;
		metadata.ImportSettingsJson = "{}";
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.SceneCell, assetName);

		_metadataStore.Save(absoluteMetaPath, metadata);
		return nodeId;
	}

	AssetImportResult IProjectAssetPipelineService.ImportExternalSource(string projectRootPath, string absoluteSourcePath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentException.ThrowIfNullOrWhiteSpace(absoluteSourcePath);

		var extension = Path.GetExtension(absoluteSourcePath).ToLowerInvariant();
		var destinationFolder = AssetPipelinePaths.GetAssetsPath(projectRootPath);
		Directory.CreateDirectory(destinationFolder);

		var baseName = Path.GetFileNameWithoutExtension(absoluteSourcePath);
		var destinationPath = GetUniqueDestinationPath(destinationFolder, baseName, extension);
		File.Copy(absoluteSourcePath, destinationPath, overwrite: false);

		var relativePath = ToProjectRelativePath(projectRootPath, destinationPath);
		ImportSource(projectRootPath, destinationPath, relativePath, existingSource: null);
		if (TryGetPrimaryNodeIdForRelativeSourcePath(projectRootPath, relativePath, out var nodeId))
		{
			var source = _index.GetSources(projectRootPath)
				.First(record =>
					string.Equals(record.RelativeSourcePath, relativePath, StringComparison.OrdinalIgnoreCase));
			return new AssetImportResult
			{
				PrimaryNodeId = nodeId,
				PrimarySourceId = source.SourceId
			};
		}

		return new AssetImportResult();
	}

	public void InstantiateImportedModel(string projectRootPath, Guid modelNodeId, World world, Vector3? spawnPosition = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentNullException.ThrowIfNull(world);
		if (_index.TryGetNode(projectRootPath, modelNodeId, out var modelNode) == false)
		{
			throw new InvalidOperationException($"3D model node '{modelNodeId}' was not found.");
		}

		if (modelNode.Type != AssetType.Model3D)
		{
			throw new InvalidOperationException($"Asset node '{modelNodeId}' is not a 3D model.");
		}

		var summary = AssetPipelineSerialization.Deserialize<Model3DAssetSummary>(modelNode.SummaryJson);
		var absoluteModelPath = GetAbsolutePath(projectRootPath, summary.RelativeImportedModelPath);
		InstantiateImportedModelFile(modelNodeId, world, spawnPosition, absoluteModelPath);
	}

	public void InstantiateImportedModel(IAssetCatalog catalog, Guid modelNodeId, World world, Vector3? spawnPosition = null)
	{
		ArgumentNullException.ThrowIfNull(catalog);
		ArgumentNullException.ThrowIfNull(world);
		var mountedModel = catalog.GetAsset(modelNodeId);
		if (mountedModel.Asset.Type != AssetType.Model3D)
			throw new InvalidOperationException($"Asset node '{modelNodeId}' is not a 3D model.");
		var summary = AssetPipelineSerialization.Deserialize<Model3DAssetSummary>(mountedModel.Asset.SummaryJson);
		InstantiateImportedModelFile(
			modelNodeId, world, spawnPosition, mountedModel.Mount.GetAbsolutePath(summary.RelativeImportedModelPath));
	}

	private void InstantiateImportedModelFile(
		Guid modelNodeId,
		World world,
		Vector3? spawnPosition,
		string absoluteModelPath)
	{
		var modelFile =
			AssetPipelineSerialization.Deserialize<ImportedModelAssetFile>(File.ReadAllText(absoluteModelPath));
		if (modelFile.Nodes.Count == 0)
		{
			return;
		}

		var rootCount = modelFile.Nodes.Count(node => node.ParentIndex < 0);
		if (rootCount == 0)
		{
			throw new InvalidDataException($"Imported model '{modelNodeId}' does not contain a root node.");
		}

		if (rootCount == 1)
		{
			var rootEntity = CreateModelNodeEntities(modelFile.Nodes, world, rootParent: null, modelFile);
			var rootLocal = modelFile.Nodes.First(node => node.ParentIndex < 0).LocalTransform;
			AddModelLodGroup(world, rootEntity, modelFile.LodGroup, rootLocal);
			ApplySpawnPosition(world, rootEntity, spawnPosition);
			return;
		}

		var wrapper =
			world.CreateEntity(string.IsNullOrWhiteSpace(modelFile.Name) ? "Imported 3D Model" : modelFile.Name);
		world.AddTransform(wrapper, System.Numerics.Matrix4x4.Identity);
		CreateModelNodeEntities(modelFile.Nodes, world, wrapper, modelFile);
		AddModelLodGroup(world, wrapper, modelFile.LodGroup, System.Numerics.Matrix4x4.Identity);

		ApplySpawnPosition(world, wrapper, spawnPosition);
	}

	/// <summary>
	/// Adds a model's generated <see cref="LodGroup"/> to the entity its renderers hang from. The group's bounds are in
	/// the model's space, so they are moved into that entity's local space.
	/// </summary>
	private static void AddModelLodGroup(World world, Entity groupEntity, ImportedModelLodGroup? lodGroup, Matrix4x4 entityLocal)
	{
		if (lodGroup is null ||
		    lodGroup.BoundsRadius <= 0.0f ||
		    Matrix4x4.Invert(entityLocal, out var toEntity) == false)
		{
			return;
		}

		var scale = MathF.Max(
			new Vector3(toEntity.M11, toEntity.M12, toEntity.M13).Length(),
			MathF.Max(
				new Vector3(toEntity.M21, toEntity.M22, toEntity.M23).Length(),
				new Vector3(toEntity.M31, toEntity.M32, toEntity.M33).Length()));
		world.AddComponent(groupEntity, new LodGroup
		{
			ScreenSizes = lodGroup.ScreenSizes.ToArray(),
			BoundsCenter = Vector3.Transform(lodGroup.BoundsCenter, toEntity),
			BoundsRadius = lodGroup.BoundsRadius * scale
		});
	}

	public Entity InstantiatePrefab(string projectRootPath, Guid prefabNodeId, EditorScene scene, Vector3? spawnPosition = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(scene.World);
		if (_index.TryGetNode(projectRootPath, prefabNodeId, out var prefabNode) == false)
		{
			throw new InvalidOperationException($"Prefab node '{prefabNodeId}' was not found.");
		}

		if (prefabNode.Type != AssetType.Prefab)
		{
			throw new InvalidOperationException($"Asset node '{prefabNodeId}' is not a prefab.");
		}

		var prefabFile = PrefabAssetFile.Load(GetAbsolutePath(projectRootPath, prefabNode.RelativeAssetPath));
		if (prefabFile.RootEntityId == Guid.Empty)
		{
			return default;
		}

		var entitiesById = prefabFile.Entities.ToDictionary(entity => entity.EntityId);
		var childrenByParent = BuildPrefabChildrenMap(prefabFile.Entities);
		if (entitiesById.TryGetValue(prefabFile.RootEntityId, out var rootEntity) == false)
		{
			throw new InvalidOperationException(
				$"Prefab '{prefabNodeId}' does not contain root entity '{prefabFile.RootEntityId}'.");
		}

		var skippedComponents = new List<string>();
		var instantiatedRoot = InstantiatePrefabEntities(
			scene, projectRootPath, prefabNodeId, rootEntity, entitiesById, childrenByParent, skippedComponents);
		ApplySpawnPosition(scene.World, instantiatedRoot, spawnPosition);
		ReportSkippedPrefabComponents(prefabNode.RelativeAssetPath, skippedComponents);

		return instantiatedRoot;
	}

	private Entity CreateModelNodeEntities(
		IReadOnlyList<ImportedModelAssetNode> nodes,
		World world,
		Entity? rootParent,
		ImportedModelAssetFile? modelFile = null)
	{
		var entities = new Entity[nodes.Count];
		Entity? firstRoot = null;
		var skinnedMeshEntities = new List<Entity>();
		var sockets = new List<(Entity Entity, string Bone)>();

		for (var nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
		{
			var node = nodes[nodeIndex];
			var entity = world.CreateEntity(node.Name);
			entities[nodeIndex] = entity;

			if (node.ParentIndex >= 0)
			{
				if (node.ParentIndex >= nodeIndex)
				{
					throw new InvalidDataException(
						$"Imported model node {nodeIndex} has invalid parent index {node.ParentIndex}; parents must precede children.");
				}

				world.SetParent(entity, entities[node.ParentIndex]);
			}
			else
			{
				firstRoot ??= entity;
				if (rootParent is { } parentEntity)
				{
					world.SetParent(entity, parentEntity);
				}
			}

			if (node.BoneParentName is { } bone) sockets.Add((entity, bone));
			world.AddTransform(entity, node.LocalTransform);
			for (var meshIndex = 0; meshIndex < node.Meshes.Count; meshIndex++)
			{
				var meshInstance = node.Meshes[meshIndex];
				var meshEntity = node.Meshes.Count == 1 ? entity : world.CreateEntity(meshInstance.Name);
				if (node.Meshes.Count > 1)
				{
					world.SetParent(meshEntity, entity);
					world.AddTransform(meshEntity, System.Numerics.Matrix4x4.Identity);
				}

				var material = AssetDatabase.GetInstance<Material>(meshInstance.MaterialNodeId);
				var mesh = AssetDatabase.GetInstance<Mesh>(meshInstance.MeshNodeId);
				if (material is null || mesh is null)
				{
					continue;
				}

				if (meshInstance.SkeletonNodeId != Guid.Empty && mesh.IsSkinned)
				{
					world.AddComponent(meshEntity, SkinnedMeshRenderer.Create(
						new AssetRef<Mesh> { NodeId = meshInstance.MeshNodeId },
						new AssetRef<Material> { NodeId = meshInstance.MaterialNodeId },
						new AssetRef<Skeleton> { NodeId = meshInstance.SkeletonNodeId },
						// Patched once the animator's owning entity is known, below.
						default));
					world.GetComponent<SkinnedMeshRenderer>(meshEntity).MeshBindToRig = node.SkinBindToRig;
					skinnedMeshEntities.Add(meshEntity);
					continue;
				}

				world.AddComponent(meshEntity, new MeshRenderer
				{
					MeshAsset = new AssetRef<Mesh> { NodeId = meshInstance.MeshNodeId },
					MaterialAsset = new AssetRef<Material> { NodeId = meshInstance.MaterialNodeId },
					Material = material,
					Mesh = mesh
				});
			}
		}

		var resolvedRoot = firstRoot ?? throw new InvalidDataException("Imported model does not contain a root node.");

		if (skinnedMeshEntities.Count > 0)
		{
			AttachModelAnimator(world, rootParent ?? resolvedRoot, skinnedMeshEntities, modelFile);
		}

		var animatorRoot = rootParent ?? resolvedRoot;
		foreach (var attachment in sockets)
		{
			var socket = world.CreateEntity(attachment.Bone + " socket");
			world.SetParent(socket, animatorRoot);
			world.AddTransform(socket, System.Numerics.Matrix4x4.Identity);
			world.AddComponent(socket, new ExposedBone(animatorRoot, attachment.Bone));
			world.SetParent(attachment.Entity, socket);
		}
		return resolvedRoot;
	}

	/// <summary>
	/// Gives a skinned model one animator that every skinned mesh in it shares. Body and clothing
	/// meshes are separate renderers but a single skeleton, so a per-mesh animator would evaluate
	/// the same pose repeatedly and let the parts drift out of sync.
	/// </summary>
	private static void AttachModelAnimator(
		World world,
		Entity animatorEntity,
		IReadOnlyList<Entity> skinnedMeshEntities,
		ImportedModelAssetFile? modelFile)
	{
		var skeletonNodeId = modelFile?.SkeletonNodeIds.FirstOrDefault() ?? Guid.Empty;


		if (skeletonNodeId != Guid.Empty && world.HasComponent<Animator>(animatorEntity) == false)
		{
			world.AddComponent(animatorEntity, Animator.Create(
				new AssetRef<Skeleton> { NodeId = skeletonNodeId },
				default));
		}

		for (var i = 0; i < skinnedMeshEntities.Count; i++)
		{
			ref var renderer = ref world.GetComponent<SkinnedMeshRenderer>(skinnedMeshEntities[i]);
			renderer.AnimatorEntity = animatorEntity;
		}
	}

	private AssetSourceImportStatus ImportSource(string projectRootPath, string absoluteSourcePath, string relativeSourcePath,
		AssetSourceRecord? existingSource)
	{
		var absoluteMetaPath = AssetFileExtensions.GetMetaPath(absoluteSourcePath);
		var relativeMetaPath = AssetFileExtensions.GetRelativeMetaPath(relativeSourcePath);
		var metadata = LoadOrCreateMetadata(absoluteMetaPath, relativeSourcePath);
		ApplyIndexedIdentity(projectRootPath, existingSource, metadata);

		if (TryGetImporterById(metadata.ImporterId, out var importer) == false)
		{
			throw new InvalidOperationException(
				$"Unsupported importer '{metadata.ImporterId}' for '{relativeSourcePath}'.");
		}

		metadata.ImporterVersion = importer.Version;

		var sourceContentHash = importer.ComputeSourceContentHash(absoluteSourcePath);
		var sourceInfo = new FileInfo(absoluteSourcePath);

		var sourceRecord = new AssetSourceRecord
		{
			SourceId = metadata.SourceId,
			RelativeSourcePath = relativeSourcePath,
			RelativeMetaPath = relativeMetaPath,
			ImporterId = metadata.ImporterId,
			ImporterVersion = metadata.ImporterVersion,
			SourceContentHash = sourceContentHash,
			SourceFileSize = sourceInfo.Length,
			SourceLastWriteTimeUtcTicks = sourceInfo.LastWriteTimeUtc.Ticks,
			ImportSettingsJson = NormalizeImportSettingsJson(metadata)
		};

		LogLibraryBuildStage($"Importing '{relativeSourcePath}' with '{importer.Id}' ({sourceInfo.Length / (1024.0 * 1024.0):F1} MiB).");
		ImportGraph importGraph;
		try
		{
			importGraph = importer.Import(projectRootPath, absoluteSourcePath, relativeSourcePath, relativeMetaPath,
				metadata);
		}
		catch (DeferredImportException deferral)
		{
			DeferSource(projectRootPath, relativeSourcePath, absoluteMetaPath, metadata, existingSource, deferral.Message);

			return AssetSourceImportStatus.Deferred;
		}

		var activeKeys = importGraph.Nodes.Select(node => node.NodeKey).ToHashSet(StringComparer.Ordinal);
		metadata.SubAssets = metadata.SubAssets
			.Where(entry => activeKeys.Contains(entry.Key))
			.ToList();

		_metadataStore.Save(absoluteMetaPath, metadata);
		_index.UpsertSourceGraph(projectRootPath, sourceRecord, importGraph.Nodes, importGraph.Artifacts,
			importGraph.Dependencies);
		_deferredSources.Remove(projectRootPath, relativeSourcePath);
		LogLibraryBuildStage($"Finished '{relativeSourcePath}' ({importGraph.Nodes.Count} nodes, {importGraph.Artifacts.Count} artifacts).");

		return AssetSourceImportStatus.Imported;
	}

	/// <summary>
	/// Leaves a source that needs a service this pipeline lacks unimported. Its <c>.meta</c> is saved, so the ids it
	/// already gave out stay valid for the assets that reference it. Everything an earlier or partial import wrote for it
	/// is removed from the Library: with no index record, the next refresh imports it however its file and settings
	/// compare with an earlier import, and nothing reads artifacts that no longer match the source.
	/// </summary>
	private void DeferSource(
		string projectRootPath,
		string relativeSourcePath,
		string absoluteMetaPath,
		AssetSourceMetaFile metadata,
		AssetSourceRecord? existingSource,
		string reason)
	{
		_metadataStore.Save(absoluteMetaPath, metadata);
		if (existingSource is not null)
		{
			DeleteIndexedSource(projectRootPath, existingSource.SourceId);
		}

		DeleteLibraryFiles(projectRootPath, metadata.SourceId, metadata.SubAssets.Select(subAsset => subAsset.NodeId));
		_deferredSources.Add(projectRootPath, relativeSourcePath, reason);
		LogLibraryBuildStage($"Deferred '{relativeSourcePath}': {reason}");
	}

	private void ApplyIndexedIdentity(string projectRootPath, AssetSourceRecord? existingSource,
		AssetSourceMetaFile metadata)
	{
		if (existingSource is null)
		{
			if (metadata.SourceId == Guid.Empty)
			{
				metadata.SourceId = Guid.NewGuid();
			}

			return;
		}

		metadata.SourceId = existingSource.SourceId;
		if (metadata.SubAssets.Count > 0)
		{
			return;
		}

		var indexedNodes = _index.GetNodes(projectRootPath)
			.Where(node => node.SourceId == existingSource.SourceId)
			.OrderBy(node => node.NodeKey, StringComparer.Ordinal)
			.ToList();
		for (var i = 0; i < indexedNodes.Count; i++)
		{
			metadata.SubAssets.Add(new AssetSubAssetManifestEntry
			{
				Key = indexedNodes[i].NodeKey,
				NodeId = indexedNodes[i].NodeId,
				Type = indexedNodes[i].Type,
				Name = indexedNodes[i].Name
			});
		}
	}

	private ImportGraph ImportTextureSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var importSettings = metadata.GetImportSettingsOrDefault(() => new TextureImportSettings());
		var semantic = importSettings.TextureSemantic;
		LogLibraryBuildStage($"Decoding texture '{relativeSourcePath}' ({semantic}).");
		var importedTexture = _imageLoader.Load(absoluteSourcePath, semantic);
		LogLibraryBuildStage($"Decoded texture '{relativeSourcePath}' ({importedTexture.Width}x{importedTexture.Height}).");
		if (importSettings.Shape == TextureShape.Cube)
		{
			importedTexture = CubemapConverter.Convert(
				importedTexture,
				importSettings.CubemapFaceSize,
				importSettings.MaxResolution);
			LogLibraryBuildStage($"Converted texture '{relativeSourcePath}' to a cube ({importedTexture.Width}x{importedTexture.Height} faces).");
		}

		if (importSettings.PreserveAlphaCoverage &&
		    importedTexture.Format == TextureFormat.Rgba8Unorm &&
		    importedTexture.Dimension == TextureDimension.Texture2D)
		{
			importedTexture = importedTexture with
			{
				AlphaCoverageCutoff = Math.Clamp(importSettings.AlphaCoverageCutoff, 0.01f, 0.99f)
			};
		}

		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.Texture2D,
			Path.GetFileNameWithoutExtension(relativeSourcePath));
		var relativeImportedPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ImportedFolderName,
			metadata.SourceId.ToString("D"),
			"texture.bin"));
		var runtimeArtifacts = WriteTextureArtifacts(projectRootPath, nodeId, relativeImportedPath, importedTexture);

		var summary = new TextureAssetSummary
		{
			RelativeSourceAssetPath = relativeSourcePath,
			RelativeImportedPath = relativeImportedPath,
			RelativeRuntimeArtifactPath = string.Empty,
			Width = importedTexture.Width,
			Height = importedTexture.Height,
			Channels = importedTexture.Channels,
			Semantic = importedTexture.Semantic,
			SourceExtension = Path.GetExtension(relativeSourcePath).ToLowerInvariant(),
			Dimension = importedTexture.Dimension,
			IsHdr = importedTexture.IsHdr
		};

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.Texture2D,
					NodeKey = "main",
					Name = Path.GetFileNameWithoutExtension(relativeSourcePath),
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts = runtimeArtifacts,
			Dependencies = []
		};
	}

	private ImportGraph ImportFontSource(string projectRootPath, string absoluteSourcePath,
		string relativeSourcePath, string relativeMetaPath, AssetSourceMetaFile metadata)
	{
		var compiler = _fontCompiler ?? throw new InvalidOperationException("Font import requires editor tooling registration.");
		var settings = metadata.GetImportSettingsOrDefault(() => new FontImportSettings());
		var name = Path.GetFileNameWithoutExtension(relativeSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.Font, name);
		var folder = NormalizeRelativePath(Path.Combine(AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ArtifactsFolderName, nodeId.ToString("D")));
		var result = compiler.Compile(absoluteSourcePath, GetAbsolutePath(projectRootPath, folder), settings);
		return new ImportGraph
		{
			Nodes = [new AssetNodeRecord
			{
				NodeId = nodeId, SourceId = metadata.SourceId, Type = AssetType.Font, NodeKey = "main", Name = name,
				RelativeSourcePath = relativeSourcePath, RelativeAssetPath = folder + "/font.wolffont",
				RelativeMetaPath = relativeMetaPath, SummaryJson = AssetPipelineSerialization.Serialize(result.Summary)
			}],
			Artifacts = [Artifact("runtime-font", "RuntimeFont", result.ArtifactPath),
				Artifact("font-atlas", "FontAtlasPreview", result.AtlasPath), Artifact("font-preview", "FontTextPreview", result.PreviewPath)],
			Dependencies = []
		};

		AssetArtifactRecord Artifact(string key, string kind, string path) => new()
		{
			NodeId = nodeId, ArtifactKey = key, Kind = kind, Target = "generic",
			RelativePath = NormalizeRelativePath(Path.GetRelativePath(projectRootPath, path)),
			ContentHash = AssetHashing.ComputeFileHash(path), ByteSize = new FileInfo(path).Length, ChunkCount = 1
		};
	}

	private ImportGraph ImportAudioSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var settings = metadata.GetImportSettingsOrDefault(() => new AudioImportSettings());
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.AudioClip,
			Path.GetFileNameWithoutExtension(relativeSourcePath));
		var relativeArtifactPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ArtifactsFolderName,
			nodeId.ToString("D"),
			"audio" + AudioAssetConstants.RuntimeArtifactExtension));
		var absoluteArtifactPath = GetAbsolutePath(projectRootPath, relativeArtifactPath);
		Directory.CreateDirectory(Path.GetDirectoryName(absoluteArtifactPath)!);
		var result = AudioCooker.Cook(absoluteSourcePath, absoluteArtifactPath, settings);
		var info = new FileInfo(absoluteArtifactPath);
		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.AudioClip,
					NodeKey = "main",
					Name = Path.GetFileNameWithoutExtension(relativeSourcePath),
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(result.Summary)
				}
			],
			Artifacts =
			[
				new AssetArtifactRecord
				{
					NodeId = nodeId,
					ArtifactKey = "runtime-audio",
					Kind = AudioAssetConstants.RuntimeArtifactKind,
					Target = AudioAssetConstants.RuntimeArtifactTarget,
					RelativePath = relativeArtifactPath,
					ContentHash = AssetHashing.ComputeFileHash(absoluteArtifactPath),
					ByteSize = info.Length,
					ChunkIndex = 0,
					ChunkCount = 1,
					StreamGroup = result.Summary.StorageMode == AudioStorageMode.Streaming ? "audio-streaming" : "audio-sfx",
					MetadataJson = AssetPipelineSerialization.Serialize(result.Header)
				}
			],
			Dependencies = []
		};
	}

	private ImportGraph ImportYarnProjectSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var name = Path.GetFileNameWithoutExtension(relativeSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.YarnProject, name);
		var relativeArtifactPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ArtifactsFolderName,
			nodeId.ToString("D"),
			YarnProjectConstants.RuntimeArtifactFileName));
		var absoluteArtifactPath = GetAbsolutePath(projectRootPath, relativeArtifactPath);
		LogLibraryBuildStage($"Compiling Yarn project '{relativeSourcePath}'.");
		var summary = YarnProjectCompiler.Compile(projectRootPath, absoluteSourcePath, absoluteArtifactPath);
		var info = new FileInfo(absoluteArtifactPath);
		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.YarnProject,
					NodeKey = "main",
					Name = name,
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts =
			[
				new AssetArtifactRecord
				{
					NodeId = nodeId,
					ArtifactKey = "runtime-yarn-project",
					Kind = YarnProjectConstants.RuntimeArtifactKind,
					Target = YarnProjectConstants.RuntimeArtifactTarget,
					RelativePath = relativeArtifactPath,
					ContentHash = AssetHashing.ComputeFileHash(absoluteArtifactPath),
					ByteSize = info.Length,
					ChunkIndex = 0,
					ChunkCount = 1
				}
			],
			Dependencies = []
		};
	}

	/// <summary>
	/// Lists a <c>.yarn</c> file in Assets. It has no artifact of its own: its <c>.yarnproject</c> compiles it together with
	/// the project's other scripts.
	/// </summary>
	private ImportGraph ImportYarnScriptSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var name = Path.GetFileNameWithoutExtension(relativeSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.YarnScript, name);
		var summary = YarnScriptSummary.Parse(File.ReadAllText(absoluteSourcePath));
		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.YarnScript,
					NodeKey = "main",
					Name = name,
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts = [],
			Dependencies = []
		};
	}

	private ImportGraph ImportColorLookupTableSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var name = Path.GetFileNameWithoutExtension(relativeSourcePath);
		LogLibraryBuildStage($"Parsing colour lookup table '{relativeSourcePath}'.");
		var lut = CubeLutParser.Parse(absoluteSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.ColorLookupTable, name);
		// Half-float texels are identical on every backend, so a single target-agnostic artifact is cooked.
		var relativeArtifactPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ArtifactsFolderName,
			nodeId.ToString("D"),
			"lut.bin"));
		var absoluteArtifactPath = GetAbsolutePath(projectRootPath, relativeArtifactPath);
		ColorLookupTableArtifactSerializer.Write(absoluteArtifactPath, ColorLookupTableArtifactSerializer.CreateArtifact(lut));
		var info = new FileInfo(absoluteArtifactPath);
		var summary = new ColorLookupTableAssetSummary
		{
			Title = lut.Title,
			Size = lut.Size
		};

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.ColorLookupTable,
					NodeKey = "main",
					Name = name,
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts =
			[
				new AssetArtifactRecord
				{
					NodeId = nodeId,
					ArtifactKey = "runtime-lut",
					Kind = ColorLookupTableArtifactSerializer.ArtifactKind,
					Target = "generic",
					RelativePath = relativeArtifactPath,
					ContentHash = AssetHashing.ComputeFileHash(absoluteArtifactPath),
					ByteSize = info.Length,
					ChunkIndex = 0,
					ChunkCount = 1
				}
			],
			Dependencies = []
		};
	}

	private ImportGraph ImportComputeShaderSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var compiler = _computeShaderCompiler
		               ?? throw new InvalidOperationException("Compute shader import requires editor tooling registration.");
		var name = ComputeShaderImport.GetAssetName(relativeSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.ComputeShader, name);
		// Kernels are compiled for the host's backend only, like textures: Metal libraries need macOS to build.
		var target = new RuntimeArtifactTargetProvider().CurrentTarget;
		LogLibraryBuildStage($"Compiling compute shader '{relativeSourcePath}' for {target}.");
		var kernels = compiler.Compile(absoluteSourcePath, Rendering.Shaders.ShaderProgramId.ForAsset(nodeId),
			ComputeShaderImport.GetBackendKind(target));
		var relativeArtifactPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ArtifactsFolderName,
			nodeId.ToString("D"),
			target,
			Rendering.Shaders.ComputeShaderArtifactSerializer.FileName));
		var absoluteArtifactPath = GetAbsolutePath(projectRootPath, relativeArtifactPath);
		Rendering.Shaders.ComputeShaderArtifactSerializer.Write(absoluteArtifactPath, kernels);
		var summary = new ComputeShaderAssetSummary
		{
			EntryPoints = kernels.Select(kernel => kernel.Request.ComputeEntryPoint!).ToArray()
		};

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.ComputeShader,
					NodeKey = "main",
					Name = name,
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts =
			[
				new AssetArtifactRecord
				{
					NodeId = nodeId,
					ArtifactKey = "runtime-compute-shader",
					Kind = Rendering.Shaders.ComputeShaderArtifactSerializer.ArtifactKind,
					Target = target,
					RelativePath = relativeArtifactPath,
					ContentHash = AssetHashing.ComputeFileHash(absoluteArtifactPath),
					ByteSize = new FileInfo(absoluteArtifactPath).Length,
					ChunkIndex = 0,
					ChunkCount = 1
				}
			],
			Dependencies = []
		};
	}

	private ImportGraph ImportMaterialSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var materialAsset = _materialAssetStore.LoadAsset(absoluteSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.Material,
			Path.GetFileNameWithoutExtension(relativeSourcePath));
		var summary = new MaterialAssetSummary
		{
			MaterialType = materialAsset.MaterialType
		};

		var dependencies = CreateMaterialDependencies(materialAsset);
		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.Material,
					NodeKey = "main",
					Name = Path.GetFileNameWithoutExtension(relativeSourcePath),
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts = [],
			Dependencies = dependencies.Select(dependency => new AssetDependencyRecord
			{
				FromNodeId = nodeId,
				ToNodeId = dependency.TargetNodeId,
				Kind = dependency.Kind,
				IsHard = true
			}).ToList()
		};
	}

	private ImportGraph ImportDataAssetSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var loadResult = _dataAssetStore.LoadAsset(absoluteSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.DataAsset,
			Path.GetFileNameWithoutExtension(relativeSourcePath));
		var summary = new DataAssetSummary
		{
			DataAssetType = loadResult.DataAssetType.AssemblyQualifiedName ??
			                loadResult.DataAssetType.FullName ?? loadResult.DataAssetType.Name,
			DataAssetTypeId = loadResult.DataAssetTypeId,
			DisplayName = loadResult.DataAssetType.Name
		};

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.DataAsset,
					NodeKey = "main",
					Name = Path.GetFileNameWithoutExtension(relativeSourcePath),
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts = [],
			Dependencies = AssetDependencyCollector.Collect(loadResult.Asset)
				.Select(id => new AssetDependencyRecord
				{
					FromNodeId = nodeId,
					ToNodeId = id,
					Kind = "data-asset",
					IsHard = true
				}).ToList()
		};
	}

	/// <summary>
	/// Lists a terrain from its header alone; its tile files are read when the terrain is loaded or cooked. The tiles are
	/// inputs of the source, so editing only a tile still reimports it. See docs/terrain.md.
	/// </summary>
	private ImportGraph ImportTerrainSource(
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var header = TerrainAssetSerializer.ReadHeader(absoluteSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.Terrain,
			Path.GetFileNameWithoutExtension(relativeSourcePath));
		var summary = new TerrainAssetSummary
		{
			HeightmapWidth = header.HeightmapWidth,
			HeightmapHeight = header.HeightmapHeight,
			LayerMapWidth = header.LayerMapWidth,
			LayerMapHeight = header.LayerMapHeight,
			LayerMipCount = 1 + (int)Math.Floor(Math.Log2(Math.Max(Math.Max(header.LayerMapWidth, header.LayerMapHeight), 1))),
			TileCount = header.Tiles.Count,
			TileSizeX = header.TileSizeMeters.X,
			TileSizeZ = header.TileSizeMeters.Y
		};
		var dependencies = new List<AssetDependencyRecord>();
		if (header.LayerSetId != Guid.Empty)
		{
			dependencies.Add(new AssetDependencyRecord
			{
				FromNodeId = nodeId,
				ToNodeId = header.LayerSetId,
				Kind = "terrain-layer-set",
				IsHard = true
			});
		}

		foreach (var foliageTypeId in header.FoliageTypeIds.Distinct())
		{
			dependencies.Add(new AssetDependencyRecord
			{
				FromNodeId = nodeId,
				ToNodeId = foliageTypeId,
				Kind = "terrain-foliage-type",
				IsHard = true
			});
		}

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.Terrain,
					NodeKey = "main",
					Name = Path.GetFileNameWithoutExtension(relativeSourcePath),
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(summary)
				}
			],
			Artifacts = [],
			Dependencies = dependencies
		};
	}

	private ImportGraph ImportThreeDSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var importSettings = metadata.GetImportSettingsOrDefault(() => new ModelImportSettings());
		LogLibraryBuildStage($"Parsing 3D source '{relativeSourcePath}' (scale {importSettings.GetEffectiveScaleFactor()}).");
		var importedScene = _threeDFileImporter.Import(absoluteSourcePath, importSettings.GetEffectiveScaleFactor());
        if (importSettings.AnimationSkeletonId != Guid.Empty)
        {
            if (!TryGetAsset(projectRootPath, importSettings.AnimationSkeletonId, out var rigEntry))
                throw new InvalidOperationException($"Animation rig '{importSettings.AnimationSkeletonId}' must be imported first.");
            var rig = SkeletonSerializer.Read(GetAbsolutePath(projectRootPath, rigEntry.RelativeAssetPath));
            importedScene = AnimationRigBinding.Bind(importedScene, new ImportedSkeleton(rig.Name, rig.BoneNames, rig.ParentIndices, rig.BindPoseLocal, rig.InverseBindMatrices), importSettings.IgnoredAnimationChannels.ToHashSet(StringComparer.Ordinal));
        }
		LogLibraryBuildStage($"Parsed 3D source '{relativeSourcePath}' ({importedScene.Textures.Count} textures, {importedScene.Materials.Count} materials, {importedScene.Nodes.Count(node => node.ParentIndex < 0)} root nodes).");
		var lodGroups = ModelLodGroups.Find(importedScene);
		importedScene = lodGroups.Scene;
		if (lodGroups.GroupedMeshCount > 0)
		{
			LogLibraryBuildStage($"Grouped {lodGroups.GroupedMeshCount} meshes of '{relativeSourcePath}' with their levels of detail.");
		}
		var nodes = new List<AssetNodeRecord>();
		var artifacts = new List<AssetArtifactRecord>();
		var dependencies = new List<AssetDependencyRecord>();

		var textureNodeIds = new List<Guid>(importedScene.Textures.Count);
		for (var i = 0; i < importedScene.Textures.Count; i++)
		{
			var importedTexture = importedScene.Textures[i];
			var nodeKey = $"texture:{i}";
			var name = string.IsNullOrWhiteSpace(importedTexture.NameOrPath)
				? $"Texture {i}"
				: Path.GetFileNameWithoutExtension(importedTexture.NameOrPath);
			var nodeId = GetOrCreateNodeId(metadata, nodeKey, AssetType.Texture2D, name);
			textureNodeIds.Add(nodeId);

			var relativeImportedPath = NormalizeRelativePath(Path.Combine(
				AssetPipelinePaths.LibraryFolderName,
				AssetPipelinePaths.ImportedFolderName,
				metadata.SourceId.ToString("D"),
				"textures",
				$"{nodeKey.Replace(':', '_')}.bin"));
			var runtimeArtifacts =
				WriteTextureArtifacts(projectRootPath, nodeId, relativeImportedPath, importedTexture);

			nodes.Add(new AssetNodeRecord
			{
				NodeId = nodeId,
				SourceId = metadata.SourceId,
				Type = AssetType.Texture2D,
				NodeKey = nodeKey,
				Name = name,
				IsGenerated = true,
				RelativeSourcePath = relativeSourcePath,
				RelativeAssetPath = string.Empty,
				RelativeMetaPath = relativeMetaPath,
				SummaryJson = AssetPipelineSerialization.Serialize(new TextureAssetSummary
				{
					RelativeSourceAssetPath = string.Empty,
					RelativeImportedPath = relativeImportedPath,
					RelativeRuntimeArtifactPath = string.Empty,
					Width = importedTexture.Width,
					Height = importedTexture.Height,
					Channels = importedTexture.Channels,
					Semantic = importedTexture.Semantic,
					SourceExtension = Path.GetExtension(importedTexture.NameOrPath ?? string.Empty).ToLowerInvariant()
				})
			});
			artifacts.AddRange(runtimeArtifacts);
		}

		var materialNodeIds = new List<Guid>(importedScene.Materials.Count);
		for (var i = 0; i < importedScene.Materials.Count; i++)
		{
			var importedMaterial = importedScene.Materials[i];
			var ormTextureIndex = EnsureOrmTexture(
				projectRootPath,
				metadata,
				relativeSourcePath,
				relativeMetaPath,
				importedScene.Textures,
				textureNodeIds,
				nodes,
				artifacts,
				importedMaterial,
				i);
			var nodeKey = $"material:{i}";
			var name = $"Material {i}";
			var nodeId = GetOrCreateNodeId(metadata, nodeKey, AssetType.Material, name);
			materialNodeIds.Add(nodeId);

			var materialAsset = CreateGeneratedMaterialAsset(importedMaterial, textureNodeIds, ormTextureIndex);
			var relativeMaterialPath = NormalizeRelativePath(Path.Combine(
				AssetPipelinePaths.LibraryFolderName,
				AssetPipelinePaths.ImportedFolderName,
				metadata.SourceId.ToString("D"),
				"materials",
				$"{nodeKey.Replace(':', '_')}.mat.json"));
			_materialAssetStore.SaveAsset(GetAbsolutePath(projectRootPath, relativeMaterialPath), materialAsset);

			nodes.Add(new AssetNodeRecord
			{
				NodeId = nodeId,
				SourceId = metadata.SourceId,
				Type = AssetType.Material,
				NodeKey = nodeKey,
				Name = name,
				IsGenerated = true,
				RelativeSourcePath = relativeSourcePath,
				RelativeAssetPath = relativeMaterialPath,
				RelativeMetaPath = relativeMetaPath,
				SummaryJson = AssetPipelineSerialization.Serialize(new MaterialAssetSummary
				{
					MaterialType = materialAsset.MaterialType
				})
			});

			foreach (var dependency in CreateMaterialDependencies(materialAsset))
			{
				dependencies.Add(new AssetDependencyRecord
				{
					FromNodeId = nodeId,
					ToNodeId = dependency.TargetNodeId,
					Kind = dependency.Kind,
					IsHard = true
				});
			}
		}

		var skeletonNodeIds = WriteSkeletonSubAssets(
			projectRootPath,
			metadata,
			relativeSourcePath,
			relativeMetaPath,
			importedScene.Skeletons,
			nodes);

		var animationNodeIds = WriteAnimationSubAssets(
			projectRootPath,
			metadata,
			relativeSourcePath,
			relativeMetaPath,
			importedScene,
			skeletonNodeIds,
			nodes,
			dependencies);

		var sourceAssetName = Path.GetFileName(relativeSourcePath);
		var modelDisplayName = Path.GetFileNameWithoutExtension(relativeSourcePath);
		var totalRootCount = importedScene.Nodes
			.Where((node, nodeIndex) => node.ParentIndex < 0 && lodGroups.IsExcluded(nodeIndex) == false)
			.Count();
		var modelGraph = new ImportedModelAssetFile
		{
			Name = modelDisplayName,
			Nodes = new List<ImportedModelAssetNode>(importedScene.Nodes.Count),
			SkeletonNodeIds = skeletonNodeIds,
			AnimationNodeIds = animationNodeIds
		};
		// Keys come from every node, levels of detail included, so grouping levels never moves an existing mesh id.
		var hierarchyKeys = new string[importedScene.Nodes.Count];
		var childCounts = new int[importedScene.Nodes.Count];
		var rootCount = 0;
		for (var i = 0; i < importedScene.Nodes.Count; i++)
		{
			var importedNode = importedScene.Nodes[i];
			if (importedNode.ParentIndex < 0)
			{
				hierarchyKeys[i] = $"root-{rootCount++}-{SanitizeKey(importedNode.Name)}";
				continue;
			}

			if (importedNode.ParentIndex >= i)
			{
				throw new InvalidDataException(
					$"Imported node {i} has invalid parent index {importedNode.ParentIndex}; parents must precede children.");
			}

			var childIndex = childCounts[importedNode.ParentIndex]++;
			hierarchyKeys[i] =
				$"{hierarchyKeys[importedNode.ParentIndex]}/child-{childIndex}-{SanitizeKey(importedNode.Name)}";
		}

		// Assimp mesh identity is shared across instances; keep geometry independent of node placement.
		var sharedMeshes = new Dictionary<Mesh, (Guid NodeId, string Path)>(ReferenceEqualityComparer.Instance);
		var modelNodeIndices = new int[importedScene.Nodes.Count];
		var renderedMeshes = new List<(int ModelNodeIndex, BoundingSphere Bounds, int LevelCount)>();
		for (var i = 0; i < importedScene.Nodes.Count; i++)
		{
			var importedNode = importedScene.Nodes[i];
			var meshLodLevelNodeIds = new List<IReadOnlyList<Guid>>(importedNode.Meshes.Count);
			for (var meshIndex = 0; meshIndex < importedNode.Meshes.Count; meshIndex++)
			{
				var levelNodeIds = new List<Guid>();
				foreach (var level in lodGroups.GetLevels(i, meshIndex))
				{
					var levelMesh = importedScene.Nodes[level.NodeIndex].Meshes[level.MeshIndex];
					levelNodeIds.Add(GetOrCreateNodeId(
						metadata,
						GetMeshNodeKey(hierarchyKeys[level.NodeIndex], level.MeshIndex, levelMesh.Name),
						AssetType.Mesh,
						levelMesh.Name));
				}

				meshLodLevelNodeIds.Add(levelNodeIds);
			}

			var modelNode = CreateModelNode(
				projectRootPath,
				metadata,
				relativeSourcePath,
				relativeMetaPath,
				hierarchyKeys[i],
				importedNode,
				GetModelNodeDisplayName(importedNode, totalRootCount, modelDisplayName),
				materialNodeIds,
				skeletonNodeIds,
				meshLodLevelNodeIds,
				importSettings.LodScreenSizes,
				sharedMeshes,
				nodes,
				dependencies);

			// A node that only carries coarser levels still writes its meshes, as the levels, but is not an entity.
			if (lodGroups.IsExcluded(i))
			{
				modelNodeIndices[i] = -1;
				continue;
			}

			if (importedNode.ParentIndex >= 0)
			{
				modelNode.ParentIndex = modelNodeIndices[importedNode.ParentIndex];
				if (modelNode.ParentIndex < 0)
				{
					throw new InvalidDataException(
						$"Imported node '{importedNode.Name}' sits under a level of detail that was left out of the model.");
				}
			}

			modelNodeIndices[i] = modelGraph.Nodes.Count;
			for (var meshIndex = 0; meshIndex < importedNode.Meshes.Count; meshIndex++)
			{
				renderedMeshes.Add((
					modelGraph.Nodes.Count,
					importedNode.Meshes[meshIndex].Mesh.BoundingSphere,
					meshLodLevelNodeIds[meshIndex].Count + 1));
			}

			modelGraph.Nodes.Add(modelNode);
		}

		modelGraph.LodGroup = CreateModelLodGroup(modelGraph, renderedMeshes, importSettings.LodScreenSizes);

		var modelNodeId = GetOrCreateNodeId(metadata, "scene", AssetType.Model3D, sourceAssetName);
		var relativeModelPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ImportedFolderName,
			metadata.SourceId.ToString("D"),
			"model3d.asset.json"));
		WriteJsonFile(GetAbsolutePath(projectRootPath, relativeModelPath), modelGraph);
		nodes.Add(new AssetNodeRecord
		{
			NodeId = modelNodeId,
			SourceId = metadata.SourceId,
			Type = AssetType.Model3D,
			NodeKey = "scene",
			Name = sourceAssetName,
			IsGenerated = true,
			RelativeSourcePath = relativeSourcePath,
			RelativeAssetPath = relativeModelPath,
			RelativeMetaPath = relativeMetaPath,
			SummaryJson = AssetPipelineSerialization.Serialize(new Model3DAssetSummary
			{
				RelativeImportedModelPath = relativeModelPath,
				RootNodeCount = rootCount,
				SkeletonCount = skeletonNodeIds.Count,
				AnimationCount = animationNodeIds.Count
			})
		});

		var emittedModelMaterialDependencies = new HashSet<Guid>();
		for (var i = 0; i < modelGraph.Nodes.Count; i++)
		{
			AddModelDependencies(modelNodeId, modelGraph.Nodes[i], dependencies, emittedModelMaterialDependencies);
		}

		return new ImportGraph
		{
			Nodes = nodes,
			Artifacts = artifacts,
			Dependencies = dependencies
		};
	}

	private int? EnsureOrmTexture(
		string projectRootPath,
		AssetSourceMetaFile metadata,
		string relativeSourcePath,
		string relativeMetaPath,
		List<ImportedTexture> textures,
		List<Guid> textureNodeIds,
		List<AssetNodeRecord> nodes,
		List<AssetArtifactRecord> artifacts,
		ImportedMaterial importedMaterial,
		int materialIndex)
	{
		if (importedMaterial.MetallicRoughnessTextureIndex is null &&
		    importedMaterial.OcclusionTextureIndex is null &&
		    importedMaterial.ClearCoatTextureIndex is null)
		{
			return null;
		}

		var metallicRoughnessTexture = ResolveImportedTexture(importedMaterial.MetallicRoughnessTextureIndex, textures);
		var occlusionTexture = ResolveImportedTexture(importedMaterial.OcclusionTextureIndex, textures);
		var clearCoatTexture = ResolveImportedTexture(importedMaterial.ClearCoatTextureIndex, textures);
		var ormTexture = CreateOrmImportedTexture(metallicRoughnessTexture, occlusionTexture, clearCoatTexture, materialIndex);
		var ormTextureIndex = textures.Count;
		textures.Add(ormTexture);

		var nodeKey = $"texture:orm:{materialIndex}";
		var name = string.IsNullOrWhiteSpace(ormTexture.NameOrPath)
			? $"ORM {materialIndex}"
			: Path.GetFileNameWithoutExtension(ormTexture.NameOrPath);
		var nodeId = GetOrCreateNodeId(metadata, nodeKey, AssetType.Texture2D, name);
		textureNodeIds.Add(nodeId);

		var relativeImportedPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ImportedFolderName,
			metadata.SourceId.ToString("D"),
			"textures",
			$"{nodeKey.Replace(':', '_')}.bin"));
		var runtimeArtifacts = WriteTextureArtifacts(projectRootPath, nodeId, relativeImportedPath, ormTexture);

		nodes.Add(new AssetNodeRecord
		{
			NodeId = nodeId,
			SourceId = metadata.SourceId,
			Type = AssetType.Texture2D,
			NodeKey = nodeKey,
			Name = name,
			IsGenerated = true,
			RelativeSourcePath = relativeSourcePath,
			RelativeAssetPath = string.Empty,
			RelativeMetaPath = relativeMetaPath,
			SummaryJson = AssetPipelineSerialization.Serialize(new TextureAssetSummary
			{
				RelativeSourceAssetPath = string.Empty,
				RelativeImportedPath = relativeImportedPath,
				RelativeRuntimeArtifactPath = string.Empty,
				Width = ormTexture.Width,
				Height = ormTexture.Height,
				Channels = ormTexture.Channels,
				Semantic = ormTexture.Semantic,
				SourceExtension = Path.GetExtension(ormTexture.NameOrPath ?? string.Empty).ToLowerInvariant()
			})
		});
		artifacts.AddRange(runtimeArtifacts);
		return ormTextureIndex;
	}

	private ImportGraph ImportEditorSceneSource(
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var sceneAsset = EditorSceneAssetFile.Load(absoluteSourcePath);
		var assetName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(relativeSourcePath));
		var sceneNodeId = GetOrCreateNodeId(metadata, "main", AssetType.Scene, assetName);

		var nodes = new List<AssetNodeRecord>
		{
			new()
			{
				NodeId = sceneNodeId,
				SourceId = metadata.SourceId,
				Type = AssetType.Scene,
				NodeKey = "main",
				Name = assetName,
				IsGenerated = false,
				RelativeSourcePath = relativeSourcePath,
				RelativeAssetPath = relativeSourcePath,
				RelativeMetaPath = relativeMetaPath,
				SummaryJson = AssetPipelineSerialization.Serialize(new SceneAssetSummary
				{
					GlobalCellId = sceneAsset.GlobalCellId,
					SpatialCellCount = sceneAsset.SpatialCells.Count
				})
			}
		};
		var dependencies = new List<AssetDependencyRecord>();
		AddSceneCellDependency(sceneAsset.GlobalCellId);
		for (var i = 0; i < sceneAsset.SpatialCells.Count; i++)
		{
			AddSceneCellDependency(sceneAsset.SpatialCells[i].CellId);
		}

		return new ImportGraph
		{
			Nodes = nodes,
			Artifacts = [],
			Dependencies = dependencies
		};

		void AddSceneCellDependency(Guid cellId)
		{
			if (cellId == Guid.Empty)
			{
				return;
			}

			dependencies.Add(new AssetDependencyRecord
			{
				FromNodeId = sceneNodeId,
				ToNodeId = cellId,
				Kind = "scene-cell",
				IsHard = true
			});
		}
	}

	private ImportGraph ImportSceneCellSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		_ = projectRootPath;
		_ = absoluteSourcePath;
		var assetName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(relativeSourcePath));
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.SceneCell, assetName);
		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.SceneCell,
					NodeKey = "main",
					Name = assetName,
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(new SceneCellAssetSummary
					{
						RelativeCellPath = relativeSourcePath,
						IsGlobal = string.Equals(Path.GetFileName(relativeSourcePath), $"global{Cell.FileExtension}", StringComparison.OrdinalIgnoreCase)
					})
				}
			],
			Artifacts = [],
			Dependencies = []
		};
	}

	/// <summary>
	/// Writes one skeleton artifact per imported skeleton and registers it as a sub-asset of the
	/// source, the same way meshes and materials are registered.
	/// </summary>
	private List<Guid> WriteSkeletonSubAssets(
		string projectRootPath,
		AssetSourceMetaFile metadata,
		string relativeSourcePath,
		string relativeMetaPath,
		IReadOnlyList<ImportedSkeleton> skeletons,
		List<AssetNodeRecord> nodes)
	{
		var skeletonNodeIds = new List<Guid>(skeletons.Count);
		var settings = metadata.GetImportSettingsOrDefault(() => new ModelImportSettings());
		for (var i = 0; i < skeletons.Count; i++)
		{
			var skeleton = skeletons[i];
			var nodeKey = $"skeleton:{i}";
			var name = string.IsNullOrWhiteSpace(skeleton.Name) ? $"Skeleton {i}" : skeleton.Name;
			var nodeId = GetOrCreateNodeId(metadata, nodeKey, AssetType.Skeleton, name);
			skeletonNodeIds.Add(nodeId);
			var humanoid = HumanoidRigAuthoring.Compile(settings, nodeKey, skeleton.BoneNames, skeleton.ParentIndices);
			var referencePose = humanoid.BoneIndices is not null
				? HumanoidRigAuthoring.CompileReferencePose(settings, nodeKey, skeleton.BoneNames, skeleton.BindPoseLocal)
				: [];

			var relativeSkeletonPath = NormalizeRelativePath(Path.Combine(
				AssetPipelinePaths.LibraryFolderName,
				AssetPipelinePaths.ImportedFolderName,
				metadata.SourceId.ToString("D"),
				"skeletons",
				$"{nodeKey.Replace(':', '_')}.skel.bin"));

			SkeletonSerializer.Write(GetAbsolutePath(projectRootPath, relativeSkeletonPath), new ImportedSkeletonAssetFile
			{
				Name = skeleton.Name,
				BoneNames = skeleton.BoneNames,
				ParentIndices = skeleton.ParentIndices,
				BindPoseLocal = skeleton.BindPoseLocal,
				InverseBindMatrices = skeleton.InverseBindMatrices,
				HumanoidBoneIndices = humanoid.BoneIndices ?? [],
				HumanoidReferencePose = referencePose
			});

			nodes.Add(new AssetNodeRecord
			{
				NodeId = nodeId,
				SourceId = metadata.SourceId,
				Type = AssetType.Skeleton,
				NodeKey = nodeKey,
				Name = name,
				IsGenerated = true,
				RelativeSourcePath = relativeSourcePath,
				RelativeAssetPath = relativeSkeletonPath,
				RelativeMetaPath = relativeMetaPath,
				SummaryJson = AssetPipelineSerialization.Serialize(new SkeletonAssetSummary
				{
					RelativeImportedSkeletonPath = relativeSkeletonPath,
					BoneCount = skeleton.BoneNames.Length,
					RootBoneName = skeleton.BoneNames.Length > 0 ? skeleton.BoneNames[0] : string.Empty,
					HumanoidRoleCount = humanoid.BoneIndices?.Count(index => index >= 0) ?? 0,
					HumanoidErrors = humanoid.Errors.ToArray()
				})
			});
		}

		return skeletonNodeIds;
	}

	private List<Guid> WriteAnimationSubAssets(
		string projectRootPath,
		AssetSourceMetaFile metadata,
		string relativeSourcePath,
		string relativeMetaPath,
		ImportedScene importedScene,
		IReadOnlyList<Guid> skeletonNodeIds,
		List<AssetNodeRecord> nodes,
		List<AssetDependencyRecord> dependencies)
	{
		var settings = metadata.GetImportSettingsOrDefault(() => new ModelImportSettings());
		var sourceKeys = Enumerable.Range(0, importedScene.Animations.Count)
			.Select(index => $"animation:{index}").ToHashSet(StringComparer.Ordinal);
		foreach (var variant in settings.AnimationClipVariants)
		{
			if (sourceKeys.Contains(variant.Value.SourceClipKey) == false ||
				sourceKeys.Contains(variant.Key) ||
				string.IsNullOrWhiteSpace(variant.Key) ||
				string.IsNullOrWhiteSpace(variant.Value.Name))
			{
				throw new InvalidOperationException($"Invalid animation clip variant '{variant.Key}' in '{relativeSourcePath}'.");
			}
		}

		var animationNodeIds = new List<Guid>(importedScene.Animations.Count);
		for (var i = 0; i < importedScene.Animations.Count; i++)
		{
			var animation = importedScene.Animations[i];
			var targetRigId = settings.AnimationSkeletonId;
			var sourceKey = $"animation:{i}";
			var sourceName = string.IsNullOrWhiteSpace(animation.Name) ? $"Animation {i}" : animation.Name;
			var definitions = new List<(string Key, string Name)> { (sourceKey, sourceName) };
			foreach (var variant in settings.AnimationClipVariants.OrderBy(pair => pair.Key, StringComparer.Ordinal))
			{
				if (variant.Value.SourceClipKey == sourceKey)
				{
					definitions.Add((variant.Key, variant.Value.Name));
				}
			}

			foreach (var (nodeKey, name) in definitions)
			{
				var nodeId = GetOrCreateNodeId(metadata, nodeKey, AssetType.AnimationClip, name);
				if (targetRigId != Guid.Empty)
				{
					dependencies.Add(new AssetDependencyRecord
					{
						FromNodeId = nodeId,
						ToNodeId = targetRigId,
						Kind = "animation-rig",
						IsHard = true
					});
				}

				animationNodeIds.Add(nodeId);

				var artifactName = settings.AnimationClipVariants.ContainsKey(nodeKey)
					? "variant_" + nodeId.ToString("N")
					: nodeKey.Replace(':', '_');
				var relativeClipPath = NormalizeRelativePath(Path.Combine(
					AssetPipelinePaths.LibraryFolderName,
					AssetPipelinePaths.ImportedFolderName,
					metadata.SourceId.ToString("D"),
					"animations",
					$"{artifactName}.anim.bin"));

				var sourceSkeleton = animation.SkeletonIndex >= 0 && animation.SkeletonIndex < importedScene.Skeletons.Count
					? importedScene.Skeletons[animation.SkeletonIndex]
					: null;

				var timeline = settings.AnimationClips.GetValueOrDefault(nodeKey) ?? new AnimationClipMetadata();
				timeline.Validate(animation.Duration);

				AnimationClipSerializer.Write(GetAbsolutePath(projectRootPath, relativeClipPath), new ImportedAnimationClipAssetFile
				{
					Name = name,
					Duration = animation.Duration,
					FramesPerSecond = animation.FramesPerSecond,
					Loop = true,
					Curves = timeline.Curves.Select(curve => curve.Clone()).ToArray(),
					Markers = timeline.Markers.Select(marker => marker.Clone()).ToArray(),
					TransformTracks = animation.TransformTracks,
					PropertyTracks = animation.PropertyTracks,
					// Retargeting needs the rest pose the clip was authored against, so it travels with
					// the clip rather than being looked up from whatever skeleton happens to play it.
					SourceSkeletonName = sourceSkeleton?.Name ?? string.Empty,
					SourceBindPoseLocal = sourceSkeleton?.BindPoseLocal ?? []
				});

				nodes.Add(new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.AnimationClip,
					NodeKey = nodeKey,
					Name = name,
					IsGenerated = true,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeClipPath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(new AnimationClipAssetSummary
					{
						RelativeImportedClipPath = relativeClipPath,
						Duration = animation.Duration,
						FramesPerSecond = animation.FramesPerSecond,
						TransformTrackCount = animation.TransformTracks.Length,
						PropertyTrackCount = animation.PropertyTracks.Length
					})
				});

				if (animation.SkeletonIndex >= 0 && animation.SkeletonIndex < skeletonNodeIds.Count)
				{
					dependencies.Add(new AssetDependencyRecord
					{
						FromNodeId = nodeId,
						ToNodeId = skeletonNodeIds[animation.SkeletonIndex],
						Kind = "animation-skeleton",
						IsHard = false
					});
				}
			}
		}

		return animationNodeIds;
	}

	private static string GetModelNodeDisplayName(ImportedNode node, int totalRootCount, string modelDisplayName)
	{
		if (node.ParentIndex >= 0 || totalRootCount != 1 || string.IsNullOrWhiteSpace(modelDisplayName))
		{
			return node.Name;
		}

		return modelDisplayName;
	}

	private ImportedModelAssetNode CreateModelNode(
		string projectRootPath,
		AssetSourceMetaFile metadata,
		string relativeSourcePath,
		string relativeMetaPath,
		string hierarchyKey,
		ImportedNode node,
		string displayName,
		IReadOnlyList<Guid> materialNodeIds,
		IReadOnlyList<Guid> skeletonNodeIds,
		IReadOnlyList<IReadOnlyList<Guid>> meshLodLevelNodeIds,
		IReadOnlyList<float> lodScreenSizes,
		Dictionary<Mesh, (Guid NodeId, string Path)> sharedMeshes,
		List<AssetNodeRecord> nodes,
		List<AssetDependencyRecord> dependencies)
	{
		var modelNode = new ImportedModelAssetNode
		{
			Name = displayName,
			LocalTransform = node.LocalTransform,
			ParentIndex = node.ParentIndex,
			BoneParentName = node.BoneParentName,
            SkinBindToRig = node.SkinBindToRig
		};

		for (var i = 0; i < node.Meshes.Count; i++)
		{
			var meshInfo = node.Meshes[i];
			var nodeKey = GetMeshNodeKey(hierarchyKey, i, meshInfo.Name);
			var lodLevelNodeIds = meshLodLevelNodeIds[i];
			var meshNodeId = GetOrCreateNodeId(metadata, nodeKey, AssetType.Mesh, meshInfo.Name);
			var relativeMeshPath = NormalizeRelativePath(Path.Combine(
				AssetPipelinePaths.LibraryFolderName,
				AssetPipelinePaths.ImportedFolderName,
				metadata.SourceId.ToString("D"),
				"meshes",
				$"{nodeKey.Replace(':', '_')}.mesh.bin"));
			var canonicalMeshNodeId = Guid.Empty;
			if (sharedMeshes.TryGetValue(meshInfo.Mesh, out var sharedMesh))
			{
				// Preserve each legacy GUID as an alias, so saved scene AssetRefs still resolve.
				relativeMeshPath = sharedMesh.Path;
				canonicalMeshNodeId = sharedMesh.NodeId;
				dependencies.Add(new AssetDependencyRecord
				{
					FromNodeId = meshNodeId,
					ToNodeId = canonicalMeshNodeId,
					Kind = "mesh-alias",
					IsHard = true
				});
			}
			else
			{
				sharedMeshes.Add(meshInfo.Mesh, (meshNodeId, relativeMeshPath));
				ImportedMeshSerializer.Write(GetAbsolutePath(projectRootPath, relativeMeshPath), new ImportedMeshAssetFile
				{
					Vertices = meshInfo.Mesh.Vertices,
					Indices = meshInfo.Mesh.Indices,
					ShadowOpaqueIndices = meshInfo.Mesh.ShadowOpaqueIndices,
					ShadowAlphaTestIndices = meshInfo.Mesh.ShadowAlphaTestIndices,
					Normals = meshInfo.Mesh.Normals,
					Tangents = meshInfo.Mesh.Tangents,
					UVs = meshInfo.Mesh.UVs,
					BoneIndices = meshInfo.Mesh.BoneIndices ?? [],
					BoneWeights = meshInfo.Mesh.BoneWeights ?? [],
					LodLevelNodeIds = lodLevelNodeIds.ToArray(),
					LodScreenSizes = lodLevelNodeIds.Count > 0 && lodScreenSizes.Count > 0
						? Mesh.FitLodScreenSizes(lodScreenSizes, lodLevelNodeIds.Count)
						: []
				});
			}

			// Hard, so a build that cooks this mesh cooks its levels too.
			foreach (var lodLevelNodeId in lodLevelNodeIds)
			{
				dependencies.Add(new AssetDependencyRecord
				{
					FromNodeId = meshNodeId,
					ToNodeId = lodLevelNodeId,
					Kind = "mesh-lod",
					IsHard = true
				});
			}

			nodes.Add(new AssetNodeRecord
			{
				NodeId = meshNodeId,
				SourceId = metadata.SourceId,
				Type = AssetType.Mesh,
				NodeKey = nodeKey,
				Name = string.IsNullOrWhiteSpace(meshInfo.Name) ? "Mesh" : meshInfo.Name,
				IsGenerated = true,
				RelativeSourcePath = relativeSourcePath,
				RelativeAssetPath = relativeMeshPath,
				RelativeMetaPath = relativeMetaPath,
				SummaryJson = AssetPipelineSerialization.Serialize(new MeshAssetSummary
				{
					CanonicalMeshNodeId = canonicalMeshNodeId,
					RelativeImportedMeshPath = relativeMeshPath,
					VertexCount = meshInfo.Mesh.Vertices.Length,
					IndexCount = meshInfo.Mesh.Indices.Length,
					IsSkinned = meshInfo.Mesh.IsSkinned,
					LodLevelCount = lodLevelNodeIds.Count + 1
				})
			});

			var materialNodeId = meshInfo.MaterialIndex >= 0 && meshInfo.MaterialIndex < materialNodeIds.Count
				? materialNodeIds[meshInfo.MaterialIndex]
				: Guid.Empty;
			var skeletonNodeId = meshInfo.SkeletonIndex >= 0 && meshInfo.SkeletonIndex < skeletonNodeIds.Count
				? skeletonNodeIds[meshInfo.SkeletonIndex]
				: Guid.Empty;
			modelNode.Meshes.Add(new ImportedModelAssetMeshInstance
			{
				Name = meshInfo.Name,
				MeshNodeId = canonicalMeshNodeId == Guid.Empty ? meshNodeId : canonicalMeshNodeId,
				MaterialNodeId = materialNodeId,
				SkeletonNodeId = skeletonNodeId
			});
			if (materialNodeId != Guid.Empty)
			{
				dependencies.Add(new AssetDependencyRecord
				{
					FromNodeId = meshNodeId,
					ToNodeId = materialNodeId,
					Kind = "mesh-material",
					IsHard = true
				});
			}

			if (skeletonNodeId != Guid.Empty)
			{
				dependencies.Add(new AssetDependencyRecord
				{
					FromNodeId = meshNodeId,
					ToNodeId = skeletonNodeId,
					Kind = "mesh-skeleton",
					IsHard = true
				});
			}
		}

		return modelNode;
	}

	private ImportGraph ImportPrefabSource(
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var prefabAsset = PrefabAssetFile.Load(absoluteSourcePath);
		var assetName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(relativeSourcePath));

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = GetOrCreateNodeId(metadata, "main", AssetType.Prefab, assetName),
					SourceId = metadata.SourceId,
					Type = AssetType.Prefab,
					NodeKey = "main",
					Name = assetName,
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeSourcePath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(new PrefabAssetSummary
					{
						RootEntityId = prefabAsset.RootEntityId,
						EntityCount = prefabAsset.Entities.Count
					})
				}
			],
			Artifacts = [],
			Dependencies = []
		};
	}

	private static void AddModelDependencies(
		Guid modelNodeId,
		ImportedModelAssetNode node,
		List<AssetDependencyRecord> dependencies,
		HashSet<Guid> emittedModelMaterialDependencies)
	{
		for (var i = 0; i < node.Meshes.Count; i++)
		{
			var mesh = node.Meshes[i];
			dependencies.Add(new AssetDependencyRecord
			{
				FromNodeId = modelNodeId,
				ToNodeId = mesh.MeshNodeId,
				Kind = "model-mesh",
				IsHard = true
			});
			if (mesh.MaterialNodeId != Guid.Empty && emittedModelMaterialDependencies.Add(mesh.MaterialNodeId))
			{
				dependencies.Add(new AssetDependencyRecord
				{
					FromNodeId = modelNodeId,
					ToNodeId = mesh.MaterialNodeId,
					Kind = "model-material",
					IsHard = true
				});
			}
		}

	}

	private static string NormalizeImportSettingsJson(AssetSourceMetaFile metadata)
	{
		if (string.Equals(metadata.ImporterId, AssetImporterIds.Font, StringComparison.Ordinal))
			metadata.GetImportSettingsOrDefault(() => new FontImportSettings());
		if (string.Equals(metadata.ImporterId, AssetImporterIds.Texture, StringComparison.Ordinal))
		{
			metadata.GetImportSettingsOrDefault(() => new TextureImportSettings());
		}
		else if (string.Equals(metadata.ImporterId, AssetImporterIds.Audio, StringComparison.Ordinal))
		{
			metadata.GetImportSettingsOrDefault(() => new AudioImportSettings());
		}
		else if (string.Equals(metadata.ImporterId, AssetImporterIds.ThreeDScene, StringComparison.Ordinal))
		{
			metadata.GetImportSettingsOrDefault(() => new ModelImportSettings());
		}

		return string.IsNullOrWhiteSpace(metadata.ImportSettingsJson) ? "{}" : metadata.ImportSettingsJson;
	}

	private bool TryRefreshSourceScanState(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		AssetSourceRecord existingSource)
	{
		if (TryLoadUsableMetadata(AssetFileExtensions.GetMetaPath(absoluteSourcePath), relativeSourcePath,
			    out var metadata) == false)
		{
			return false;
		}

		if (TryGetImporterForPath(relativeSourcePath, out var importer) == false
		    || metadata.ImporterVersion != importer.Version)
		{
			return false;
		}

		var importSettingsJson = NormalizeImportSettingsJson(metadata);
		var sourceInfo = new FileInfo(absoluteSourcePath);
		var relativeMetaPath = AssetFileExtensions.GetRelativeMetaPath(relativeSourcePath);
		var importerVersionChanged = metadata.ImporterVersion != existingSource.ImporterVersion;
		var importerChanged = string.Equals(metadata.ImporterId, existingSource.ImporterId, StringComparison.Ordinal) ==
		                      false;
		var importSettingsChanged =
			string.Equals(importSettingsJson, existingSource.ImportSettingsJson, StringComparison.Ordinal) == false;
		var fileSizeChanged = sourceInfo.Length != existingSource.SourceFileSize;
		var lastWriteChanged = sourceInfo.LastWriteTimeUtc.Ticks != existingSource.SourceLastWriteTimeUtcTicks;

		if (importerChanged || importerVersionChanged || importSettingsChanged)
		{
			return false;
		}

		if (fileSizeChanged == false && lastWriteChanged == false && importer.HasExternalInputs(absoluteSourcePath) == false)
		{
			return true;
		}

		var sourceContentHash = importer.ComputeSourceContentHash(absoluteSourcePath);
		if (string.Equals(sourceContentHash, existingSource.SourceContentHash, StringComparison.Ordinal) == false)
		{
			return false;
		}

		_index.UpdateSource(
			projectRootPath,
			existingSource.SourceId,
			relativeMetaPath,
			metadata.ImporterId,
			metadata.ImporterVersion,
			sourceContentHash,
			sourceInfo.Length,
			sourceInfo.LastWriteTimeUtc.Ticks,
			importSettingsJson);
		return true;
	}

	private AssetSourceMetaFile LoadOrCreateMetadata(string absoluteMetaPath, string relativeSourcePath)
	{
		if (TryLoadUsableMetadata(absoluteMetaPath, relativeSourcePath, out var metadata))
		{
			return metadata;
		}

		return CreateDefaultMetadata(relativeSourcePath);
	}

	private bool TryLoadUsableMetadata(string absoluteMetaPath, string relativeSourcePath,
		out AssetSourceMetaFile metadata)
	{
		metadata = null!;
		if (File.Exists(absoluteMetaPath) == false)
		{
			return false;
		}

		try
		{
			var loadedMetadata = _metadataStore.Load(absoluteMetaPath);
			if (TryGetImporterForPath(relativeSourcePath, out var expectedImporter) == false)
			{
				return false;
			}

			if (loadedMetadata.SourceId == Guid.Empty
			    || string.IsNullOrWhiteSpace(loadedMetadata.ImporterId)
			    || string.Equals(loadedMetadata.ImporterId, expectedImporter.Id, StringComparison.Ordinal) == false
			    || loadedMetadata.ImporterVersion <= 0)
			{
				return false;
			}

			NormalizeImportSettingsJson(loadedMetadata);

			loadedMetadata.SubAssets ??= new List<AssetSubAssetManifestEntry>();
			metadata = loadedMetadata;
			return true;
		}
		catch
		{
			return false;
		}
	}

	private bool IsRigBoundSource(string path)
	{
		if (!File.Exists(path + ".meta")) return false;
		try
		{
			var metadata = _metadataStore.Load(path + ".meta");
			return metadata.ImporterId == AssetImporterIds.ThreeDScene && System.Text.Json.JsonSerializer.Deserialize<ModelImportSettings>(metadata.ImportSettingsJson, AssetJson.SerializerOptions) is { AnimationSkeletonId: var rigId } && rigId != Guid.Empty;
		}
		catch { return false; }
	}

	private AssetDatabase ImportAllSupportedSources(
		string projectRootPath,
		bool loadExistingSources,
		ISet<string>? reimportedSourcePaths = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		InitializeProject(projectRootPath);

		// A deferred source has no index record, so the loop below tries it again and defers it again if it still has to.
		_deferredSources.Clear(projectRootPath);
		var assetsPath = AssetPipelinePaths.GetAssetsPath(projectRootPath);
		var existingSources = loadExistingSources ? _index.GetSources(projectRootPath) : [];
		var indexedSourcesByPath =
			existingSources.ToDictionary(source => source.RelativeSourcePath, StringComparer.OrdinalIgnoreCase);
		var sourceFiles = EnumerateSupportedSourceFiles(assetsPath)
			.OrderBy(path => IsRigBoundSource(path) ? 1 : 0).ToList();
		LogLibraryBuildStage($"Enumerated {sourceFiles.Count} supported source files.");

        var changedRigs = new HashSet<Guid>();
		var knownRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		for (var i = 0; i < sourceFiles.Count; i++)
		{
			var absoluteSourcePath = sourceFiles[i];
			var relativeSourcePath = ToProjectRelativePath(projectRootPath, absoluteSourcePath);
			knownRelativePaths.Add(relativeSourcePath);

            var rigChanged = IsRigBoundSource(absoluteSourcePath) && changedRigs.Contains(_metadataStore.Load(absoluteSourcePath + ".meta").GetImportSettingsOrDefault(() => new ModelImportSettings()).AnimationSkeletonId);
			if (loadExistingSources && !rigChanged
			    && indexedSourcesByPath.TryGetValue(relativeSourcePath, out var existingSource)
			    && TryRefreshSourceScanState(projectRootPath, absoluteSourcePath, relativeSourcePath, existingSource))
			{
				continue;
			}

			if (TryImportSourceDuringRefresh(
				projectRootPath,
				absoluteSourcePath,
				relativeSourcePath,
				loadExistingSources && indexedSourcesByPath.TryGetValue(relativeSourcePath, out existingSource)
					? existingSource
					: null))
			{
				reimportedSourcePaths?.Add(relativeSourcePath);
                foreach (var rig in _metadataStore.Load(absoluteSourcePath + ".meta").SubAssets.Where(a => a.Type == AssetType.Skeleton)) changedRigs.Add(rig.NodeId);
			}
		}

		if (loadExistingSources)
		{
			// Read the index again rather than using existingSources: a source moved together with its .meta keeps
			// its source id, so the loop above already moved its record to the new path, and deleting by the old
			// record's id would remove the asset that was just imported.
			var currentSources = _index.GetSources(projectRootPath);
			for (var i = 0; i < currentSources.Count; i++)
			{
				if (knownRelativePaths.Contains(currentSources[i].RelativeSourcePath))
				{
					continue;
				}

				DeleteIndexedSource(projectRootPath, currentSources[i].SourceId);
			}
		}

		LogLibraryBuildStage("Loading completed asset database.");
		return LoadDatabase(projectRootPath);
	}

	private bool TryImportSourceDuringRefresh(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		AssetSourceRecord? existingSource)
	{
		try
		{
			var status = ImportSource(projectRootPath, absoluteSourcePath, relativeSourcePath, existingSource);

			return status == AssetSourceImportStatus.Imported;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(
				$"Failed to import asset source '{relativeSourcePath}'. The source will be skipped during this refresh. {ex.GetType().Name}: {ex.Message}");
			return false;
		}
	}

	private List<string> EnumerateSupportedSourceFiles(string assetsPath)
	{
		if (Directory.Exists(assetsPath) == false)
		{
			return [];
		}

		return Directory.EnumerateFiles(assetsPath, "*", SearchOption.AllDirectories)
			.Where(path => path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) == false)
			.Where(path => TryGetImporterForPath(path, out _))
			.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	private static void RecreateLibrary(string projectRootPath)
	{
		SqliteConnection.ClearAllPools();
		var libraryPath = AssetPipelinePaths.GetLibraryPath(projectRootPath);
		if (Directory.Exists(libraryPath) == false)
		{
			return;
		}

		var libraryDirectory = new DirectoryInfo(libraryPath);
		foreach (var directory in libraryDirectory.EnumerateDirectories())
		{
			directory.Delete(recursive: true);
		}

		foreach (var file in libraryDirectory.EnumerateFiles())
		{
			file.Delete();
		}
	}

	private AssetSourceMetaFile CreateDefaultMetadata(string relativeSourcePath)
	{
		if (TryGetImporterForPath(relativeSourcePath, out var importer) == false)
		{
			throw new InvalidOperationException($"Unsupported asset source '{relativeSourcePath}'.");
		}

		return new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = importer.Id,
			ImporterVersion = importer.Version,
			ImportSettingsJson = importer.CreateDefaultSettingsJson()
		};
	}

	private bool TryGetImporterForPath(string relativeSourcePath, out AssetImporterDescriptor importer)
	{
		for (var i = 0; i < _importers.Count; i++)
		{
			if (_importers[i].CanImport(relativeSourcePath))
			{
				importer = _importers[i];
				return true;
			}
		}

		importer = null!;
		return false;
	}

	private bool TryGetImporterById(string importerId, out AssetImporterDescriptor importer)
	{
		for (var i = 0; i < _importers.Count; i++)
		{
			if (string.Equals(_importers[i].Id, importerId, StringComparison.Ordinal))
			{
				importer = _importers[i];
				return true;
			}
		}

		importer = null!;
		return false;
	}

	private ImportGraph ImportAnimationAssetSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var runtimeType = AnimationAssetJson.GetAssetType(relativeSourcePath)!;
		var authoring = AnimationAssetJson.Read(absoluteSourcePath, runtimeType);
		var descriptor = RuntimeAssetDescriptor.Get(runtimeType);
		var nodeId = GetOrCreateNodeId(metadata, "main", descriptor.AssetType, Path.GetFileName(relativeSourcePath));
		var artifactPath = NormalizeRelativePath(Path.Combine(
			"Library",
			"Imported",
			metadata.SourceId.ToString("D"),
			"animation.json"));
		AnimationAssetJson.Write(GetAbsolutePath(projectRootPath, artifactPath), authoring);

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = descriptor.AssetType,
					NodeKey = "main",
					Name = Path.GetFileName(relativeSourcePath),
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = artifactPath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = "{}"
				}
			],
			Artifacts = [],
			Dependencies = AssetDependencyCollector.Collect(authoring)
				.Select(id => new AssetDependencyRecord
				{
					FromNodeId = nodeId,
					ToNodeId = id,
					Kind = "animation",
					IsHard = true
				}).ToList()
		};
	}

	private ImportGraph ImportAuthoredAnimationClipSource(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata)
	{
		var authored = AuthoredAnimationClipJson.Read(absoluteSourcePath);
		var clipName = AuthoredAnimationClipFile.GetClipName(relativeSourcePath);
		var nodeName = Path.GetFileName(relativeSourcePath);
		var nodeId = GetOrCreateNodeId(metadata, "main", AssetType.AnimationClip, nodeName);

		// The source bind pose travels with the clip for retargeting. When the skeleton has not been
		// imported yet it is left empty; the dependency below re-imports this clip once it is.
		var sourceSkeletonName = string.Empty;
		var sourceBindPoseLocal = Array.Empty<BoneTransform>();
		if (authored.Skeleton.IsValid &&
		    TryGetAsset(projectRootPath, authored.Skeleton.NodeId, out var skeletonEntry) &&
		    skeletonEntry.Type == AssetType.Skeleton)
		{
			var skeleton = SkeletonSerializer.Read(GetAbsolutePath(projectRootPath, skeletonEntry.RelativeAssetPath));
			sourceSkeletonName = skeleton.Name;
			sourceBindPoseLocal = skeleton.BindPoseLocal;
		}

		var compiled = authored.Compile(clipName, sourceSkeletonName, sourceBindPoseLocal);
		var relativeClipPath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ImportedFolderName,
			metadata.SourceId.ToString("D"),
			"clip.anim.bin"));
		AnimationClipSerializer.Write(GetAbsolutePath(projectRootPath, relativeClipPath), compiled);

		var dependencies = new List<AssetDependencyRecord>();
		if (authored.Skeleton.IsValid)
		{
			dependencies.Add(new AssetDependencyRecord
			{
				FromNodeId = nodeId,
				ToNodeId = authored.Skeleton.NodeId,
				Kind = "animation-skeleton",
				IsHard = true
			});
		}

		return new ImportGraph
		{
			Nodes =
			[
				new AssetNodeRecord
				{
					NodeId = nodeId,
					SourceId = metadata.SourceId,
					Type = AssetType.AnimationClip,
					NodeKey = "main",
					Name = nodeName,
					IsGenerated = false,
					RelativeSourcePath = relativeSourcePath,
					RelativeAssetPath = relativeClipPath,
					RelativeMetaPath = relativeMetaPath,
					SummaryJson = AssetPipelineSerialization.Serialize(new AnimationClipAssetSummary
					{
						RelativeImportedClipPath = relativeClipPath,
						Duration = compiled.Duration,
						FramesPerSecond = compiled.FramesPerSecond,
						TransformTrackCount = compiled.TransformTracks.Length,
						PropertyTrackCount = compiled.PropertyTracks.Length
					})
				}
			],
			Artifacts = [],
			Dependencies = dependencies
		};
	}

    private IReadOnlyList<AssetImporterDescriptor> CreateImporters()
	{
		return
        [
			new AssetImporterDescriptor(AssetImporterIds.Font, 2,
				path => Path.GetExtension(path).Equals(".ttf", StringComparison.OrdinalIgnoreCase) ||
				        Path.GetExtension(path).Equals(".otf", StringComparison.OrdinalIgnoreCase),
				() => AssetPipelineSerialization.Serialize(new FontImportSettings()), ImportFontSource),
            new AssetImporterDescriptor("animation-asset", 1, path => AnimationAssetJson.GetAssetType(path) is not null, () => "{}", ImportAnimationAssetSource),
			new AssetImporterDescriptor(
				AssetImporterIds.AnimationClip,
				2,
				AuthoredAnimationClipJson.IsAuthoredClipPath,
				() => "{}",
				ImportAuthoredAnimationClipSource),
            new AssetImporterDescriptor(
				AssetImporterIds.Material,
				1,
				path => path.EndsWith(MaterialAsset.FileExtension, StringComparison.OrdinalIgnoreCase),
				() => "{}",
				ImportMaterialSource),
			new AssetImporterDescriptor(
				AssetImporterIds.DataAsset,
				2,
				path => path.EndsWith(DataAssetFile.FileExtension, StringComparison.OrdinalIgnoreCase),
				() => "{}",
				ImportDataAssetSource),
			new AssetImporterDescriptor(
				AssetImporterIds.Terrain,
				2,
				path => path.EndsWith(TerrainAsset.FileExtension, StringComparison.OrdinalIgnoreCase),
				() => "{}",
				(projectRootPath, absoluteSourcePath, relativeSourcePath, relativeMetaPath, metadata) =>
					ImportTerrainSource(absoluteSourcePath, relativeSourcePath, relativeMetaPath, metadata),
				TerrainAssetSerializer.ComputeInputsHash),
			new AssetImporterDescriptor(
				AssetImporterIds.EditorScene,
				1,
				path => path.EndsWith(EditorSceneAssetFile.FileExtension, StringComparison.OrdinalIgnoreCase),
				() => "{}",
				(projectRootPath, absoluteSourcePath, relativeSourcePath, relativeMetaPath, metadata) =>
					ImportEditorSceneSource(absoluteSourcePath, relativeSourcePath, relativeMetaPath, metadata)),
			new AssetImporterDescriptor(
				AssetImporterIds.SceneCell,
				1,
				path => path.EndsWith(Cell.FileExtension, StringComparison.OrdinalIgnoreCase),
				() => "{}",
				ImportSceneCellSource),
			new AssetImporterDescriptor(
				AssetImporterIds.EditorPrefab,
				1,
				path => path.EndsWith(PrefabAssetFile.FileExtension, StringComparison.OrdinalIgnoreCase),
				() => "{}",
				(projectRootPath, absoluteSourcePath, relativeSourcePath, relativeMetaPath, metadata) =>
					ImportPrefabSource(absoluteSourcePath, relativeSourcePath, relativeMetaPath, metadata)),
			new AssetImporterDescriptor(
				AssetImporterIds.Texture,
				AssetImporterVersions.Texture,
				path =>
				{
					var extension = Path.GetExtension(path);
					return string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".bmp", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".tga", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".psd", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".gif", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".hdr", StringComparison.OrdinalIgnoreCase);
				},
				() => AssetPipelineSerialization.Serialize(new TextureImportSettings()),
				ImportTextureSource),
			new AssetImporterDescriptor(
				AssetImporterIds.Audio,
				1,
				AudioAssetConstants.IsSupportedSource,
				() => AssetPipelineSerialization.Serialize(new AudioImportSettings()),
				ImportAudioSource),
			new AssetImporterDescriptor(
				AssetImporterIds.YarnProject,
				// 2: lines keep their hashtags.
				2,
				YarnProjectConstants.IsSupportedSource,
				() => "{}",
				ImportYarnProjectSource,
				YarnProjectCompiler.ComputeInputsHash),
			new AssetImporterDescriptor(
				AssetImporterIds.YarnScript,
				1,
				YarnProjectConstants.IsScriptSource,
				() => "{}",
				ImportYarnScriptSource),
			new AssetImporterDescriptor(
				AssetImporterIds.ColorLookupTable,
				1,
				path => string.Equals(Path.GetExtension(path), ".cube", StringComparison.OrdinalIgnoreCase),
				() => "{}",
				ImportColorLookupTableSource),
			new AssetImporterDescriptor(
				AssetImporterIds.ComputeShader,
				1,
				path => path.EndsWith(ComputeShaderImport.SourceExtension, StringComparison.OrdinalIgnoreCase),
				() => "{}",
				ImportComputeShaderSource),
			new AssetImporterDescriptor(
				AssetImporterIds.ThreeDScene,
				17,
				path =>
				{
					var extension = Path.GetExtension(path);
					return string.Equals(extension, ".gltf", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".glb", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".fbx", StringComparison.OrdinalIgnoreCase) ||
					       string.Equals(extension, ".obj", StringComparison.OrdinalIgnoreCase);
				},
				() => AssetPipelineSerialization.Serialize(new ModelImportSettings()),
				ImportThreeDSource,
				GltfSourceInputs.ComputeInputsHash,
				GltfSourceInputs.HasExternalInputs)
		];
	}

	private Guid GetOrCreateNodeId(AssetSourceMetaFile metadata, string key, AssetType type, string name)
	{
		var existing =
			metadata.SubAssets.FirstOrDefault(entry => string.Equals(entry.Key, key, StringComparison.Ordinal));
		if (existing is not null)
		{
			existing.Type = type;
			existing.Name = name;
			return existing.NodeId;
		}

		var created = new AssetSubAssetManifestEntry
		{
			Key = key,
			NodeId = Guid.NewGuid(),
			Type = type,
			Name = name
		};
		metadata.SubAssets.Add(created);
		return created.NodeId;
	}

	private static IReadOnlyList<MaterialDependency> CreateMaterialDependencies(MaterialAsset materialAsset)
	{
		var properties = materialAsset.GetActiveProperties();
		var dependencies = new List<MaterialDependency>(5);
		AddDependency(properties.Textures.Albedo, "material-texture:albedo");
		AddDependency(properties.Textures.Orm, "material-texture:orm");
		AddDependency(properties.Textures.Normal, "material-texture:normal");
		AddDependency(properties.Textures.Emissive, "material-texture:emissive");
		return dependencies;

		void AddDependency(AssetRef<Texture> reference, string kind)
		{
			if (reference.NodeId == Guid.Empty)
			{
				return;
			}

			dependencies.Add(new MaterialDependency(reference.NodeId, kind));
		}
	}

	private static MaterialAsset CreateGeneratedMaterialAsset(
		ImportedMaterial importedMaterial,
		IReadOnlyList<Guid> textureNodeIds,
		int? ormTextureIndex)
	{
		var materialType = importedMaterial.AlphaMode switch
		{
			AlphaMode.AlphaTest => MaterialAssetType.AlphaTest,
			AlphaMode.AlphaBlend => MaterialAssetType.AlphaBlend,
			_ => MaterialAssetType.Opaque
		};

		var materialAsset = new MaterialAsset
		{
			MaterialType = materialType
		};
		var properties = materialAsset.GetActiveProperties();
		properties.BaseColor = importedMaterial.BaseColor;
		properties.MetallicFactor = importedMaterial.MetallicFactor;
		properties.RoughnessFactor = importedMaterial.RoughnessFactor;
		properties.NormalScale = importedMaterial.NormalScale;
		properties.EmissiveFactor = importedMaterial.EmissiveFactor;
		properties.EmissiveIntensity = importedMaterial.EmissiveIntensity;
		properties.Textures.Albedo = CreateTextureRef(importedMaterial.BaseColorTextureIndex, textureNodeIds);
		properties.Textures.Normal = CreateTextureRef(importedMaterial.NormalTextureIndex, textureNodeIds);
		properties.Textures.Orm = CreateTextureRef(ormTextureIndex, textureNodeIds);
		properties.Textures.Emissive = CreateTextureRef(importedMaterial.EmissiveTextureIndex, textureNodeIds);

		materialAsset.AlphaCutoff = importedMaterial.AlphaCutoff;
		materialAsset.DoubleSided = importedMaterial.DoubleSided;
		if (importedMaterial.ClearCoatFactor > 0.0f)
		{
			materialAsset.ClearCoat = new ClearCoatMaterialSettings
			{
				Strength = importedMaterial.ClearCoatFactor,
				Roughness = importedMaterial.ClearCoatRoughnessFactor
			};
		}

		return materialAsset;
	}

	private static AssetRef<Texture> CreateTextureRef(int? index, IReadOnlyList<Guid> textureNodeIds)
	{
		if (index is not { } resolvedIndex || resolvedIndex < 0 || resolvedIndex >= textureNodeIds.Count)
		{
			return default;
		}

		return new AssetRef<Texture> { NodeId = textureNodeIds[resolvedIndex] };
	}

	private static ImportedTexture? ResolveImportedTexture(int? index, IReadOnlyList<ImportedTexture> textures)
	{
		if (index is not { } resolvedIndex || resolvedIndex < 0 || resolvedIndex >= textures.Count)
		{
			return null;
		}

		return textures[resolvedIndex];
	}

	/// <summary>
	/// Packs a material's occlusion, roughness and metalness into one texture, with the strength of its clear coat in
	/// alpha. What the material has no texture for is white, which leaves its factor as it is.
	/// </summary>
	private static ImportedTexture CreateOrmImportedTexture(
		ImportedTexture? metallicRoughnessTexture,
		ImportedTexture? occlusionTexture,
		ImportedTexture? clearCoatTexture,
		int materialIndex)
	{
		var sourceTexture = metallicRoughnessTexture ?? occlusionTexture ?? clearCoatTexture
			?? throw new InvalidOperationException("ORM texture generation requires at least one source texture.");
		var width = sourceTexture.Width;
		var height = sourceTexture.Height;
		var ormPixels = new byte[width * height * 4];
		var metallicRoughnessPixels = metallicRoughnessTexture?.PixelData;
		var occlusionPixels = occlusionTexture?.PixelData;

		for (var pixelOffset = 0; pixelOffset < ormPixels.Length; pixelOffset += 4)
		{
			ormPixels[pixelOffset + 0] = occlusionPixels is not null && pixelOffset < occlusionPixels.Length
				? occlusionPixels[pixelOffset + 0]
				: (byte)255;
			ormPixels[pixelOffset + 1] =
				metallicRoughnessPixels is not null && pixelOffset + 1 < metallicRoughnessPixels.Length
					? metallicRoughnessPixels[pixelOffset + 1]
					: (byte)255;
			ormPixels[pixelOffset + 2] =
				metallicRoughnessPixels is not null && pixelOffset + 2 < metallicRoughnessPixels.Length
					? metallicRoughnessPixels[pixelOffset + 2]
					: (byte)255;
			ormPixels[pixelOffset + 3] = clearCoatTexture is { } clearCoat
				? SampleRedNearest(clearCoat, pixelOffset / 4 % width, pixelOffset / 4 / width, width, height)
				: (byte)255;
		}

		var name = metallicRoughnessTexture?.NameOrPath
		           ?? occlusionTexture?.NameOrPath
		           ?? clearCoatTexture?.NameOrPath
		           ?? $"Material_{materialIndex}_ORM";
		return new ImportedTexture(
			$"{Path.GetFileNameWithoutExtension(name)}_ORM.png",
			width,
			height,
			false,
			TextureSemantic.MetallicRoughness,
			[new TextureMipData(width, height, ormPixels)]);
	}

	/// <summary>
	/// The red channel of <paramref name="texture"/> at the texel that covers (<paramref name="x"/>,
	/// <paramref name="y"/>) of a <paramref name="width"/> by <paramref name="height"/> image, whose size may differ.
	/// </summary>
	private static byte SampleRedNearest(ImportedTexture texture, int x, int y, int width, int height)
	{
		var sourceX = (int)((long)x * texture.Width / width);
		var sourceY = (int)((long)y * texture.Height / height);

		return texture.PixelData[(sourceY * texture.Width + sourceX) * 4];
	}

	private List<AssetArtifactRecord> WriteTextureArtifacts(
		string projectRootPath,
		Guid nodeId,
		string relativeImportedPath,
		ImportedTexture importedTexture)
	{
		// Before anything is written, so a texture that has to wait for a GPU leaves no partial import behind.
		var compressionService = GetCompressionService(importedTexture);
		LogLibraryBuildStage($"Writing texture artifacts for '{importedTexture.NameOrPath}' ({importedTexture.Width}x{importedTexture.Height}, {importedTexture.Semantic}).");
		ImportedTextureSerializer.Write(GetAbsolutePath(projectRootPath, relativeImportedPath), importedTexture);

		var d3d12RelativePath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ArtifactsFolderName,
			nodeId.ToString("D"),
			"runtime-d3d12.bin"));
		var metalRelativePath = NormalizeRelativePath(Path.Combine(
			AssetPipelinePaths.LibraryFolderName,
			AssetPipelinePaths.ArtifactsFolderName,
			nodeId.ToString("D"),
			"runtime-metal.bin"));
		var artifacts = new List<(string ArtifactKey, string Target, string RelativePath, string AbsolutePath)>(1);
		LogLibraryBuildStage($"Building runtime texture for '{importedTexture.NameOrPath}'.");
		var texture = CreateRuntimeTexture(importedTexture, compressionService);
		LogLibraryBuildStage($"Built runtime texture for '{importedTexture.NameOrPath}' ({texture.MipCount} mips, {texture.Format}).");
		var compressionFamily = TextureCompressionCompiler.TryGetBcRuntimeFormat(importedTexture, out _)
			? TextureCompressionFamily.Bc
			: TextureCompressionFamily.None;
		if (OperatingSystem.IsMacOS())
		{
			var metalAbsolutePath = GetAbsolutePath(projectRootPath, metalRelativePath);
			TextureArtifactSerializer.Write(
				metalAbsolutePath,
				texture,
				importedTexture.Semantic,
				compressionFamily);
			artifacts.Add(("runtime-metal", "metal", metalRelativePath, metalAbsolutePath));
		}
		else
		{
			var d3d12AbsolutePath = GetAbsolutePath(projectRootPath, d3d12RelativePath);
			TextureArtifactSerializer.Write(
				d3d12AbsolutePath,
				texture,
				importedTexture.Semantic,
				compressionFamily);
			artifacts.Add(("runtime-d3d12", "d3d12", d3d12RelativePath, d3d12AbsolutePath));
		}

		return CreateTextureArtifactRecords(nodeId, artifacts);
	}

	/// <summary>
	/// The service that compresses <paramref name="importedTexture"/>, or null when it stays uncompressed. A texture that
	/// compiles to a block-compressed format, in a pipeline created without the service, defers the import of its source
	/// rather than falling back to an uncompressed artifact that later refreshes would take as current.
	/// </summary>
	private ITextureGpuCompressionService? GetCompressionService(ImportedTexture importedTexture)
	{
		if (TextureCompressionCompiler.TryGetBcRuntimeFormat(importedTexture, out var format) == false)
		{
			return null;
		}

		if (_textureGpuCompressionService is null)
		{
			var name = Path.GetFileName(importedTexture.NameOrPath ?? string.Empty);
			throw new DeferredImportException(
				$"Texture '{name}' compiles to {format}, which needs GPU texture compression.");
		}

		return _textureGpuCompressionService;
	}

	/// <param name="compressionService">From <see cref="GetCompressionService"/>: null keeps the texture uncompressed.</param>
	private static Texture CreateRuntimeTexture(
		ImportedTexture importedTexture,
		ITextureGpuCompressionService? compressionService)
	{
		if (compressionService is null)
		{
			// Uncompressed textures keep the decoded layout: 8-bit RGBA, or half floats for HDR sources.
			var mips = TextureMipGenerator.GenerateMipChain(
				importedTexture.MipLevels[0],
				importedTexture.Format,
				importedTexture.AlphaCoverageCutoff);
			if (importedTexture.Dimension == TextureDimension.Cube)
			{
				return Texture.CreateCube(
					importedTexture.NameOrPath,
					importedTexture.Width,
					importedTexture.IsSrgb,
					importedTexture.Format,
					mips);
			}

			return new Texture(
				importedTexture.NameOrPath,
				importedTexture.Width,
				importedTexture.Height,
				importedTexture.IsSrgb,
				importedTexture.Format,
				mips);
		}

		return compressionService.CompileBcTexture(importedTexture);
	}

	private void BeginLibraryBuildDiagnostics(string message)
	{
		_libraryBuildStopwatch = Stopwatch.StartNew();
		LogLibraryBuildStage(message);
	}

	private void LogLibraryBuildStage(string message)
	{
		var stopwatch = _libraryBuildStopwatch;
		if (stopwatch is null)
		{
			return;
		}

		using var process = Process.GetCurrentProcess();
		var managedMiB = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
		var workingSetMiB = process.WorkingSet64 / (1024.0 * 1024.0);
		var privateBytesMiB = process.PrivateMemorySize64 / (1024.0 * 1024.0);
		Console.Error.WriteLine(
			$"[Library Build +{stopwatch.Elapsed.TotalSeconds:F1}s | managed {managedMiB:F0} MiB | working set {workingSetMiB:F0} MiB | private {privateBytesMiB:F0} MiB] {message}");
	}

	/// <summary>
	/// Thrown by an importer when its source needs a service this pipeline was created without. <see cref="ImportSource"/>
	/// catches it and defers the source; the message is the reason reported for it.
	/// </summary>
	private sealed class DeferredImportException(string reason) : Exception(reason);

	private static List<AssetArtifactRecord> CreateTextureArtifactRecords(
		Guid nodeId,
		IReadOnlyList<(string ArtifactKey, string Target, string RelativePath, string AbsolutePath)> artifacts)
	{
		var results = new List<AssetArtifactRecord>(artifacts.Count);
		for (var i = 0; i < artifacts.Count; i++)
		{
			var artifact = artifacts[i];
			var fileInfo = new FileInfo(artifact.AbsolutePath);
			var contentHash = AssetHashing.ComputeFileHash(artifact.AbsolutePath);
			results.Add(new AssetArtifactRecord
			{
				NodeId = nodeId,
				ArtifactKey = artifact.ArtifactKey,
				Kind = "RuntimeTexture",
				Target = artifact.Target,
				RelativePath = artifact.RelativePath,
				ContentHash = contentHash,
				ByteSize = fileInfo.Length,
				ChunkIndex = 0,
				ChunkCount = 1,
				StreamGroup = "default",
				MetadataJson = "{}"
			});
		}

		return results;
	}

	private AssetDatabaseEntry CreateDatabaseEntry(string projectRootPath, AssetNodeRecord node)
	{
		var entry = new AssetDatabaseEntry
		{
			Id = node.NodeId,
			SourceId = node.SourceId,
			Type = node.Type,
			Name = node.Name,
			NodeKey = node.NodeKey,
			IsGenerated = node.IsGenerated,
			RelativeSourcePath = node.RelativeSourcePath,
			RelativeAssetPath = node.RelativeAssetPath,
			RelativeStatePath = node.RelativeMetaPath,
			RelativeMetaPath = node.RelativeMetaPath,
			Artifacts = _index.GetArtifactsForNode(projectRootPath, node.NodeId).ToList(),
			SummaryJson = string.IsNullOrWhiteSpace(node.SummaryJson) ? "{}" : node.SummaryJson
		};

		return entry;
	}

	private void DeleteSourceArtifacts(string projectRootPath, Guid sourceId)
	{
		var nodeIds = _index.GetNodes(projectRootPath)
			.Where(node => node.SourceId == sourceId)
			.Select(node => node.NodeId);
		DeleteLibraryFiles(projectRootPath, sourceId, nodeIds);
	}

	/// <summary>Deletes a source's imported files and the artifact folders of its nodes.</summary>
	private static void DeleteLibraryFiles(string projectRootPath, Guid sourceId, IEnumerable<Guid> nodeIds)
	{
		var importedDirectory =
			Path.Combine(AssetPipelinePaths.GetImportedRoot(projectRootPath), sourceId.ToString("D"));
		if (Directory.Exists(importedDirectory))
		{
			Directory.Delete(importedDirectory, recursive: true);
		}

		foreach (var nodeId in nodeIds)
		{
			var artifactDirectory = Path.Combine(AssetPipelinePaths.GetArtifactsRoot(projectRootPath),
				nodeId.ToString("D"));
			if (Directory.Exists(artifactDirectory))
			{
				Directory.Delete(artifactDirectory, recursive: true);
			}
		}
	}

	private void DeleteIndexedSource(string projectRootPath, Guid sourceId)
	{
		DeleteSourceArtifacts(projectRootPath, sourceId);
		_index.DeleteSource(projectRootPath, sourceId);
	}

	private static string ToProjectRelativePath(string projectRootPath, string absolutePath)
	{
		var relative = Path.GetRelativePath(projectRootPath, absolutePath);
		return NormalizeRelativePath(relative);
	}

	private static string NormalizeRelativePath(string relativePath)
	{
		return relativePath.Replace(Path.DirectorySeparatorChar, '/');
	}

	private static string GetAbsolutePath(string projectRootPath, string relativePath)
	{
		var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
		return Path.GetFullPath(Path.Combine(projectRootPath, normalized));
	}

	private static Dictionary<Guid, List<SavedEntity>> BuildPrefabChildrenMap(List<SavedEntity> entities)
	{
		var childrenByParent = new Dictionary<Guid, List<SavedEntity>>();
		for (var i = 0; i < entities.Count; i++)
		{
			if (entities[i].ParentEntityId is not { } parentEntityId)
			{
				continue;
			}

			if (childrenByParent.TryGetValue(parentEntityId, out var children) == false)
			{
				children = [];
				childrenByParent[parentEntityId] = children;
			}

			children.Add(entities[i]);
		}

		return childrenByParent;
	}

	private Entity InstantiatePrefabEntities(
		EditorScene scene,
		string projectRootPath,
		Guid prefabNodeId,
		SavedEntity rootEntity,
		Dictionary<Guid, SavedEntity> entitiesById,
		Dictionary<Guid, List<SavedEntity>> childrenByParent,
		List<string> skippedComponents)
	{
		var resolvedEntitiesById =
			ResolvePrefabEntitiesForInstantiation(projectRootPath, rootEntity.EntityId, entitiesById, childrenByParent);
		var instantiatedEntitiesBySourceId = new Dictionary<Guid, Entity>(resolvedEntitiesById.Count);
		CreateInstantiatedPrefabEntities(scene, prefabNodeId, rootEntity.EntityId, resolvedEntitiesById,
			childrenByParent, instantiatedEntitiesBySourceId, parent: null);
		ApplyInstantiatedPrefabEntityState(scene, resolvedEntitiesById, instantiatedEntitiesBySourceId, skippedComponents);
		return instantiatedEntitiesBySourceId[rootEntity.EntityId];
	}

	private static void ApplySpawnPosition(World world, Entity rootEntity, Vector3? spawnPosition)
	{
		if (spawnPosition is not { } position)
		{
			return;
		}

		if (world.HasComponent<LocalTransform>(rootEntity))
		{
			world.SetLocalPosition(rootEntity, position);
			return;
		}

		world.AddTransform(rootEntity, Matrix4x4.CreateTranslation(position));
	}

	private Dictionary<Guid, SavedEntity> ResolvePrefabEntitiesForInstantiation(
		string projectRootPath,
		Guid rootEntityId,
		IReadOnlyDictionary<Guid, SavedEntity> entitiesById,
		IReadOnlyDictionary<Guid, List<SavedEntity>> childrenByParent)
	{
		var resolvedEntitiesById = new Dictionary<Guid, SavedEntity>();
		var pendingEntityIds = new Stack<Guid>();
		pendingEntityIds.Push(rootEntityId);
		while (pendingEntityIds.Count > 0)
		{
			var entityId = pendingEntityIds.Pop();
			if (entitiesById.TryGetValue(entityId, out var sourceEntity) == false ||
			    resolvedEntitiesById.ContainsKey(entityId))
			{
				continue;
			}

			resolvedEntitiesById[entityId] = ResolvePrefabEntityForInstantiation(projectRootPath, sourceEntity);
			if (childrenByParent.TryGetValue(entityId, out var children) == false)
			{
				continue;
			}

			for (var i = 0; i < children.Count; i++)
			{
				pendingEntityIds.Push(children[i].EntityId);
			}
		}

		return resolvedEntitiesById;
	}

	private void CreateInstantiatedPrefabEntities(
		EditorScene scene,
		Guid prefabNodeId,
		Guid sourceEntityId,
		IReadOnlyDictionary<Guid, SavedEntity> resolvedEntitiesById,
		IReadOnlyDictionary<Guid, List<SavedEntity>> childrenByParent,
		Dictionary<Guid, Entity> instantiatedEntitiesBySourceId,
		Entity? parent)
	{
		if (resolvedEntitiesById.TryGetValue(sourceEntityId, out var sourceEntity) == false)
		{
			return;
		}

		var world = scene.World;
		var entity = CreateEntity(world, sourceEntity);
		instantiatedEntitiesBySourceId[sourceEntityId] = entity;
		scene.EntityIds[entity] = Guid.NewGuid();
		scene.EntityCellKeys[entity] = SceneCellKey.Global;
		scene.EntityPrefabSourcePaths[entity] = CreateInstantiatedPrefabSourcePath(prefabNodeId, sourceEntity);
		if (string.IsNullOrWhiteSpace(sourceEntity.Icon) == false)
		{
			scene.EntityIcons[entity] = sourceEntity.Icon;
		}

		if (parent is { } parentEntity)
		{
			world.SetParent(entity, parentEntity);
		}

		if (childrenByParent.TryGetValue(sourceEntityId, out var children) == false)
		{
			return;
		}

		for (var i = 0; i < children.Count; i++)
		{
			CreateInstantiatedPrefabEntities(scene, prefabNodeId, children[i].EntityId, resolvedEntitiesById,
				childrenByParent, instantiatedEntitiesBySourceId, entity);
		}
	}

	private void ApplyInstantiatedPrefabEntityState(
		EditorScene scene,
		IReadOnlyDictionary<Guid, SavedEntity> resolvedEntitiesById,
		IReadOnlyDictionary<Guid, Entity> instantiatedEntitiesBySourceId,
		List<string> skippedComponents)
	{
		foreach (var entry in instantiatedEntitiesBySourceId)
		{
			var sourceEntity = resolvedEntitiesById[entry.Key];
			var entity = entry.Value;
			scene.World.SetEnabled(entity, sourceEntity.Enabled);
			for (var i = 0; i < sourceEntity.Components.Count; i++)
			{
				ApplySavedComponent(scene, instantiatedEntitiesBySourceId, entity, sourceEntity.Components[i],
					skippedComponents);
			}
		}
	}

	private SavedEntity ResolvePrefabEntityForInstantiation(string projectRootPath, SavedEntity sourceEntity)
	{
		var resolvedEntity = EditorPrefabUtility.CloneEntity(sourceEntity);
		if (resolvedEntity.PrefabSourcePath.Count == 0)
		{
			return resolvedEntity;
		}

		if (TryResolveNestedPrefabSourceEntity(projectRootPath, resolvedEntity.PrefabSourcePath[0], new HashSet<Guid>(),
			    out var nestedSourceEntity))
		{
			resolvedEntity = EditorPrefabUtility.MergePrefabSourceEntity(resolvedEntity, nestedSourceEntity);
		}

		return resolvedEntity;
	}

	private bool TryResolveNestedPrefabSourceEntity(
		string projectRootPath,
		SavedPrefabLink sourceLink,
		HashSet<Guid> prefabAssetStack,
		out SavedEntity sourceEntity)
	{
		sourceEntity = null!;
		if (sourceLink.PrefabAssetId == Guid.Empty || sourceLink.PrefabEntityId == Guid.Empty)
		{
			return false;
		}

		if (prefabAssetStack.Add(sourceLink.PrefabAssetId) == false)
		{
			throw new InvalidOperationException(
				$"Cyclic prefab nesting detected while resolving prefab '{sourceLink.PrefabAssetId}'.");
		}

		if (_index.TryGetNode(projectRootPath, sourceLink.PrefabAssetId, out var prefabNode) == false ||
		    prefabNode.Type != AssetType.Prefab)
		{
			prefabAssetStack.Remove(sourceLink.PrefabAssetId);
			return false;
		}

		var prefabFile = PrefabAssetFile.Load(GetAbsolutePath(projectRootPath, prefabNode.RelativeAssetPath));
		var nestedSource = prefabFile.Entities.FirstOrDefault(entity => entity.EntityId == sourceLink.PrefabEntityId);
		if (nestedSource is null)
		{
			prefabAssetStack.Remove(sourceLink.PrefabAssetId);
			return false;
		}

		sourceEntity = EditorPrefabUtility.CloneEntity(nestedSource);
		if (sourceEntity.PrefabSourcePath.Count > 0 &&
		    TryResolveNestedPrefabSourceEntity(projectRootPath, sourceEntity.PrefabSourcePath[0], prefabAssetStack,
			    out var deepSourceEntity))
		{
			sourceEntity = EditorPrefabUtility.MergePrefabSourceEntity(sourceEntity, deepSourceEntity);
		}

		prefabAssetStack.Remove(sourceLink.PrefabAssetId);
		return true;
	}

	private static List<SavedPrefabLink> CreateInstantiatedPrefabSourcePath(Guid prefabNodeId, SavedEntity sourceEntity)
	{
		var sourcePath = new List<SavedPrefabLink>(1 + sourceEntity.PrefabSourcePath.Count)
		{
			new()
			{
				PrefabAssetId = prefabNodeId,
				PrefabEntityId = sourceEntity.EntityId
			}
		};
		sourcePath.AddRange(EditorPrefabUtility.ClonePrefabSourcePath(sourceEntity.PrefabSourcePath));
		return sourcePath;
	}

	private static Entity CreateEntity(World world, SavedEntity savedEntity)
	{
		if (savedEntity.HasName && savedEntity.LocalTransform is { } transformWithName)
		{
			return world.CreateEntity(savedEntity.Name, transformWithName);
		}

		if (savedEntity.HasName)
		{
			return world.CreateEntity(savedEntity.Name);
		}

		var entity = world.CreateEntity();
		if (savedEntity.LocalTransform is { } transform)
		{
			world.AddTransform(entity, transform);
		}

		return entity;
	}

	private void ApplySavedComponent(EditorScene scene, IReadOnlyDictionary<Guid, Entity> sourceEntitiesById,
		Entity entity, SavedComponent component, List<string> skippedComponents)
	{
		if (TryResolveComponentType(component, out var componentType) == false)
		{
			skippedComponents.Add(DescribeSavedComponent(component));
			return;
		}

		// The name is authored per entity rather than carried by the saved component list.
		if (componentType == typeof(NameComponent))
		{
			return;
		}

		if (componentType.IsValueType == false || typeof(IEntityComponent).IsAssignableFrom(componentType) == false)
		{
			skippedComponents.Add($"{DescribeSavedComponent(component)} (not a component struct)");
			return;
		}

		var deserialized = EditorEntityReferenceUtility.DeserializeValue(component.Data, componentType, entityId =>
		{
			return sourceEntitiesById.TryGetValue(entityId, out var resolvedEntity)
				? resolvedEntity
				: null;
		});
		RuntimeComponentAccessor.WriteBoxed(scene.World, entity, componentType,
			deserialized ?? ProjectTypeStateTransferUtility.CreateDefaultValue(componentType));
		scene.World.SetComponentEnabled(entity, componentType, component.Enabled);
	}

	// Mirrors the resolution order used when loading scenes: the project type resolver is the only
	// source that knows about gameplay types, and the loaded-assembly scan covers engine types when
	// no resolver was supplied.
	private bool TryResolveComponentType(SavedComponent component, out Type componentType)
	{
		if (_typeResolver?.TryResolveStableTypeId(component.TypeId, out componentType) == true)
		{
			return true;
		}

		if (_typeResolver?.TryResolveType(component.Type, out componentType) == true)
		{
			return true;
		}

		return ProjectTypeResolverUtility.TryResolveFromLoadedAssemblies(component.TypeId, out componentType) ||
		       ProjectTypeResolverUtility.TryResolveFromLoadedAssemblies(component.Type, out componentType);
	}

	private static string DescribeSavedComponent(SavedComponent component)
	{
		return string.IsNullOrWhiteSpace(component.TypeId) ? component.Type : component.TypeId;
	}

	private void ReportSkippedPrefabComponents(string prefabRelativePath, List<string> skippedComponents)
	{
		if (skippedComponents.Count == 0)
		{
			return;
		}

		var distinctComponents = skippedComponents.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
		var message =
			$"Instantiated prefab '{prefabRelativePath}' without {skippedComponents.Count} component(s) that could not be applied: " +
			$"{string.Join(", ", distinctComponents)}. " +
			"Gameplay components need the gameplay assembly to be built and loaded.";
		Console.WriteLine($"[Prefab] {message}");
		_notificationService?.ReportError(message);
	}

	private static string GetUniqueDestinationPath(string destinationFolder, string baseName, string extension)
	{
		var index = 0;
		while (true)
		{
			var fileName = index == 0 ? $"{baseName}{extension}" : $"{baseName} {index}{extension}";
			var candidate = Path.Combine(destinationFolder, fileName);
			if (File.Exists(candidate) == false)
			{
				return candidate;
			}

			index++;
		}
	}

	/// <summary>
	/// A LodGroup for a model whose renderers would otherwise switch levels separately: one with two or more renderers
	/// that have levels of detail, such as a tree's trunk and leaves. Its bounds enclose every renderer of the model, in
	/// the model's space, and its thresholds are the model's, fitted to its deepest mesh.
	/// </summary>
	private static ImportedModelLodGroup? CreateModelLodGroup(
		ImportedModelAssetFile modelGraph,
		IReadOnlyList<(int ModelNodeIndex, BoundingSphere Bounds, int LevelCount)> renderedMeshes,
		IReadOnlyList<float> lodScreenSizes)
	{
		var meshesWithLevels = renderedMeshes.Count(mesh => mesh.LevelCount > 1);
		if (meshesWithLevels < 2)
		{
			return null;
		}

		var nodeWorlds = new Matrix4x4[modelGraph.Nodes.Count];
		for (var i = 0; i < modelGraph.Nodes.Count; i++)
		{
			var node = modelGraph.Nodes[i];
			nodeWorlds[i] = node.ParentIndex >= 0
				? node.LocalTransform * nodeWorlds[node.ParentIndex]
				: node.LocalTransform;
		}

		var spheres = new List<(Vector3 Center, float Radius)>(renderedMeshes.Count);
		foreach (var mesh in renderedMeshes)
		{
			var world = nodeWorlds[mesh.ModelNodeIndex];
			var scale = MathF.Max(
				new Vector3(world.M11, world.M12, world.M13).Length(),
				MathF.Max(
					new Vector3(world.M21, world.M22, world.M23).Length(),
					new Vector3(world.M31, world.M32, world.M33).Length()));
			spheres.Add((Vector3.Transform(mesh.Bounds.Center, world), mesh.Bounds.Radius * scale));
		}

		var minimum = new Vector3(float.MaxValue);
		var maximum = new Vector3(float.MinValue);
		foreach (var sphere in spheres)
		{
			minimum = Vector3.Min(minimum, sphere.Center - new Vector3(sphere.Radius));
			maximum = Vector3.Max(maximum, sphere.Center + new Vector3(sphere.Radius));
		}

		var center = (minimum + maximum) * 0.5f;
		var radius = 0.0f;
		foreach (var sphere in spheres)
		{
			radius = MathF.Max(radius, Vector3.Distance(center, sphere.Center) + sphere.Radius);
		}

		var levelCount = Math.Min(renderedMeshes.Max(mesh => mesh.LevelCount), GpuDrawBatchLodData.MaxLevelCount);
		return new ImportedModelLodGroup
		{
			ScreenSizes = Mesh.FitLodScreenSizes(lodScreenSizes, levelCount - 1),
			BoundsCenter = center,
			BoundsRadius = radius
		};
	}

	private static string GetMeshNodeKey(string hierarchyKey, int meshIndex, string meshName)
	{
		return $"mesh:{hierarchyKey}:{meshIndex}:{SanitizeKey(meshName)}";
	}

	private static string SanitizeKey(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return "unnamed";
		}

		var chars = value
			.Select(character => char.IsLetterOrDigit(character) ? character : '-')
			.ToArray();
		return new string(chars);
	}

	private static void WriteJsonFile<T>(string absolutePath, T value)
	{
		var directory = Path.GetDirectoryName(absolutePath);
		if (string.IsNullOrWhiteSpace(directory) == false)
		{
			Directory.CreateDirectory(directory);
		}

		File.WriteAllText(absolutePath, JsonSerializer.Serialize(value, AssetJson.SerializerOptions));
	}

	private sealed class ImportGraph
	{
		public required List<AssetNodeRecord> Nodes { get; init; }
		public required List<AssetArtifactRecord> Artifacts { get; init; }
		public required List<AssetDependencyRecord> Dependencies { get; init; }
	}

	private readonly record struct MaterialDependency(Guid TargetNodeId, string Kind);

	private delegate ImportGraph ImportSourceDelegate(
		string projectRootPath,
		string absoluteSourcePath,
		string relativeSourcePath,
		string relativeMetaPath,
		AssetSourceMetaFile metadata);

	private sealed class AssetImporterDescriptor
	{
		private readonly Func<string, bool> _canImport;
		private readonly Func<string> _createDefaultSettingsJson;
		private readonly ImportSourceDelegate _import;
		private readonly Func<string, string>? _computeInputsHash;
		private readonly Func<string, bool>? _hasExternalInputs;

		/// <param name="computeInputsHash">
		/// For a source that compiles other files with it, such as a Yarn project and its <c>.yarn</c> files: hashes the
		/// source together with everything it reads, from its absolute path. The source is then rechecked on every
		/// refresh, because its own size and write time don't change when only an input does.
		/// </param>
		/// <param name="hasExternalInputs">
		/// Which sources <paramref name="computeInputsHash"/> applies to, for an importer whose formats only sometimes read
		/// other files; a <c>.gltf</c> does, an <c>.fbx</c> does not. Every source when omitted.
		/// </param>
		public AssetImporterDescriptor(
			string id,
			int version,
			Func<string, bool> canImport,
			Func<string> createDefaultSettingsJson,
			ImportSourceDelegate import,
			Func<string, string>? computeInputsHash = null,
			Func<string, bool>? hasExternalInputs = null)
		{
			Id = id;
			Version = version;
			_canImport = canImport ?? throw new ArgumentNullException(nameof(canImport));
			_createDefaultSettingsJson = createDefaultSettingsJson ??
			                             throw new ArgumentNullException(nameof(createDefaultSettingsJson));
			_import = import ?? throw new ArgumentNullException(nameof(import));
			_computeInputsHash = computeInputsHash;
			_hasExternalInputs = hasExternalInputs;
		}

		public string Id { get; }
		public int Version { get; }

		/// <summary>Whether the source reads other files, so only <see cref="ComputeSourceContentHash"/> can tell it changed.</summary>
		public bool HasExternalInputs(string absoluteSourcePath) =>
			_computeInputsHash is not null && (_hasExternalInputs?.Invoke(absoluteSourcePath) ?? true);

		public bool CanImport(string relativePath) => _canImport(relativePath);
		public string CreateDefaultSettingsJson() => _createDefaultSettingsJson();

		/// <summary>The hash a source's staleness is judged by: its own content, plus its inputs' when it has any.</summary>
		public string ComputeSourceContentHash(string absoluteSourcePath) =>
			HasExternalInputs(absoluteSourcePath)
				? _computeInputsHash!(absoluteSourcePath)
				: AssetHashing.ComputeFileHash(absoluteSourcePath);

		public ImportGraph Import(
			string projectRootPath,
			string absoluteSourcePath,
			string relativeSourcePath,
			string relativeMetaPath,
			AssetSourceMetaFile metadata)
		{
			return _import(projectRootPath, absoluteSourcePath, relativeSourcePath, relativeMetaPath, metadata);
		}
	}
}
