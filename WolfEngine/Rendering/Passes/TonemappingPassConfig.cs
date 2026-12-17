using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

internal readonly struct TonemappingPassConfig
{
	public required IGfxPipeline Pipeline { get; init; }
	public required DescriptorHandle InputHandle { get; init; }

	/// <summary>The view's 1x1 exposure texture; the linear multiplier is in x.</summary>
	public required DescriptorHandle ExposureHandle { get; init; }
	public required DescriptorHandle OutputHandle { get; init; }
	public required DescriptorHandle LinearSampler { get; init; }
	public required Int2 RenderSize { get; init; }
	public required TonemappingConfig Settings { get; init; }

	/// <summary>Volume SRV of the grading LUT, or invalid when grading is inactive this frame.</summary>
	public required DescriptorHandle LookupTableHandle { get; init; }

	/// <summary>Zero whenever <see cref="LookupTableHandle"/> is invalid.</summary>
	public required float LookupTableContribution { get; init; }
	public required int LookupTableSize { get; init; }
	public required Vector3 LookupTableDomainMin { get; init; }
	public required Vector3 LookupTableDomainMax { get; init; }
}
