using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

/// <summary>API-agnostic parameters for <see cref="ReflectionsTemporalPass"/>.</summary>
internal readonly struct ReflectionsTemporalPassConfig
{
	public required IGfxPipeline Pipeline { get; init; }
	public required DescriptorHandle Depth { get; init; }
	public required DescriptorHandle Normal { get; init; }
	public required DescriptorHandle Material { get; init; }
	public required DescriptorHandle Velocity { get; init; }
	public required DescriptorHandle Resolved { get; init; }
	public required DescriptorHandle ColorHistoryRead { get; init; }
	public required DescriptorHandle MomentsHistoryRead { get; init; }
	public required DescriptorHandle GuideHistoryRead { get; init; }
	public required DescriptorHandle Output { get; init; }
	public required DescriptorHandle ColorHistoryWrite { get; init; }
	public required DescriptorHandle MomentsHistoryWrite { get; init; }
	public required DescriptorHandle GuideHistoryWrite { get; init; }
	public required Int2 FullResolution { get; init; }
	public required float MaxRoughness { get; init; }

	/// <summary>False on the first frame, after a resize or a camera cut: every pixel starts over.</summary>
	public required bool HistoryValid { get; init; }
}
