using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>
/// A shortcut agents can take between two navmesh points that the navmesh itself does not join, such as a jump down a
/// ledge or a ladder; A* Pathfinding's <c>NodeLink2</c>. It starts at the entity and ends at <see cref="End"/>, or at
/// <see cref="EndOffset"/> from the entity when <see cref="End"/> is not set. Both ends must be within
/// <see cref="Radius"/> of the navmesh, and the end must lie in the start's navmesh tile or a neighbouring one.
/// Agents cross it at their own speed, and can't while a <see cref="NavMeshObstacle"/> stands in the way.
/// </summary>
public struct NavMeshOffMeshLink : IEntityComponent
{
	/// <summary>The entity whose position is the end of the link.</summary>
	public Entity End;

	/// <summary>The end relative to the link's entity, in world-space metres, used when <see cref="End"/> is not set.</summary>
	[Unit("m")]
	public Vector3 EndOffset;

	/// <summary>Whether agents can cross it both ways.</summary>
	public bool Bidirectional;

	/// <summary>How far, in metres, each end may be from the navmesh.</summary>
	[Unit("m")]
	public float Radius;

	/// <summary>The area id the link has, which sets its cost through <see cref="NavMeshSurface.AreaCosts"/>.</summary>
	public byte Area;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		EndOffset = new Vector3(0.0f, 0.0f, 2.0f);
		Bidirectional = true;
		Radius = 0.5f;
		Area = NavMeshAreas.Walkable;
	}

	public static NavMeshOffMeshLink CreateDefault()
	{
		var link = new NavMeshOffMeshLink();
		link.ApplyDefaultValues(null!, new Entity());

		return link;
	}
}
