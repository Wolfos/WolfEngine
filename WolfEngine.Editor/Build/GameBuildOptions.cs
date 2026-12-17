namespace WolfEngine.Editor.Build;

/// <param name="Target">
/// The runtime identifier to build for, or null for the machine building. Besides the host's own, a Mac can build
/// <c>ios-arm64</c>: the cooked content an iOS app bundles, without a desktop executable.
/// </param>
public readonly record struct GameBuildOptions(string OutputPath, bool Debug = false, string? Target = null);
