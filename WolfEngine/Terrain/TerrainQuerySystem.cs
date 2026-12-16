using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Starts a new frame of terrain queries in every world, paused or not, so the first <see cref="ITerrainQueries"/>
/// query of each frame checks the world's terrains and the rest only sample. Without it, as in a test, every query
/// checks. When a world is removed it releases the world's terrain runtimes, which queries, physics and the renderer
/// share, so they are released whether or not physics runs. See docs/terrain.md.
/// </summary>
internal sealed class TerrainQuerySystem : IUpdate, IWorldRemovedListener
{
	private readonly TerrainQueries _queries;

	public TerrainQuerySystem(TerrainQueries queries)
	{
		_queries = queries ?? throw new ArgumentNullException(nameof(queries));
	}

	public void Update(float deltaTime, World world)
	{
		_queries.Advance(world);
	}

	public void OnWorldRemoved(World world)
	{
		_queries.RemoveWorld(world);
		TerrainRuntimeRegistry.RemoveWorld(world);
	}

	public WorldTag GetTag()
	{
		return WorldTag.All;
	}
}
