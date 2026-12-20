using WolfEngine.ECS;

namespace WolfEngine.Rendering;

/// <summary>
/// Has the GPU memory of a removed world's textures freed soon after, rather than at the next full collection.
/// </summary>
/// <remarks>
/// A texture's GPU memory is freed once the garbage collector finds the texture unreachable, and full collections
/// can be far apart while there is plenty of RAM. A Play-mode world brings its own copies of its terrain's textures,
/// which can be hundreds of megabytes, so a few stopped Play sessions could otherwise fill video memory.
/// </remarks>
internal sealed class RemovedWorldTextureCollection(RenderGraph renderGraph) : IWorldRemovedListener
{
	public void OnWorldRemoved(World world) => renderGraph.CollectAfterWorldRemoved();
}
