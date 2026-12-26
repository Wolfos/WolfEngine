using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.UI;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Editor.Projects;

public interface IEditorProjectService
{
	bool HasOpenProject { get; }
	string? ProjectRootPath { get; }
	string? AssetsPath { get; }
	string? LibraryPath { get; }
	string? DatabasePath { get; }
	string? GameplayProjectRelativePath { get; }
	string? GameplayProjectPath { get; }
	AssetDatabase CurrentAssetDatabase { get; }
	IAssetCatalog CurrentAssetCatalog => HasOpenProject && ProjectRootPath is not null
		? new AssetCatalog([new DirectoryAssetMount("project", "Project", ProjectRootPath, false, CurrentAssetDatabase)])
		: new AssetCatalog([]);
	internal long AssetDatabaseRevision => 0;

	internal bool CreateProject(string parentFolder, string projectName, out string errorMessage);
	internal bool OpenProject(string projectRoot, out string errorMessage);
	internal void CloseProject();
	AssetDatabaseRefreshResult ReloadAssetDatabase();
	internal void ReloadAssetDatabaseFromIndex();
	internal void ReloadAssetMounts() { }

	/// <summary>Imports one source again and updates the current asset database and the assets that depend on it.</summary>
	/// <returns>
	/// What happened to the source. <see cref="AssetSourceImportStatus.Deferred"/> means the pipeline lacks a service the
	/// source needs, as in a tool without a renderer; see <see cref="IProjectAssetPipelineService.GetDeferredSources"/>.
	/// </returns>
	AssetSourceImportStatus RefreshAssetSource(string relativeSourcePath);

	/// <inheritdoc cref="RefreshAssetSource(string)"/>
	AssetSourceImportStatus RefreshAssetSource(string relativeSourcePath, Guid preservedRuntimeAssetId) =>
		RefreshAssetSource(relativeSourcePath);

	internal void SaveAssetDatabase(AssetDatabase database);
	internal AssetDatabase CloneCurrentAssetDatabase();
	bool TryGetAsset(Guid assetId, out AssetDatabaseEntry asset);
	bool TryGetMountedAsset(Guid assetId, out MountedAsset asset)
	{
		if (TryGetAsset(assetId, out var entry) && ProjectRootPath is not null)
		{
			asset = new MountedAsset(new DirectoryAssetMount("project", "Project", ProjectRootPath, false,
				new AssetDatabase { Assets = [entry] }), entry);
			return true;
		}
		asset = default;
		return false;
	}
	string GetAbsoluteAssetPath(Guid assetId, string relativePath) => GetAbsolutePath(relativePath);
	bool IsAssetReadOnly(Guid assetId) => false;
	string GetAbsolutePath(string relativePath);
	void DeleteAssetSource(string relativeSourcePath);
	void DeleteFolder(string relativeFolderPath);
	string RenameAssetSource(string relativeSourcePath, string newName);
	string RenameFolder(string relativeFolderPath, string newName);
	string MoveAssetSourceToFolder(string relativeSourcePath, string targetFolderPath);
	string MoveFolderToFolder(string relativeFolderPath, string targetFolderPath);
	string CreateFolder(string parentFolderPath, string folderName);
}

public readonly record struct AssetDatabaseRefreshResult(IReadOnlyCollection<Guid> InvalidatedAssetIds)
{
	public static AssetDatabaseRefreshResult Empty { get; } = new(Array.Empty<Guid>());
}

internal sealed class EditorProjectService : IEditorProjectService
{
	private readonly IProjectAssetPipelineService _assetPipelineService;
	private readonly IAssetInstanceRegistry _assetInstanceRegistry;
	private readonly IEditorNotificationService? _notificationService;
	private readonly IServiceProvider? _serviceProvider;
	private readonly IShaderProvider? _shaderProvider;
	private readonly IEngineAssetMountProvider _engineAssetMountProvider;
	private AssetDatabase _currentAssetDatabase = new();
	private IAssetCatalog _currentAssetCatalog = new AssetCatalog([]);
	private long _assetDatabaseRevision;
	private string? _projectRootPath;
	private EditorProjectManifest? _projectManifest;

	public EditorProjectService(
		IProjectAssetPipelineService assetPipelineService,
		IAssetInstanceRegistry assetInstanceRegistry,
		IEditorNotificationService? notificationService = null,
		IServiceProvider? serviceProvider = null,
		IShaderProvider? shaderProvider = null,
		IEngineAssetMountProvider? engineAssetMountProvider = null)
	{
		_assetPipelineService = assetPipelineService ?? throw new ArgumentNullException(nameof(assetPipelineService));
		_assetInstanceRegistry = assetInstanceRegistry ?? throw new ArgumentNullException(nameof(assetInstanceRegistry));
		_notificationService = notificationService;
		_serviceProvider = serviceProvider;
		_shaderProvider = shaderProvider;
		_engineAssetMountProvider = engineAssetMountProvider ?? EmptyEngineAssetMountProvider.Instance;
		_assetInstanceRegistry.Clear();
	}

