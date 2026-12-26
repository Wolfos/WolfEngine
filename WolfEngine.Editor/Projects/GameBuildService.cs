using WolfEngine.Editor.Build;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Editor.Projects;

public interface IGameBuildService
{
	/// <param name="target">The runtime identifier to build for, or null for this machine. See <see cref="GameBuildOptions.Target"/>.</param>
	GameBuildResult Build(string outputPath, bool debug = false, string? target = null);
}

internal sealed class GameBuildService : IGameBuildService
{
	private readonly IEditorProjectService _projectService;
	private readonly string? _engineRootPath;

	public GameBuildService(IEditorProjectService projectService, EngineShaderOptions engineOptions)
	{
		_projectService = projectService;
		_engineRootPath = EngineContentLocator.FindCheckout(engineOptions.EngineContentRoot);
	}

	public GameBuildResult Build(string outputPath, bool debug = false, string? target = null)
	{
		if (_projectService.HasOpenProject == false || string.IsNullOrWhiteSpace(_projectService.ProjectRootPath))
			throw new InvalidOperationException("Open a project before building a game.");
		if (string.IsNullOrWhiteSpace(_projectService.GameplayProjectPath))
			throw new InvalidOperationException("Gameplay project is not configured.");

		_projectService.ReloadAssetDatabase();
		return GameBuilder.Build(
			new GameBuildContext
			{
				ProjectRootPath = _projectService.ProjectRootPath,
				GameplayProjectPath = _projectService.GameplayProjectPath,
				AssetDatabase = _projectService.CloneCurrentAssetDatabase(),
				AssetCatalog = _projectService.CurrentAssetCatalog,
				EngineRootPath = _engineRootPath
			},
			new GameBuildOptions(outputPath, debug, target));
	}
}
