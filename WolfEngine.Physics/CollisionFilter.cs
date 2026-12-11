using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// Which <see cref="PhysicsLayer"/> an entity's colliders, character or vehicle are on, and which layers they collide
/// with. Two bodies collide only when each one's <see cref="CollidesWith"/> holds the other's layer. Queries take a
/// layer mask of their own and ignore this filter's <see cref="CollidesWith"/>. Without the component an entity is on
/// <see cref="PhysicsLayer.Default"/> and collides with everything.
/// </summary>
public struct CollisionFilter : IEntityComponent
{
	public const uint DefaultLayer = 0;
	public const uint DefaultLayerMask = uint.MaxValue;
	public const uint MaxLayer = 31;

	[PhysicsLayer]
	public uint Layer;

	[PhysicsLayerMask]
	public uint CollidesWith;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Layer = DefaultLayer;
		CollidesWith = DefaultLayerMask;
	}

	public static CollisionFilter CreateDefault()
	{
		var filter = new CollisionFilter();
		filter.ApplyDefaultValues(null!, new Entity());
		return filter;
	}

	/// <summary>A filter putting the entity on <paramref name="layer"/>, colliding with <paramref name="collidesWith"/>.</summary>
	public static CollisionFilter On(PhysicsLayer layer, PhysicsLayerMask collidesWith)
	{
		return new CollisionFilter
		{
			Layer = layer.Value,
			CollidesWith = collidesWith.Value
		};
	}
}
