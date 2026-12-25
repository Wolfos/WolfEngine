using WolfEngine.Mathematics;

namespace WolfEngine.Rendering;

/// <summary>
/// One view's targets for traced transparent reflections this frame. The reflection prepass writes the nearest surface
/// of a material with traced reflections in each pixel: its depth, shading normal, and instance id with roughness. The
/// reflection pass traces from them into <see cref="Radiance"/>, which the transparent pass reads. Inactive when the view
/// does not trace reflections. See docs/transparent-reflections.md.
/// </summary>
internal sealed class TransparentReflectionTargets
{
	public bool Active { get; private set; }
	public RenderGraphResourceHandle Depth { get; private set; }
	public RenderGraphResourceHandle Normal { get; private set; }
	public RenderGraphResourceHandle Material { get; private set; }
	public RenderGraphResourceHandle Radiance { get; private set; }

	public void Deactivate()
	{
		Active = false;
		Depth = default;
		Normal = default;
		Material = default;
		Radiance = default;
	}

	/// <param name="size">The scene's size, which the prepass targets match.</param>
	/// <param name="radianceSize">
	/// The size reflections are traced at, from the ray traced reflection resolution. Transparent surfaces are mostly
	/// flat, so they read it with plain bilinear filtering rather than the opaque trace's depth-aware upsample.
	/// </param>
	public void Create(RenderGraphResourceRegistry resources, Int2 size, Int2 radianceSize)
	{
		ArgumentNullException.ThrowIfNull(resources);

		var width = Math.Max(1, size.X);
		var height = Math.Max(1, size.Y);
		Depth = resources.CreateTransientTexture(new TextureDescriptor(
			width,
			height,
			TextureFormat.D32Float,
			TextureUsage.DepthStencil | TextureUsage.ShaderResource,
			depthClear: SceneDepth.Far));
		Normal = resources.CreateTransientTexture(new TextureDescriptor(
			width,
			height,
			TextureFormat.Rgba16Float,
			TextureUsage.RenderTarget | TextureUsage.ShaderResource,
			new ColorRGBA(0.5f, 1.0f, 0.5f, 0.0f)));
		Material = resources.CreateTransientTexture(new TextureDescriptor(
			width,
			height,
			TextureFormat.Rg32Float,
			TextureUsage.RenderTarget | TextureUsage.ShaderResource,
			new ColorRGBA(0.0f, 1.0f, 0.0f, 0.0f)));
		Radiance = resources.CreateTransientTexture(new TextureDescriptor(
			Math.Max(1, radianceSize.X),
			Math.Max(1, radianceSize.Y),
			TextureFormat.Rgba16Float,
			TextureUsage.ShaderResource | TextureUsage.UnorderedAccess,
			new ColorRGBA(0.0f, 0.0f, 0.0f, 0.0f)));
		Active = true;
	}
}