	public bool HasOpenProject => string.IsNullOrWhiteSpace(_projectRootPath) == false;
	public string? ProjectRootPath => _projectRootPath;
	public string? AssetsPath => HasOpenProject ? AssetPipelinePaths.GetAssetsPath(_projectRootPath!) : null;
	public string? LibraryPath => HasOpenProject ? AssetPipelinePaths.GetLibraryPath(_projectRootPath!) : null;
	public string? DatabasePath => LibraryPath;
	public string? GameplayProjectRelativePath => HasOpenProject ? _projectManifest?.GameplayProjectRelativePath : null;
	public string? GameplayProjectPath => HasOpenProject && string.IsNullOrWhiteSpace(_projectManifest?.GameplayProjectRelativePath) == false
		? GetAbsolutePath(_projectManifest.GameplayProjectRelativePath)
		: null;
	public AssetDatabase CurrentAssetDatabase => _currentAssetDatabase;
	public IAssetCatalog CurrentAssetCatalog => _currentAssetCatalog;
	public long AssetDatabaseRevision => _assetDatabaseRevision;

	internal static bool TryGetNewProjectPath(string directory, out string destination, out string error)
	{
		destination = string.Empty;
		try
		{
			var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
			if (!PortableFileName.IsValid(name))
				throw new ArgumentException("Choose a valid project directory name.");
			destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
			if (File.Exists(destination) || new DirectoryInfo(destination).LinkTarget != null ||
			    (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()))
				throw new IOException($"Choose a new or empty project directory. '{destination}' is already in use.");
			error = string.Empty;
			return true;
		}
		catch (Exception ex)
		{
			error = ex.Message;
			return false;
		}
	}

	public bool CreateProject(string parentFolder, string projectName, out string errorMessage)
	{
		errorMessage = string.Empty;
		if (string.IsNullOrWhiteSpace(parentFolder))
		{
			errorMessage = "Choose a parent folder for the new project.";
			return false;
		}

		projectName = projectName.Trim();
		if (string.IsNullOrWhiteSpace(projectName))
		{
			errorMessage = "Enter a project name.";
			return false;
		}

		if (PortableFileName.IsValid(projectName) == false)
		{
			errorMessage = "Project name contains invalid characters.";
			return false;
		}

		if (!TryGetNewProjectPath(Path.Combine(parentFolder, projectName), out var projectRoot, out errorMessage))
			return false;

		try
		{
			Directory.CreateDirectory(projectRoot);
			_assetPipelineService.InitializeProject(projectRoot);
			ProjectGameplayScaffolder.Scaffold(projectRoot, projectName);
			EditorProjectManifestFile.Save(projectRoot, new EditorProjectManifest
			{
				GameplayProjectRelativePath = ProjectGameplayScaffolder.GetGameplayProjectRelativePath(projectName)
			});
		}
		catch (Exception ex)
		{
			errorMessage = $"Failed to create project: {ex.Message}";
			return false;
		}

		return OpenProject(projectRoot, out errorMessage);
	}

	public bool OpenProject(string projectRoot, out string errorMessage)
	{
		errorMessage = string.Empty;
		if (string.IsNullOrWhiteSpace(projectRoot))
		{
			errorMessage = "Choose a project folder to open.";
			return false;
		}

		var fullProjectRoot = Path.GetFullPath(projectRoot);
		var assetsPath = AssetPipelinePaths.GetAssetsPath(fullProjectRoot);
		var libraryPath = AssetPipelinePaths.GetLibraryPath(fullProjectRoot);

		if (Directory.Exists(fullProjectRoot) == false)
		{
			errorMessage = $"Project folder '{fullProjectRoot}' does not exist.";
			return false;
		}

		if (Directory.Exists(assetsPath) == false)
		{
			errorMessage = "Project folder must contain an Assets subfolder.";
			return false;
		}

		if (File.Exists(EditorProjectManifestFile.GetPath(fullProjectRoot)) == false)
		{
			errorMessage = $"Project folder must contain a {EditorProjectManifestFile.FileName} manifest.";
			return false;
		}

		try
		{
			var manifest = EditorProjectManifestFile.Load(fullProjectRoot);
			ValidateManifest(fullProjectRoot, manifest);
			var shouldRebuildAssetDatabase = Directory.Exists(libraryPath) == false;

			// Upgrade sources before importing them; the importer cannot read the old reference shape.
			var migratedAnimationAssets = AnimationSequenceMigration.UpgradeProject(fullProjectRoot) +
				AnimationAssetRefMigration.UpgradeProject(fullProjectRoot);
			WaterSplineMigration.UpgradeProject(fullProjectRoot);
			ExposureSettingsMigration.UpgradeProject(fullProjectRoot);
			ComponentFieldRenameMigration.UpgradeProject(fullProjectRoot);
			_projectRootPath = fullProjectRoot;
			_shaderProvider?.SetProjectRoot(_projectRootPath);
			_projectManifest = manifest;
			_assetInstanceRegistry.Clear();
			ApplyDatabase(shouldRebuildAssetDatabase
				? _assetPipelineService.RebuildProject(_projectRootPath)
				: _assetPipelineService.RefreshProjectIncremental(_projectRootPath));
			if (shouldRebuildAssetDatabase)
			{
				_notificationService?.ReportInfo("Library folder was missing. Rebuilt the asset database from project sources.");
			}

			if (migratedAnimationAssets > 0)
			{
				_notificationService?.ReportInfo($"Upgraded {migratedAnimationAssets} animation assets to the current format.");
			}
			ClearUndoHistory();
			return true;
		}
		catch (Exception ex)
		{
			ReleaseAssetDatabaseConnections();
			_projectRootPath = null;
			_shaderProvider?.SetProjectRoot(null);
			_projectManifest = null;
			_currentAssetDatabase = new AssetDatabase();
			_currentAssetCatalog = new AssetCatalog([]);
			_assetInstanceRegistry.Clear();
			errorMessage = $"Failed to open project: {ex.Message}";
			Console.WriteLine(ex.Message);
			Console.WriteLine(ex.StackTrace);
			return false;
		}
	}

