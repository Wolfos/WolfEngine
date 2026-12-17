using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

public interface IDataAssetCreator
{
	EditorAssetCreationResult CreateDataAsset(Type dataAssetType, string targetRelativeFolderPath);
	EditorAssetCreationResult CreateDataAsset(Type dataAssetType, string targetRelativeFolderPath, string baseName);

	/// <summary>Creates a data asset with the given content instead of the type's defaults, under the next free name.</summary>
	EditorAssetCreationResult CreateDataAsset(Type dataAssetType, string targetRelativeFolderPath, string baseName, IDataAsset content);
	EditorAssetCreationResult RestoreDataAsset(Type dataAssetType, string relativeAssetPath, AssetSourceMetaFile metadata);

	/// <summary>
	/// Writes <paramref name="content"/> as the data asset at <paramref name="relativeAssetPath"/> with
	/// <paramref name="metadata"/>, replacing one already there. An importer uses it to keep an asset's ids when it writes
	/// the asset again.
	/// </summary>
	EditorAssetCreationResult ReplaceDataAsset(Type dataAssetType, string relativeAssetPath, IDataAsset content, AssetSourceMetaFile metadata);
}

internal sealed class DataAssetCreator : IDataAssetCreator
{
	private readonly IEditorProjectService _projectService;
	private readonly IDataAssetStore _dataAssetStore;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IProjectAssetPipelineService _assetPipelineService;

	public DataAssetCreator(
		IEditorProjectService projectService,
		IDataAssetStore dataAssetStore,
		IAssetMetadataStore metadataStore,
		IProjectAssetPipelineService assetPipelineService)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_dataAssetStore = dataAssetStore ?? throw new ArgumentNullException(nameof(dataAssetStore));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_assetPipelineService = assetPipelineService ?? throw new ArgumentNullException(nameof(assetPipelineService));
	}

	public EditorAssetCreationResult CreateDataAsset(Type dataAssetType, string targetRelativeFolderPath)
	{
		ArgumentNullException.ThrowIfNull(dataAssetType);
		return CreateDataAsset(dataAssetType, targetRelativeFolderPath, $"New {dataAssetType.Name}");
	}

	public EditorAssetCreationResult CreateDataAsset(Type dataAssetType, string targetRelativeFolderPath, string baseName)
	{
		return CreateDataAsset(dataAssetType, targetRelativeFolderPath, baseName, content: null);
	}

	public EditorAssetCreationResult CreateDataAsset(
		Type dataAssetType,
		string targetRelativeFolderPath,
		string baseName,
		IDataAsset? content)
	{
		if (_projectService.HasOpenProject == false)
		{
			return EditorAssetCreationResult.Failed("Open or create a project before creating data assets.");
		}

		ArgumentNullException.ThrowIfNull(dataAssetType);
		var targetFolderPath = NormalizeTargetFolderPath(targetRelativeFolderPath);
		var assetName = GetNextDataAssetName(baseName, targetFolderPath);
		var relativeAssetPath = $"{targetFolderPath}/{assetName}{DataAssetFile.FileExtension}";
		var metadata = new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = AssetImporterIds.DataAsset,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = Guid.NewGuid(),
					Type = AssetType.DataAsset,
					Name = assetName
				}
			]
		};

		return WriteDataAsset(dataAssetType, relativeAssetPath, metadata, content, replace: false);
	}

	public EditorAssetCreationResult RestoreDataAsset(Type dataAssetType, string relativeAssetPath, AssetSourceMetaFile metadata)
	{
		return WriteDataAsset(dataAssetType, relativeAssetPath, metadata, content: null, replace: false);
	}

	public EditorAssetCreationResult ReplaceDataAsset(Type dataAssetType, string relativeAssetPath, IDataAsset content, AssetSourceMetaFile metadata)
	{
		ArgumentNullException.ThrowIfNull(content);
		ArgumentNullException.ThrowIfNull(metadata);

		if (_projectService.HasOpenProject == false)
		{
			return EditorAssetCreationResult.Failed("Open or create a project before creating data assets.");
		}

		return WriteDataAsset(dataAssetType, relativeAssetPath, metadata, content, replace: true);
	}

	private EditorAssetCreationResult WriteDataAsset(
		Type dataAssetType,
		string relativeAssetPath,
		AssetSourceMetaFile metadata,
		IDataAsset? content,
		bool replace)
	{
		if (content is not null && dataAssetType.IsInstanceOfType(content) == false)
		{
			throw new ArgumentException($"The content is not a {dataAssetType.Name}.", nameof(content));
		}

		var absoluteAssetPath = _projectService.GetAbsolutePath(relativeAssetPath);
		var absoluteMetaPath = AssetFileExtensions.GetMetaPath(absoluteAssetPath);
		if (replace == false && (File.Exists(absoluteAssetPath) || File.Exists(absoluteMetaPath)))
		{
			return EditorAssetCreationResult.Failed($"An asset or its metadata already exists at '{relativeAssetPath}'.");
		}

		try
		{
			var asset = content ?? _dataAssetStore.CreateDefault(dataAssetType);
			Directory.CreateDirectory(Path.GetDirectoryName(absoluteAssetPath)!);
			_dataAssetStore.SaveAsset(absoluteAssetPath, dataAssetType, asset);
			_metadataStore.Save(absoluteMetaPath, metadata);
			_projectService.RefreshAssetSource(relativeAssetPath);
			if (_assetPipelineService.TryGetPrimaryNodeIdForRelativeSourcePath(_projectService.ProjectRootPath!, relativeAssetPath, out var nodeId))
			{
				return EditorAssetCreationResult.Succeeded(nodeId);
			}

			throw new InvalidOperationException("The asset pipeline did not produce a node.");
		}
		catch (Exception ex)
		{
			if (replace == false && (File.Exists(absoluteAssetPath) || File.Exists(absoluteMetaPath)))
			{
				_projectService.DeleteAssetSource(relativeAssetPath);
			}

			return EditorAssetCreationResult.Failed($"Failed to create data asset: {ex.Message}");
		}
	}

	private string GetNextDataAssetName(string baseName, string targetFolderPath)
	{
		var index = 0;
		while (true)
		{
			var candidateName = index == 0 ? baseName : $"{baseName} {index}";
			var relativeAssetPath = $"{targetFolderPath}/{candidateName}{DataAssetFile.FileExtension}";
			var absoluteAssetPath = _projectService.GetAbsolutePath(relativeAssetPath);
			if (File.Exists(absoluteAssetPath) == false &&
			    File.Exists(AssetFileExtensions.GetMetaPath(absoluteAssetPath)) == false)
			{
				return candidateName;
			}

			index++;
		}
	}

	private static string NormalizeTargetFolderPath(string targetRelativeFolderPath)
	{
		return ProjectPathUtility.NormalizeAssetsFolderPath(targetRelativeFolderPath);
	}
}
