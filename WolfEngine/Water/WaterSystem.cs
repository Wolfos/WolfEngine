using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Advances each world's water clock by the frame's game time, so the ocean's waves move and
/// <see cref="IWaterQueries"/> answers for the waves as drawn, and has the next query pick up water bodies changed
/// since the last frame. A paused Game world is not updated, so its waves stand still. See docs/water.md.
/// </summary>
internal sealed class WaterSystem : IUpdate
{
	private readonly WorldTag _tag;

	/// <param name="tag">The worlds whose water moves, such as Authoring in the editor and Game in Play mode.</param>
	public WaterSystem(WorldTag tag = WorldTag.Authoring | WorldTag.Game)
	{
		_tag = tag;
	}

	public void Update(float deltaTime, World world)
	{
		WaterQuery.Advance(world, deltaTime);
	}

	public WorldTag GetTag()
	{
		return _tag;
	}
}
