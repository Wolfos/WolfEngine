using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// Marks an entity, such as the player or an active NPC, around which physics keeps collision that is not built for the
/// whole world at once. Today that is placed foliage: its static bodies exist only within <see cref="Radius"/> of an
/// observer, and are removed again as observers move away. See docs/foliage.md.
/// </summary>
/// <remarks>
/// Anything that moves through foliage and must collide with it needs an observer on itself or close by. Queries far
/// from every observer do not see foliage; use <see cref="FoliageCollision.GetShapesInRegion(World, System.Numerics.Vector3, System.Numerics.Vector3, List{FoliageCollisionShape})"/>
/// for offline work such as building a navmesh.
/// </remarks>
public struct PhysicsObserver : IEntityComponent
{
	public const float DefaultRadius = 48.0f;

	/// <summary>Distance in metres, measured horizontally from the entity, within which foliage gets collision.</summary>
	public float Radius;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Radius = DefaultRadius;
	}

	public static PhysicsObserver CreateDefault()
	{
		var observer = new PhysicsObserver();
		observer.ApplyDefaultValues(null!, new Entity());

		return observer;
	}
}
