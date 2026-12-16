using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

public enum PhysicsContactEventType
{
	Added,
	Persisted,
	Removed
}

/// <summary>Where a ray hit a collider.</summary>
/// <param name="Entity">The entity whose collider was hit. For a <see cref="CharacterController"/>, the character's entity.</param>
/// <param name="Point">The hit point in world space.</param>
/// <param name="Normal">The surface normal at the hit point, facing the ray.</param>
/// <param name="Fraction">How far along the cast the hit is, from 0 at the origin to 1 at the end of the cast.</param>
/// <param name="IsSensor">Whether the collider is a sensor.</param>
/// <param name="Layer">The collider's <see cref="CollisionFilter"/> layer.</param>
/// <param name="Distance">The distance from the origin to the hit point, in meters.</param>
/// <param name="SubShapeId">
/// Jolt's id of the part of the collider that was hit, such as one tile of a terrain, one triangle of a mesh or one
/// shape of a compound such as a placed-foliage cell. Compare it only with ids from the same body.
/// </param>
public readonly record struct PhysicsRaycastHit(
	Entity Entity,
	Vector3 Point,
	Vector3 Normal,
	float Fraction,
	bool IsSensor,
	uint Layer,
	float Distance,
	uint SubShapeId);

/// <summary>Where a swept shape first touched a collider.</summary>
/// <param name="Entity">The entity whose collider was hit. For a <see cref="CharacterController"/>, the character's entity.</param>
/// <param name="Point">The contact point on the collider, in world space.</param>
/// <param name="Normal">The collider's surface normal at the contact, facing the cast shape.</param>
/// <param name="Fraction">How far along the cast the shape got before touching, from 0 to 1. A shape that overlaps the collider where the cast starts hits at 0.</param>
/// <param name="PenetrationDepth">How deep the shapes overlap at the hit; above 0 only for a shape that started overlapping.</param>
/// <param name="IsSensor">Whether the collider is a sensor.</param>
/// <param name="Layer">The collider's <see cref="CollisionFilter"/> layer.</param>
/// <param name="Distance">How far the shape travelled before touching, in meters.</param>
/// <param name="SubShapeId">
/// Jolt's id of the part of the collider that was hit, such as one tile of a terrain, one triangle of a mesh or one
/// shape of a compound such as a placed-foliage cell. Compare it only with ids from the same body.
/// </param>
public readonly record struct PhysicsShapeCastHit(
	Entity Entity,
	Vector3 Point,
	Vector3 Normal,
	float Fraction,
	float PenetrationDepth,
	bool IsSensor,
	uint Layer,
	float Distance,
	uint SubShapeId);

/// <summary>A collider that overlaps a query shape.</summary>
/// <param name="Entity">The entity whose collider overlaps. For a <see cref="CharacterController"/>, the character's entity.</param>
/// <param name="Point">The deepest point of the overlap on the collider, in world space.</param>
/// <param name="Normal">The collider's surface normal at that point, facing the query shape.</param>
/// <param name="PenetrationDepth">How deep the shapes overlap, in meters.</param>
/// <param name="IsSensor">Whether the collider is a sensor.</param>
/// <param name="Layer">The collider's <see cref="CollisionFilter"/> layer.</param>
/// <param name="SubShapeId">
/// Jolt's id of the part of the collider that was hit, such as one tile of a terrain, one triangle of a mesh or one
/// shape of a compound such as a placed-foliage cell. Compare it only with ids from the same body.
/// </param>
public readonly record struct PhysicsOverlapHit(
	Entity Entity,
	Vector3 Point,
	Vector3 Normal,
	float PenetrationDepth,
	bool IsSensor,
	uint Layer,
	uint SubShapeId);

internal readonly record struct TerrainSurfaceSample(
	Entity Entity,
	Vector3 Point,
	Vector3 Normal);

public readonly record struct PhysicsContactEvent(
	PhysicsContactEventType EventType,
	Entity EntityA,
	Entity EntityB,
	Vector3 Normal,
	Vector3 PointOnA,
	Vector3 PointOnB,
	float PenetrationDepth,
	bool IsSensor);
