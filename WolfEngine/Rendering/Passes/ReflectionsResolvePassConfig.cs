using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

/// <summary>API-agnostic parameters for <see cref="ReflectionsResolvePass"/>.</summary>
internal readonly struct ReflectionsResolvePassConfig
{
	public required IGfxPipeline Pipeline { get; init; }
	public required DescriptorHandle Depth { get; init; }
	public required DescriptorHandle Normal { get; init; }
	public required DescriptorHandle Material { get; init; }
	public required DescriptorHandle TraceRadiance { get; init; }
	public required DescriptorHandle RayData { get; init; }
	public required DescriptorHandle Output { get; init; }
	public required Int2 FullResolution { get; init; }
	public required Int2 TraceResolution { get; init; }
	public required float MaxRoughness { get; init; }

	/// <summary>How quickly rays launched off this pixel's tangent plane lose weight; the upsample sharpness.</summary>
	public required float Sharpness { get; init; }
	public required uint FrameIndex { get; init; }

	/// <summary>
	/// Writes the reflected distance in alpha for temporal accumulation, instead of the roughness fade deferred
	/// lighting reads.
	/// </summary>
	public required bool OutputHitDistance { get; init; }
}
