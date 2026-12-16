namespace WolfEngine.Rendering.Abstraction;

internal interface IMaterialResources
{
	IGfxPipeline Pipeline { get; }
	DescriptorHandle AlbedoTexture { get; }
	DescriptorHandle OrmTexture { get; }
	DescriptorHandle NormalTexture { get; }
	DescriptorHandle EmissiveTexture { get; }
	DescriptorHandle Sampler { get; }
}