	public void CloseProject()
	{
		ReleaseAssetDatabaseConnections();
		_projectRootPath = null;
		_shaderProvider?.SetProjectRoot(null);
		_projectManifest = null;
		_currentAssetDatabase = new AssetDatabase();
		_currentAssetCatalog = new AssetCatalog([]);
		_assetInstanceRegistry.Clear();
		ClearUndoHistory();
	}

	public AssetDatabaseRefreshResult ReloadAssetDatabase()
	{
		ClearUndoHistory();
		if (HasOpenProject == false)
		{
			_currentAssetDatabase = new AssetDatabase();
			_currentAssetCatalog = new AssetCatalog([]);
			_assetInstanceRegistry.Clear();
			return AssetDatabaseRefreshResult.Empty;
		}

		var previousDatabase = CloneCurrentAssetDatabase();
		var refresh = _assetPipelineService.RefreshProjectIncrementalWithChanges(_projectRootPath!);
		var refreshedDatabase = refresh.Database;
		ApplyDatabase(refreshedDatabase);

		var changedNodeIds = CollectChangedNodeIds(previousDatabase, refreshedDatabase).ToHashSet();
		changedNodeIds.UnionWith(refresh.ReimportedNodeIds);
		var invalidatedNodeIds = _assetPipelineService.ExpandInvalidationClosure(_projectRootPath!, changedNodeIds);
		_assetInstanceRegistry.InvalidateAssets(invalidatedNodeIds);
		return new AssetDatabaseRefreshResult(invalidatedNodeIds);
	}

	public void ReloadAssetDatabaseFromIndex()
	{
		ClearUndoHistory();
		if (HasOpenProject == false)
		{
			_currentAssetDatabase = new AssetDatabase();
			_currentAssetCatalog = new AssetCatalog([]);
			_assetInstanceRegistry.Clear();
			return;
		}

		ApplyDatabase(_assetPipelineService.LoadDatabase(_projectRootPath!));
	}

	public void ReloadAssetMounts()
	{
		if (!HasOpenProject)
			return;
		var previous = _currentAssetCatalog.Assets.ToDictionary(asset => asset.Asset.Id);
		ApplyDatabase(_currentAssetDatabase);
		var changed = new HashSet<Guid>();
		foreach (var oldAsset in previous)
		{
			if (!_currentAssetCatalog.TryGetAsset(oldAsset.Key, out var current) ||
			    !MountedAssetEntriesEqual(oldAsset.Value, current))
				changed.Add(oldAsset.Key);
		}
		foreach (var current in _currentAssetCatalog.Assets)
			if (!previous.ContainsKey(current.Asset.Id)) changed.Add(current.Asset.Id);
		_assetInstanceRegistry.InvalidateAssets(ExpandCatalogInvalidationClosure(changed));
	}

	public AssetSourceImportStatus RefreshAssetSource(string relativeSourcePath)
	{
		return RefreshAssetSource(relativeSourcePath, Guid.Empty);
	}

	public AssetSourceImportStatus RefreshAssetSource(string relativeSourcePath, Guid preservedRuntimeAssetId)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		ArgumentException.ThrowIfNullOrWhiteSpace(relativeSourcePath);
		var normalizedRelativePath = relativeSourcePath.Replace(Path.DirectorySeparatorChar, '/');
		var previousNodeIds = _currentAssetDatabase.Assets
			.Where(asset => string.Equals(asset.RelativeSourcePath, normalizedRelativePath, StringComparison.OrdinalIgnoreCase))
			.Select(asset => asset.Id)
			.ToHashSet();

		var status = _assetPipelineService.ReimportSource(_projectRootPath!, normalizedRelativePath);
		var database = _assetPipelineService.LoadDatabase(_projectRootPath!);
		var currentNodeIds = database.Assets
			.Where(asset => string.Equals(asset.RelativeSourcePath, normalizedRelativePath, StringComparison.OrdinalIgnoreCase))
			.Select(asset => asset.Id)
			.ToHashSet();
		previousNodeIds.UnionWith(currentNodeIds);

		ApplyDatabase(database, preservedRuntimeAssetId);
		var invalidatedNodeIds = _assetPipelineService.ExpandInvalidationClosure(_projectRootPath!, previousNodeIds);
		if (preservedRuntimeAssetId != Guid.Empty)
		{
			invalidatedNodeIds = invalidatedNodeIds
				.Where(assetId => assetId != preservedRuntimeAssetId)
				.ToArray();
		}
		_assetInstanceRegistry.InvalidateAssets(invalidatedNodeIds);

