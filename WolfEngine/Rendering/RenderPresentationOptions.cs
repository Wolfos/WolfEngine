namespace WolfEngine.Rendering;

internal enum RenderOutputMode
{
	EditorViewport,
	FullWindow
}

internal sealed class RenderPresentationOptions
{
	public RenderOutputMode OutputMode { get; init; } = RenderOutputMode.EditorViewport;
}
