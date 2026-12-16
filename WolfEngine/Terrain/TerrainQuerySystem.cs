using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Starts a new frame of terrain queries in every world, paused or not, so the first <see cref="ITerrainQueries"/>
/// query of each frame checks the world's terrains and the rest only sample. Without it, as in a test, every query
/// checks. See docs/terrain.md.
/// </summary>
internal sealed class TerrainQuerySystem : IUpdate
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

	public WorldTag GetTag()
	{
		return WorldTag.All;
	}
}
