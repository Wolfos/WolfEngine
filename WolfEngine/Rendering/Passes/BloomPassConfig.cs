using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

internal readonly struct BloomPassConfig
{
	public required IGfxPipeline Pipeline { get; init; }
	public required DescriptorHandle SourceHandle { get; init; }
	public required DescriptorHandle SecondaryHandle { get; init; }
	public required DescriptorHandle OutputHandle { get; init; }

	/// <summary>The view's exposure texture for the prefilter; invalid for the other stages.</summary>
	public required DescriptorHandle ExposureHandle { get; init; }

	/// <summary>
	/// Whether the prefilter's threshold applies to the exposed image: with auto exposure, whose exposure changes,
	/// it must. A manual exposure is constant, so the threshold keeps applying to scene values.
	/// </summary>
	public required bool ThresholdOnExposedImage { get; init; }
	public required DescriptorHandle LinearSampler { get; init; }
	public required Int2 SourceSize { get; init; }
	public required Int2 SecondarySize { get; init; }
	public required Int2 OutputSize { get; init; }
	public required BloomConfig Settings { get; init; }
}
