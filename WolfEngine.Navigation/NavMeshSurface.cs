using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>
/// The navmesh of a scene: how it is baked and the baked <see cref="NavMeshData"/>. A scene has one. Bake it in the
/// editor's Navigation window, which adds the surface when the scene has none. Agents, path queries, obstacles and
/// off-mesh links in the world use the first enabled surface that has a navmesh. See docs/navigation.md.
/// </summary>
public struct NavMeshSurface : IEntityComponent
{
	/// <summary>The baked navmesh.</summary>
	public AssetRef<NavMeshData> NavMesh;

	/// <summary>How the next bake builds the navmesh.</summary>
	public NavMeshBuildSettings Build;

	/// <summary>
	/// The cost of walking a metre of each area id, by id. Missing or non-positive entries cost 1. Paths prefer cheaper
	/// areas, so a cost of 3 on a swamp area makes a path walk up to three metres around it for each metre through it.
	/// </summary>
	public float[] AreaCosts;

	/// <summary>The most obstacles the world can carve into the navmesh at once.</summary>
	public int MaxObstacles;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Build = NavMeshBuildSettings.CreateDefault();
		AreaCosts = [];
		MaxObstacles = 1024;
	}

	public static NavMeshSurface CreateDefault()
	{
		var surface = new NavMeshSurface();
		surface.ApplyDefaultValues(null!, new Entity());

		return surface;
	}
}

/// <summary>Gives a collider's triangles a navmesh area other than <see cref="NavMeshAreas.Walkable"/> when baked.</summary>
public struct NavMeshArea : IEntityComponent
{
	/// <summary>The area id, 1 to 62 for game areas, or <see cref="NavMeshAreas.NotWalkable"/> to bake the collider as an obstacle only.</summary>
	public byte Area;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Area = 1;
	}
}
