using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Does the work a newly loaded world would otherwise do on the first frame that updates and draws it, on the thread
/// that loaded it. Call it before the world is handed to the thread that runs frames, while no other thread uses it.
/// </summary>
/// <remarks>
/// On that first frame a large scene computed every world transform, decoded every terrain tile and rasterised its
/// rivers and lakes, which held up the editor thread for seconds.
/// </remarks>
internal static class LoadedWorldPreparation
{
	public static void Prepare(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		// Transforms first: the water map is built from them. Their change marks stay until the renderer takes them.
		new TransformSystem().PreRender(0.0f, world);
		TerrainRuntimeRegistry.PrepareWorld(world);
		_ = WaterQuery.GetBodyMap(world, out _);
	}
}
