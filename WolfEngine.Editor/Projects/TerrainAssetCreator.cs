using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

public interface ITerrainAssetCreator
{
	EditorAssetCreationResult CreateTerrainAsset(string targetRelativeFolderPath);

	/// <summary>Writes <paramref name="content"/> as a new terrain asset under the next free name based on its own.</summary>
	EditorAssetCreationResult CreateTerrainAsset(string targetRelativeFolderPath, TerrainAsset content);

	/// <summary>
	/// Writes <paramref name="content"/> as the terrain asset at <paramref name="relativeAssetPath"/> with
	/// <paramref name="metadata"/>, replacing one already there. An importer uses it to keep a terrain's ids when it
	/// writes the terrain again.
	/// </summary>
	EditorAssetCreationResult ReplaceTerrainAsset(string relativeAssetPath, TerrainAsset content, AssetSourceMetaFile metadata);
}

internal sealed class TerrainAssetCreator : ITerrainAssetCreator
{
	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IProjectAssetPipelineService _assetPipelineService;

	public TerrainAssetCreator(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		IProjectAssetPipelineService assetPipelineService)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_assetPipelineService = assetPipelineService ?? throw new ArgumentNullException(nameof(assetPipelineService));
	}

	public EditorAssetCreationResult CreateTerrainAsset(string targetRelativeFolderPath)
	{
		return CreateTerrainAsset(targetRelativeFolderPath, content: null);
	}

	public EditorAssetCreationResult CreateTerrainAsset(string targetRelativeFolderPath, TerrainAsset? content)
	{
		if (_projectService.HasOpenProject == false)
		{
			return EditorAssetCreationResult.Failed("Open or create a project before creating terrain assets.");
		}

		var targetFolder = ProjectPathUtility.NormalizeAssetsFolderPath(targetRelativeFolderPath);
		var absoluteFolder = _projectService.GetAbsolutePath(targetFolder);
		Directory.CreateDirectory(absoluteFolder);
		var assetName = GetNextAssetName(absoluteFolder, content?.Name ?? "New Terrain");
		var relativeAssetPath = $"{targetFolder}/{assetName}{TerrainAsset.FileExtension}";
		var metadata = new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = AssetImporterIds.Terrain,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = Guid.NewGuid(),
					Type = AssetType.Terrain,
					Name = assetName
				}
			]
		};

		return WriteTerrainAsset(relativeAssetPath, content ?? TerrainAsset.CreateDefault(assetName), metadata);
	}

	public EditorAssetCreationResult ReplaceTerrainAsset(string relativeAssetPath, TerrainAsset content, AssetSourceMetaFile metadata)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(relativeAssetPath);
		ArgumentNullException.ThrowIfNull(content);
		ArgumentNullException.ThrowIfNull(metadata);

		if (_projectService.HasOpenProject == false)
		{
			return EditorAssetCreationResult.Failed("Open or create a project before creating terrain assets.");
		}

		Directory.CreateDirectory(Path.GetDirectoryName(_projectService.GetAbsolutePath(relativeAssetPath))!);

		return WriteTerrainAsset(relativeAssetPath, content, metadata);
	}

	private EditorAssetCreationResult WriteTerrainAsset(string relativeAssetPath, TerrainAsset content, AssetSourceMetaFile metadata)
	{
		try
		{
			TerrainAssetSerializer.Write(_projectService.GetAbsolutePath(relativeAssetPath), content);
			_metadataStore.Save(_projectService.GetAbsolutePath(relativeAssetPath + ".meta"), metadata);
			_projectService.RefreshAssetSource(relativeAssetPath);

			return _assetPipelineService.TryGetPrimaryNodeIdForRelativeSourcePath(_projectService.ProjectRootPath!, relativeAssetPath, out var assetId)
				? EditorAssetCreationResult.Succeeded(assetId)
				: EditorAssetCreationResult.Failed("Terrain asset was created but could not be found in the asset database.");
		}
		catch (Exception ex)
		{
			return EditorAssetCreationResult.Failed($"Failed to create terrain asset: {ex.Message}");
		}
	}

	private static string GetNextAssetName(string absoluteFolder, string baseName)
	{
		var candidate = baseName;
		var index = 1;
		while (File.Exists(Path.Combine(absoluteFolder, candidate + TerrainAsset.FileExtension)))
		{
			index++;
			candidate = $"{baseName} {index}";
		}

		return candidate;
	}
}
