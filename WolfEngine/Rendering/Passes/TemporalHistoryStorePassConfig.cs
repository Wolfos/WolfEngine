using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

internal readonly struct TemporalHistoryStorePassConfig
{
	public required IGfxPipeline Pipeline { get; init; }
	public required DescriptorHandle SourceColorHandle { get; init; }
	public required DescriptorHandle SourceDepthHandle { get; init; }
	public required DescriptorHandle HistoryColorHandle { get; init; }
	public required DescriptorHandle HistoryDepthHandle { get; init; }
	public required Int2 RenderSize { get; init; }
	public required float ProjectionZBias { get; init; }
	public required float ProjectionZScale { get; init; }
}
