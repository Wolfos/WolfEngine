using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Build;

/// <summary>The project a <see cref="GameBuilder"/> builds.</summary>
public sealed class GameBuildContext
{
	public required string ProjectRootPath { get; init; }
	public required string GameplayProjectPath { get; init; }
	public required AssetDatabase AssetDatabase { get; init; }
	public IAssetCatalog? AssetCatalog { get; init; }
}
