namespace WolfEngine.Rendering;

/// <summary>
/// Backend-specific resource factory used by the render graph to realise abstract textures.
/// </summary>
internal interface IRenderGraphBackend
{
	IRenderGraphTexture CreateTexture(in TextureDescriptor descriptor);
}

/// <summary>
/// Represents a concrete GPU texture created by the render graph backend.
/// </summary>
internal interface IRenderGraphTexture : IDisposable
{
	TextureDescriptor Descriptor { get; }
}