		return status;
	}

	public void SaveAssetDatabase(AssetDatabase database)
	{
		ArgumentNullException.ThrowIfNull(database);
		ReloadAssetDatabaseFromIndex();
	}

	public AssetDatabase CloneCurrentAssetDatabase()
	{
		return new AssetDatabase
		{
			Assets = _currentAssetDatabase.Assets.Select(CloneEntry).ToList()
		};
	}

	public bool TryGetAsset(Guid assetId, out AssetDatabaseEntry asset)
	{
		if (_currentAssetCatalog.TryGetAsset(assetId, out var mounted))
		{
			asset = CloneEntry(mounted.Asset);
			return true;
		}
		asset = null!;
		return false;
	}

	public bool TryGetMountedAsset(Guid assetId, out MountedAsset asset) =>
		_currentAssetCatalog.TryGetAsset(assetId, out asset);

	public string GetAbsoluteAssetPath(Guid assetId, string relativePath) =>
		_currentAssetCatalog.GetAsset(assetId).Mount.GetAbsolutePath(relativePath);

	public bool IsAssetReadOnly(Guid assetId) =>
		_currentAssetCatalog.TryGetAsset(assetId, out var mounted) && mounted.Mount.IsReadOnly;

	public string GetAbsolutePath(string relativePath)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		if (string.IsNullOrWhiteSpace(relativePath))
		{
			throw new ArgumentException("Relative path cannot be null or empty.", nameof(relativePath));
		}

		var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
		return Path.GetFullPath(Path.Combine(_projectRootPath!, normalized));
	}

	public void DeleteAssetSource(string relativeSourcePath)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		var normalizedRelativePath = ProjectPathUtility.NormalizeRelativePath(relativeSourcePath);
		if (ProjectPathUtility.IsAssetsPathOrDescendant(normalizedRelativePath) == false)
		{
			throw new InvalidOperationException($"Path '{relativeSourcePath}' must be inside the Assets folder.");
		}

		var absoluteSourcePath = GetAbsolutePath(normalizedRelativePath);
		var absoluteMetaPath = absoluteSourcePath + ".meta";
		if (File.Exists(absoluteSourcePath) == false && File.Exists(absoluteMetaPath) == false)
		{
			throw new FileNotFoundException($"Asset source '{normalizedRelativePath}' was not found.");
		}

		if (File.Exists(absoluteSourcePath))
		{
			File.Delete(absoluteSourcePath);
		}

		if (File.Exists(absoluteMetaPath))
		{
			File.Delete(absoluteMetaPath);
		}

		if (GetCompanionFolderPath(absoluteSourcePath) is { } companionFolderPath &&
		    Directory.Exists(companionFolderPath))
		{
			Directory.Delete(companionFolderPath, recursive: true);
		}

		_assetPipelineService.RemoveDeletedSource(_projectRootPath!, normalizedRelativePath);
		ReloadAssetDatabaseFromIndex();
	}

	public void DeleteFolder(string relativeFolderPath)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		var normalizedRelativePath = ProjectPathUtility.NormalizeAssetsFolderPath(relativeFolderPath);
		if (string.Equals(normalizedRelativePath, AssetPipelinePaths.AssetsFolderName, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("Cannot delete the root Assets folder.");
		}

		var absoluteFolderPath = GetAbsolutePath(normalizedRelativePath);
		if (Directory.Exists(absoluteFolderPath) == false)
		{
			throw new DirectoryNotFoundException($"Folder '{normalizedRelativePath}' was not found.");
		}

		Directory.Delete(absoluteFolderPath, recursive: true);
		_assetPipelineService.RemoveDeletedSourcesUnderFolder(_projectRootPath!, normalizedRelativePath);
		ReloadAssetDatabaseFromIndex();
	}

	public string RenameAssetSource(string relativeSourcePath, string newName)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		var normalizedRelativePath = ProjectPathUtility.NormalizeRelativePath(relativeSourcePath);
		if (ProjectPathUtility.IsAssetsPathOrDescendant(normalizedRelativePath) == false)
		{
			throw new InvalidOperationException($"Path '{relativeSourcePath}' must be inside the Assets folder.");
		}

		var sourceName = Path.GetFileName(normalizedRelativePath);
		if (string.IsNullOrWhiteSpace(sourceName))
		{
			throw new InvalidOperationException($"Asset source '{normalizedRelativePath}' was not found.");
		}

		var absoluteSourcePath = GetAbsolutePath(normalizedRelativePath);
		if (File.Exists(absoluteSourcePath) == false)
		{
			throw new FileNotFoundException($"Asset source '{normalizedRelativePath}' was not found.");
		}

		var suffix = AssetSourceSuffix.Get(sourceName);
		var validatedName = ValidateNewFileSystemName(newName, "Asset name");
		var newSourceName = validatedName + suffix;
		var parentPath = ProjectPathUtility.GetFolderPath(normalizedRelativePath);
		var newRelativePath = ProjectPathUtility.NormalizeRelativePath($"{parentPath}/{newSourceName}");
		EnsureAssetsDescendantTarget(newRelativePath);

		if (string.Equals(normalizedRelativePath, newRelativePath, StringComparison.Ordinal))
		{
			return normalizedRelativePath;
		}

		var targetSourcePath = GetAbsolutePath(newRelativePath);
		MoveSourceFiles(absoluteSourcePath, targetSourcePath);

		_assetPipelineService.RemoveDeletedSource(_projectRootPath!, normalizedRelativePath);
		_assetPipelineService.ReimportSource(_projectRootPath!, newRelativePath);
		ReloadAssetDatabaseFromIndex();
		return newRelativePath;
	}

	public string RenameFolder(string relativeFolderPath, string newName)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		var normalizedRelativePath = ProjectPathUtility.NormalizeAssetsFolderPath(relativeFolderPath);
		if (string.Equals(normalizedRelativePath, AssetPipelinePaths.AssetsFolderName, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("Cannot rename the root Assets folder.");
		}

		var absoluteFolderPath = GetAbsolutePath(normalizedRelativePath);
		if (Directory.Exists(absoluteFolderPath) == false)
		{
			throw new DirectoryNotFoundException($"Folder '{normalizedRelativePath}' was not found.");
		}

		var validatedName = ValidateNewFileSystemName(newName, "Folder name");
		var parentPath = ProjectPathUtility.GetParentFolderPath(normalizedRelativePath);
		var newRelativePath = ProjectPathUtility.NormalizeRelativePath($"{parentPath}/{validatedName}");
		EnsureAssetsDescendantTarget(newRelativePath);

		if (string.Equals(normalizedRelativePath, newRelativePath, StringComparison.Ordinal))
		{
			return normalizedRelativePath;
		}

		var oldPrefix = normalizedRelativePath + "/";
		var movedSources = _currentAssetDatabase.Assets
			.Select(asset => asset.RelativeSourcePath)
			.Where(path => path.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Select(path => new
			{
				OldPath = path,
				NewPath = ProjectPathUtility.NormalizeRelativePath(newRelativePath + "/" + path[oldPrefix.Length..])
			})
			.ToList();

		MoveDirectoryNoOverwrite(absoluteFolderPath, GetAbsolutePath(newRelativePath));
		for (var i = 0; i < movedSources.Count; i++)
		{
			_assetPipelineService.RemoveDeletedSource(_projectRootPath!, movedSources[i].OldPath);
			_assetPipelineService.ReimportSource(_projectRootPath!, movedSources[i].NewPath);
		}

		ReloadAssetDatabaseFromIndex();
		return newRelativePath;
	}

	public string MoveAssetSourceToFolder(string relativeSourcePath, string targetFolderPath)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		var normalizedRelativePath = ProjectPathUtility.NormalizeRelativePath(relativeSourcePath);
		if (ProjectPathUtility.IsAssetsPathOrDescendant(normalizedRelativePath) == false)
		{
			throw new InvalidOperationException($"Path '{relativeSourcePath}' must be inside the Assets folder.");
		}

		var normalizedTargetFolderPath = ProjectPathUtility.NormalizeAssetsFolderPath(targetFolderPath);
		var absoluteTargetFolderPath = GetAbsolutePath(normalizedTargetFolderPath);
		if (Directory.Exists(absoluteTargetFolderPath) == false)
		{
			throw new DirectoryNotFoundException($"Folder '{normalizedTargetFolderPath}' was not found.");
		}

		var sourceName = Path.GetFileName(normalizedRelativePath);
		if (string.IsNullOrWhiteSpace(sourceName))
		{
			throw new InvalidOperationException($"Asset source '{normalizedRelativePath}' was not found.");
		}

		var currentFolderPath = ProjectPathUtility.GetFolderPath(normalizedRelativePath);
		if (string.Equals(currentFolderPath, normalizedTargetFolderPath, StringComparison.OrdinalIgnoreCase))
		{
			return normalizedRelativePath;
		}

		var absoluteSourcePath = GetAbsolutePath(normalizedRelativePath);
		if (File.Exists(absoluteSourcePath) == false)
		{
			throw new FileNotFoundException($"Asset source '{normalizedRelativePath}' was not found.");
		}

		var newRelativePath = ProjectPathUtility.NormalizeRelativePath($"{normalizedTargetFolderPath}/{sourceName}");
		EnsureAssetsDescendantTarget(newRelativePath);
		var targetSourcePath = GetAbsolutePath(newRelativePath);
		MoveSourceFiles(absoluteSourcePath, targetSourcePath);

		_assetPipelineService.RemoveDeletedSource(_projectRootPath!, normalizedRelativePath);
		_assetPipelineService.ReimportSource(_projectRootPath!, newRelativePath);
		ReloadAssetDatabaseFromIndex();
		return newRelativePath;
	}

	public string MoveFolderToFolder(string relativeFolderPath, string targetFolderPath)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		var normalizedRelativePath = ProjectPathUtility.NormalizeAssetsFolderPath(relativeFolderPath);
		if (string.Equals(normalizedRelativePath, AssetPipelinePaths.AssetsFolderName, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("Cannot move the root Assets folder.");
		}

		var normalizedTargetFolderPath = ProjectPathUtility.NormalizeAssetsFolderPath(targetFolderPath);
		if (ProjectPathUtility.IsSameOrDescendant(normalizedTargetFolderPath, normalizedRelativePath))
		{
			throw new InvalidOperationException("Cannot move a folder into itself or one of its descendants.");
		}

		var absoluteFolderPath = GetAbsolutePath(normalizedRelativePath);
		if (Directory.Exists(absoluteFolderPath) == false)
		{
			throw new DirectoryNotFoundException($"Folder '{normalizedRelativePath}' was not found.");
		}

		var absoluteTargetFolderPath = GetAbsolutePath(normalizedTargetFolderPath);
		if (Directory.Exists(absoluteTargetFolderPath) == false)
		{
			throw new DirectoryNotFoundException($"Folder '{normalizedTargetFolderPath}' was not found.");
		}

		var currentParentPath = ProjectPathUtility.GetParentFolderPath(normalizedRelativePath);
		if (string.Equals(currentParentPath, normalizedTargetFolderPath, StringComparison.OrdinalIgnoreCase))
		{
			return normalizedRelativePath;
		}

		var folderName = Path.GetFileName(normalizedRelativePath);
		var newRelativePath = ProjectPathUtility.NormalizeRelativePath($"{normalizedTargetFolderPath}/{folderName}");
		EnsureAssetsDescendantTarget(newRelativePath);

		var movedSources = CollectMovedSources(normalizedRelativePath, newRelativePath);
		MoveDirectoryNoOverwrite(absoluteFolderPath, GetAbsolutePath(newRelativePath));
		for (var i = 0; i < movedSources.Count; i++)
		{
			_assetPipelineService.RemoveDeletedSource(_projectRootPath!, movedSources[i].OldPath);
			_assetPipelineService.ReimportSource(_projectRootPath!, movedSources[i].NewPath);
		}

		ReloadAssetDatabaseFromIndex();
		return newRelativePath;
	}

	public string CreateFolder(string parentFolderPath, string folderName)
	{
		if (HasOpenProject == false)
		{
			throw new InvalidOperationException("No project is currently open.");
		}

		var normalizedParentPath = ProjectPathUtility.NormalizeAssetsFolderPath(parentFolderPath);
		var absoluteParentPath = GetAbsolutePath(normalizedParentPath);
		if (Directory.Exists(absoluteParentPath) == false)
		{
			throw new DirectoryNotFoundException($"Folder '{normalizedParentPath}' was not found.");
		}

		var validatedName = ValidateNewFileSystemName(folderName, "Folder name");
		var relativeFolderPath = ProjectPathUtility.NormalizeRelativePath($"{normalizedParentPath}/{validatedName}");
		EnsureAssetsDescendantTarget(relativeFolderPath);
		var absoluteFolderPath = GetAbsolutePath(relativeFolderPath);
		if (File.Exists(absoluteFolderPath))
		{
			throw new IOException($"File '{absoluteFolderPath}' already exists.");
		}

		if (Directory.Exists(absoluteFolderPath))
		{
			throw new IOException($"Folder '{absoluteFolderPath}' already exists.");
		}

		Directory.CreateDirectory(absoluteFolderPath);
		return relativeFolderPath;
	}

	private List<(string OldPath, string NewPath)> CollectMovedSources(string oldFolderPath, string newFolderPath)
	{
		var oldPrefix = oldFolderPath + "/";
		return _currentAssetDatabase.Assets
			.Select(asset => asset.RelativeSourcePath)
			.Where(path => path.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Select(path => (
				OldPath: path,
				NewPath: ProjectPathUtility.NormalizeRelativePath(newFolderPath + "/" + path[oldPrefix.Length..])))
			.ToList();
	}

	private static string ValidateNewFileSystemName(string newName, string label)
	{
		var trimmedName = newName.Trim();
		if (string.IsNullOrWhiteSpace(trimmedName))
		{
			throw new InvalidOperationException($"{label} cannot be empty.");
		}

		if (string.Equals(trimmedName, ".", StringComparison.Ordinal) ||
		    string.Equals(trimmedName, "..", StringComparison.Ordinal))
		{
			throw new InvalidOperationException($"{label} cannot be '.' or '..'.");
		}

		if (trimmedName.Contains('/') || trimmedName.Contains('\\'))
		{
			throw new InvalidOperationException($"{label} cannot contain path separators.");
		}

		if (PortableFileName.IsValid(trimmedName) == false)
		{
			throw new InvalidOperationException($"{label} contains invalid characters.");
		}

		return trimmedName;
	}

	private static void EnsureAssetsDescendantTarget(string relativePath)
	{
		if (ProjectPathUtility.IsAssetsPathOrDescendant(relativePath) == false)
		{
			throw new InvalidOperationException($"Path '{relativePath}' must be inside the Assets folder.");
		}
	}

	/// <summary>
	/// The folder that holds the rest of a source's data and is found by the source's file name, so it must move and be
	/// deleted with the source: a terrain's tile folder. Null for sources that are a single file.
	/// </summary>
	private static string? GetCompanionFolderPath(string absoluteSourcePath)
	{
		if (absoluteSourcePath.EndsWith(TerrainAsset.FileExtension, StringComparison.OrdinalIgnoreCase) == false)
		{
			return null;
		}

		return TerrainAssetSerializer.GetTilesDirectory(absoluteSourcePath);
	}

	/// <summary>
	/// Moves a source with its metadata and companion folder. Checks for metadata and folder conflicts before moving
	/// anything, so a conflict does not leave the source separated from its data.
	/// </summary>
	private static void MoveSourceFiles(string sourcePath, string targetPath)
	{
		var sourceMetaPath = AssetFileExtensions.GetMetaPath(sourcePath);
		var targetMetaPath = AssetFileExtensions.GetMetaPath(targetPath);
		if (File.Exists(targetMetaPath) &&
		    string.Equals(sourceMetaPath, targetMetaPath, StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new IOException($"Asset metadata '{targetMetaPath}' already exists.");
		}

		var sourceFolderPath = GetCompanionFolderPath(sourcePath);
		var targetFolderPath = GetCompanionFolderPath(targetPath);
		var movesFolder = sourceFolderPath is not null &&
		                  targetFolderPath is not null &&
		                  Directory.Exists(sourceFolderPath);
		if (targetFolderPath is not null &&
		    Path.Exists(targetFolderPath) &&
		    string.Equals(sourceFolderPath, targetFolderPath, StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new IOException($"Asset data folder '{targetFolderPath}' already exists.");
		}

		MoveFileNoOverwrite(sourcePath, targetPath);
		if (File.Exists(sourceMetaPath))
		{
			MoveFileNoOverwrite(sourceMetaPath, targetMetaPath);
		}

		if (movesFolder)
		{
			MoveDirectoryNoOverwrite(sourceFolderPath!, targetFolderPath!);
		}
	}

	private static void MoveFileNoOverwrite(string sourcePath, string targetPath)
	{
		var targetDirectory = Path.GetDirectoryName(targetPath);
		if (string.IsNullOrWhiteSpace(targetDirectory) == false)
		{
			Directory.CreateDirectory(targetDirectory);
		}

		if (File.Exists(targetPath) &&
		    string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new IOException($"File '{targetPath}' already exists.");
		}

		if (Directory.Exists(targetPath))
		{
			throw new IOException($"Folder '{targetPath}' already exists.");
		}

		if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase) &&
		    string.Equals(sourcePath, targetPath, StringComparison.Ordinal) == false)
		{
			var tempPath = CreateTemporarySiblingPath(sourcePath);
			File.Move(sourcePath, tempPath);
			File.Move(tempPath, targetPath);
			return;
		}

		File.Move(sourcePath, targetPath, overwrite: false);
	}

	private static void MoveDirectoryNoOverwrite(string sourcePath, string targetPath)
	{
		var targetParent = Path.GetDirectoryName(targetPath);
		if (string.IsNullOrWhiteSpace(targetParent) == false)
		{
			Directory.CreateDirectory(targetParent);
		}

		if (Directory.Exists(targetPath) &&
		    string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new IOException($"Folder '{targetPath}' already exists.");
		}

		if (File.Exists(targetPath))
		{
			throw new IOException($"File '{targetPath}' already exists.");
		}

		if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase) &&
		    string.Equals(sourcePath, targetPath, StringComparison.Ordinal) == false)
		{
			var tempPath = CreateTemporarySiblingPath(sourcePath);
			Directory.Move(sourcePath, tempPath);
			Directory.Move(tempPath, targetPath);
			return;
		}

		Directory.Move(sourcePath, targetPath);
	}

	private static string CreateTemporarySiblingPath(string path)
	{
		var directory = Path.GetDirectoryName(path) ?? string.Empty;
		var fileName = Path.GetFileName(path);
		string candidate;
		do
		{
			candidate = Path.Combine(directory, $".{fileName}.rename-{Guid.NewGuid():N}.tmp");
		} while (File.Exists(candidate) || Directory.Exists(candidate));

		return candidate;
	}

	private void ApplyDatabase(AssetDatabase database, Guid preservedRuntimeAssetId = default)
	{
		ArgumentNullException.ThrowIfNull(database);
		_currentAssetDatabase = database;
		var projectMount = new DirectoryAssetMount(
			"project", "Project", _projectRootPath!, false, CloneCurrentAssetDatabase(),
			_assetPipelineService.GetDependencies(_projectRootPath!));
		_currentAssetCatalog = new AssetCatalog([projectMount, .._engineAssetMountProvider.GetMounts()]);
		_assetDatabaseRevision++;
		if (preservedRuntimeAssetId == Guid.Empty)
			_assetInstanceRegistry.RefreshCatalog(_currentAssetCatalog);
		else
			_assetInstanceRegistry.RefreshCatalog(_currentAssetCatalog, preservedRuntimeAssetId);
	}

	private static IReadOnlyCollection<Guid> CollectChangedNodeIds(AssetDatabase previousDatabase, AssetDatabase refreshedDatabase)
	{
		ArgumentNullException.ThrowIfNull(previousDatabase);
		ArgumentNullException.ThrowIfNull(refreshedDatabase);

		var previousAssets = previousDatabase.Assets.ToDictionary(asset => asset.Id);
		var refreshedAssets = refreshedDatabase.Assets.ToDictionary(asset => asset.Id);
		var changedNodeIds = new HashSet<Guid>();

		foreach (var entry in previousAssets)
		{
			if (refreshedAssets.TryGetValue(entry.Key, out var refreshedAsset) == false ||
			    AssetEntriesEqual(entry.Value, refreshedAsset) == false)
			{
				changedNodeIds.Add(entry.Key);
			}
		}

		foreach (var entry in refreshedAssets)
		{
			if (previousAssets.ContainsKey(entry.Key) == false)
			{
				changedNodeIds.Add(entry.Key);
			}
		}

		return changedNodeIds.ToArray();
	}

	private IReadOnlyCollection<Guid> ExpandCatalogInvalidationClosure(IEnumerable<Guid> changedIds)
	{
		var result = changedIds.Where(id => id != Guid.Empty).ToHashSet();
		var reverse = _currentAssetCatalog.Mounts.SelectMany(mount => mount.Dependencies)
			.GroupBy(edge => edge.ToNodeId)
			.ToDictionary(group => group.Key, group => group.Select(edge => edge.FromNodeId).ToArray());
		var pending = new Queue<Guid>(result);
		while (pending.TryDequeue(out var changed))
			if (reverse.TryGetValue(changed, out var dependents))
				foreach (var dependent in dependents)
					if (result.Add(dependent)) pending.Enqueue(dependent);
		return result;
	}

	private static bool MountedAssetEntriesEqual(MountedAsset left, MountedAsset right) =>
		string.Equals(left.Mount.Id, right.Mount.Id, StringComparison.Ordinal) &&
		string.Equals(left.Mount.RootPath, right.Mount.RootPath, StringComparison.Ordinal) &&
		AssetEntriesEqual(left.Asset, right.Asset);

	private static bool AssetEntriesEqual(AssetDatabaseEntry left, AssetDatabaseEntry right)
	{
		return left.Id == right.Id &&
		       left.SourceId == right.SourceId &&
		       left.Type == right.Type &&
		       string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
		       string.Equals(left.NodeKey, right.NodeKey, StringComparison.Ordinal) &&
		       left.IsGenerated == right.IsGenerated &&
		       string.Equals(left.RelativeSourcePath, right.RelativeSourcePath, StringComparison.Ordinal) &&
		       string.Equals(left.RelativeAssetPath, right.RelativeAssetPath, StringComparison.Ordinal) &&
		       string.Equals(left.RelativeStatePath, right.RelativeStatePath, StringComparison.Ordinal) &&
		       string.Equals(left.RelativeMetaPath, right.RelativeMetaPath, StringComparison.Ordinal) &&
		       string.Equals(left.SummaryJson, right.SummaryJson, StringComparison.Ordinal) &&
		       ArtifactListsEqual(left.Artifacts, right.Artifacts);
	}

	private static bool ArtifactListsEqual(IReadOnlyList<AssetArtifactRecord> left, IReadOnlyList<AssetArtifactRecord> right)
	{
		if (ReferenceEquals(left, right))
		{
			return true;
		}

		if (left.Count != right.Count)
		{
			return false;
		}

		for (var i = 0; i < left.Count; i++)
		{
			if (ArtifactEqual(left[i], right[i]) == false)
			{
				return false;
			}
		}

		return true;
	}

	private static bool ArtifactEqual(AssetArtifactRecord left, AssetArtifactRecord right)
	{
		return left.NodeId == right.NodeId &&
		       string.Equals(left.ArtifactKey, right.ArtifactKey, StringComparison.Ordinal) &&
		       string.Equals(left.Kind, right.Kind, StringComparison.Ordinal) &&
		       string.Equals(left.Target, right.Target, StringComparison.Ordinal) &&
		       string.Equals(left.RelativePath, right.RelativePath, StringComparison.Ordinal) &&
		       string.Equals(left.ContentHash, right.ContentHash, StringComparison.Ordinal) &&
		       left.ByteSize == right.ByteSize &&
		       left.ChunkIndex == right.ChunkIndex &&
		       left.ChunkCount == right.ChunkCount &&
		       string.Equals(left.StreamGroup, right.StreamGroup, StringComparison.Ordinal) &&
		       string.Equals(left.MetadataJson, right.MetadataJson, StringComparison.Ordinal);
	}

	private static void ReleaseAssetDatabaseConnections()
	{
		SqliteConnection.ClearAllPools();
	}

	private static void ValidateManifest(string projectRootPath, EditorProjectManifest manifest)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		ArgumentNullException.ThrowIfNull(manifest);

		if (string.IsNullOrWhiteSpace(manifest.GameplayProjectRelativePath))
		{
			throw new InvalidOperationException("Project manifest is missing the gameplay project path.");
		}

		var normalizedRelativePath = ProjectPathUtility.NormalizeRelativePath(manifest.GameplayProjectRelativePath).Trim('/');
		if (Path.IsPathRooted(normalizedRelativePath))
		{
			throw new InvalidOperationException("Project manifest gameplay project path must be relative to the project root.");
		}

		var absoluteGameplayProjectPath = Path.GetFullPath(Path.Combine(projectRootPath, normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
		var fullProjectRoot = Path.GetFullPath(projectRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		var fullProjectRootWithSeparator = fullProjectRoot + Path.DirectorySeparatorChar;
		if (absoluteGameplayProjectPath.StartsWith(fullProjectRootWithSeparator, StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new InvalidOperationException("Project manifest gameplay project path must remain inside the project root.");
		}

		if (File.Exists(absoluteGameplayProjectPath) == false)
		{
			throw new FileNotFoundException(
				$"Gameplay project '{normalizedRelativePath}' referenced by the project manifest was not found.",
				absoluteGameplayProjectPath);
		}

		manifest.GameplayProjectRelativePath = normalizedRelativePath;
	}

	private static AssetDatabaseEntry CloneEntry(AssetDatabaseEntry asset)
	{
		return new AssetDatabaseEntry
		{
			Id = asset.Id,
			SourceId = asset.SourceId,
			Type = asset.Type,
			Name = asset.Name,
			NodeKey = asset.NodeKey,
			IsGenerated = asset.IsGenerated,
			RelativeSourcePath = asset.RelativeSourcePath,
			RelativeAssetPath = asset.RelativeAssetPath,
			RelativeStatePath = asset.RelativeStatePath,
			RelativeMetaPath = asset.RelativeMetaPath,
			SummaryJson = asset.SummaryJson,
			Artifacts = asset.Artifacts.Select(artifact => new AssetArtifactRecord
			{
				NodeId = artifact.NodeId,
				ArtifactKey = artifact.ArtifactKey,
				Kind = artifact.Kind,
				Target = artifact.Target,
				RelativePath = artifact.RelativePath,
				ContentHash = artifact.ContentHash,
				ByteSize = artifact.ByteSize,
				ChunkIndex = artifact.ChunkIndex,
				ChunkCount = artifact.ChunkCount,
				StreamGroup = artifact.StreamGroup,
				MetadataJson = artifact.MetadataJson
			}).ToList()
			};
		}

	private void ClearUndoHistory()
	{
		_serviceProvider?.GetService<IEditorUndoRedoService>()?.Clear();
	}
}
