using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

/// <summary>API-agnostic parameters for one level of <see cref="ReflectionsFilterPass"/>.</summary>
internal readonly struct ReflectionsFilterPassConfig
{
	public required IGfxPipeline Pipeline { get; init; }
	public required DescriptorHandle Depth { get; init; }
	public required DescriptorHandle Normal { get; init; }
	public required DescriptorHandle Material { get; init; }

	/// <summary>The resolve's output, whose alpha holds each pixel's reflected distance for its lobe footprint.</summary>
	public required DescriptorHandle Resolved { get; init; }
	public required DescriptorHandle Source { get; init; }
	public required DescriptorHandle Output { get; init; }
	public required Int2 FullResolution { get; init; }

	/// <summary>Pixels between kernel taps: 1, 2, 4 and so on, one level per dispatch.</summary>
	public required int StepSize { get; init; }

	/// <summary>The last level writes the roughness fade deferred lighting reads in alpha instead of variance.</summary>
	public required bool FinalLevel { get; init; }
	public required float MaxRoughness { get; init; }

	/// <summary>Screen pixels one world unit covers one unit in front of the camera: half the height times P11.</summary>
	public required float PixelsPerUnitAtUnitDistance { get; init; }
}
