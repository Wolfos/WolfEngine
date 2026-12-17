using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.UI;

/// <summary>Backend-specific renderer that consumes producer-neutral UI frame data.</summary>
internal interface IUiDrawRenderer
{
	void EnsureResources(IGfxDevice device, UiFrameData frame);

	void Record(IGfxCommandList commandList, UiFrameData frame, IGfxTexture finalColorTarget, bool clearTarget,
		ColorRGBA? clearColor = null);
}

/// <summary>Editor-facing UI renderer service. ImGui is only one producer of the shared draw packets.</summary>
internal interface IImGuiRenderer : IUiDrawRenderer
{
}
