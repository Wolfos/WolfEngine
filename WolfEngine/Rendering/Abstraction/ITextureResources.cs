namespace WolfEngine.Rendering.Abstraction;

internal interface ITextureResources
{
    IGfxTexture Texture { get; }
    DescriptorHandle ShaderResourceView { get; }
}
