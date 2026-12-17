using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor;

/// <summary>How a scene streams its cells, as its scene file stores it. See <see cref="SceneManifestDocument"/>.</summary>
internal readonly record struct SceneStreamingSettings(bool StreamCells, int CellStreamingRadius, float SpatialCellSizeMeters);

/// <summary>Reads and writes a scene's streaming settings without loading the scene.</summary>
internal sealed class SceneStreamingSettingsService
{
	private readonly IEditorProjectService _projectService;
	private readonly IEditorSceneWorkspace _sceneWorkspace;

	public SceneStreamingSettingsService(IEditorProjectService projectService, IEditorSceneWorkspace sceneWorkspace)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_sceneWorkspace = sceneWorkspace ?? throw new ArgumentNullException(nameof(sceneWorkspace));
	}

	public SceneStreamingSettings Load(AssetDatabaseEntry scene)
	{
		var file = EditorSceneAssetFile.Load(GetPath(scene));

		return new SceneStreamingSettings(file.StreamCells, file.CellStreamingRadius, file.SpatialCellSizeMeters);
	}

	/// <summary>When the scene's file last changed, to tell whether <see cref="Load"/> would return something else.</summary>
	public DateTime GetLastWriteTime(AssetDatabaseEntry scene)
	{
		return File.GetLastWriteTimeUtc(GetPath(scene));
	}

	/// <summary>
	/// Saves the settings to the scene's file, and to the scene itself when it is open, so that Play mode uses them and
	/// saving the scene keeps them.
	/// </summary>
	public void Save(AssetDatabaseEntry scene, SceneStreamingSettings settings)
	{
		if (_projectService.IsAssetReadOnly(scene.Id))
		{
			throw new InvalidOperationException($"Scene '{scene.Name}' belongs to a read-only mount.");
		}

		var path = GetPath(scene);
		var file = EditorSceneAssetFile.Load(path);
		file.StreamCells = settings.StreamCells;
		file.CellStreamingRadius = settings.CellStreamingRadius;
		file.SpatialCellSizeMeters = settings.SpatialCellSizeMeters;
		file.Save(path);

		var openScene = _sceneWorkspace.CurrentScene;
		if (openScene.AssetId == scene.Id)
		{
			openScene.StreamCells = settings.StreamCells;
			openScene.CellStreamingRadius = settings.CellStreamingRadius;
			openScene.SpatialCellSizeMeters = settings.SpatialCellSizeMeters;
		}

		_projectService.RefreshAssetSource(scene.RelativeSourcePath);
	}

	private string GetPath(AssetDatabaseEntry scene)
	{
		return _projectService.GetAbsoluteAssetPath(scene.Id, scene.RelativeSourcePath);
	}
}
