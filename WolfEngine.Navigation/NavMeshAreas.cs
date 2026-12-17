namespace WolfEngine.Navigation;

/// <summary>
/// Area ids a navmesh polygon can have. Ground is <see cref="Walkable"/>; ids 1 to 62 are free for the game, set on
/// colliders with <see cref="NavMeshArea"/> and weighted with <see cref="NavMeshSurface.AreaCosts"/>.
/// </summary>
public static class NavMeshAreas
{
	/// <summary>Not walkable: geometry with this area is an obstacle.</summary>
	public const byte NotWalkable = 0;

	/// <summary>Ordinary walkable ground.</summary>
	public const byte Walkable = 63;

	/// <summary>The number of area ids, and the length of an area cost table.</summary>
	public const int Count = 64;
}

/// <summary>Polygon flags agents and queries filter on.</summary>
[Flags]
internal enum NavMeshPolygonFlags
{
	None = 0,

	/// <summary>A polygon of the navmesh surface.</summary>
	Walk = 1,

	/// <summary>An off-mesh link.</summary>
	OffMeshLink = 2,

	All = Walk | OffMeshLink
}
