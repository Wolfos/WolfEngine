using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Editor.Build;

/// <summary>What a build produces for one runtime identifier.</summary>
internal readonly record struct GameBuildTarget(
	string Rid,
	GraphicsBackendKind Backend,
	string TextureTarget,
	bool PublishesDesktopRuntime);
