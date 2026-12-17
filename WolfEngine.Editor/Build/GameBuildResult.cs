namespace WolfEngine.Editor.Build;

/// <summary>The folder a <see cref="GameBuilder"/> wrote the game to, and how many assets it cooked into it.</summary>
public readonly record struct GameBuildResult(string OutputPath, int CookedAssetCount);
