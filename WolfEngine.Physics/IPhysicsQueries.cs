using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Mathematics;

namespace WolfEngine.Physics;

/// <summary>
/// Ray casts, shape casts and overlaps against the colliders, characters and placed foliage of a world.
/// </summary>
/// <remarks>
/// <para>
/// The engine registers an implementation for gameplay: take this interface as a constructor parameter of a system or
/// service. A game can replace it by registering its own in <c>IGameplayModule.ConfigureServices</c>. Every query takes
/// the <see cref="World"/> it runs against, so one instance serves every scene of a play session.
/// </para>
/// <para>
/// Every query takes a layer mask, which keeps colliders whose <see cref="CollisionFilter.Layer"/> bit is set, and an
/// entity to ignore, such as the character doing the query. A <see cref="PhysicsLayerMask"/> built from
/// <see cref="PhysicsLayer"/>s converts to the mask. Prefer a layer to the ignored entity for keeping a character out of
/// its own queries: the mask also skips its hitboxes.
/// </para>
/// <para>
/// The <c>All</c> and plain overlap methods clear and fill the collection they are given. The <c>NonAlloc</c> methods
/// write into a span and return how many hits they wrote; when there are more hits than room, they keep the closest
/// casts or the deepest overlaps. Neither allocates once its shapes and buffers have warmed up. A collider made of
/// several parts, such as a mesh or a terrain, is reported once per query: its closest cast hit or its deepest overlap.
/// Placed foliage is the exception: its bodies hold many trees, so every part hit is reported, under the terrain's
/// entity, with a <c>SubShapeId</c> per part. Cast hits come sorted by distance.
/// </para>
/// <para>
/// Queries see bodies that moved since the last physics step, so they can follow animation or gameplay that moved
/// colliders in the same frame. Call them from gameplay updates or physics updates, not while a physics step runs.
/// Every query but the single-hit <c>TryRaycast</c>, <see cref="TryCastCapsule"/> and <see cref="OverlapCapsule"/>
/// may also be called from several threads; they take turns.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class InteractionSystem : IUpdate
/// {
/// 	private readonly IPhysicsQueries _physics;
///
/// 	public InteractionSystem(IPhysicsQueries physics)
/// 	{
/// 		_physics = physics;
/// 	}
///
/// 	public WorldTag GetTag() => WorldTag.Game;
///
/// 	public void Update(float deltaTime, World world)
/// 	{
/// 		// The ray from the player's camera, in world space.
/// 		var ray = GetAimRay(world);
/// 		if (_physics.TryRaycast(world, ray, 3.0f, out var hit, Layers.Interactable | Layers.Npc))
/// 		{
/// 			ShowPrompt(world, hit.Entity);
/// 		}
/// 	}
/// }
/// </code>
/// </example>
public interface IPhysicsQueries
{
	/// <summary>Casts a ray up to <paramref name="maxDistance"/> and returns the first collider it hits.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="ray">The ray, in world space.</param>
	/// <param name="maxDistance">How far to cast, in meters.</param>
	/// <param name="hit">The closest hit. Its fraction is relative to <paramref name="maxDistance"/>.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the ray passes through.</param>
	/// <returns>False when nothing is hit, or the ray or distance is not usable.</returns>
	bool TryRaycast(
		World world,
		in Ray ray,
		float maxDistance,
		out PhysicsRaycastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>
	/// Casts a ray from <paramref name="origin"/> along <paramref name="direction"/>, whose length is how far it goes, and
	/// returns the first collider it hits.
	/// </summary>
	/// <remarks>Prefer the overload that takes a <see cref="Ray"/> and a maximum distance.</remarks>
	/// <param name="world">The world to query.</param>
	/// <param name="origin">Where the ray starts, in world space.</param>
	/// <param name="direction">The ray's displacement: its direction, scaled to the distance to cast in meters.</param>
	/// <param name="hit">The closest hit. Its fraction is relative to the length of <paramref name="direction"/>.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the ray passes through.</param>
	/// <returns>False when nothing is hit or <paramref name="direction"/> is zero.</returns>
	bool TryRaycast(
		World world,
		Vector3 origin,
		Vector3 direction,
		out PhysicsRaycastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Casts a ray and fills <paramref name="hits"/> with every collider it passes through, closest first.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="origin">Where the ray starts, in world space.</param>
	/// <param name="direction">The ray's direction; it is normalized for you.</param>
	/// <param name="maxDistance">How far to cast, in meters.</param>
	/// <param name="hits">Cleared, then filled with the hits.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the ray passes through.</param>
	/// <returns>The number of hits.</returns>
	int RaycastAll(
		World world,
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		ICollection<PhysicsRaycastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>
	/// Casts a ray and writes the colliders it passes through into <paramref name="hits"/>, closest first, without
	/// allocating.
	/// </summary>
	/// <param name="world">The world to query.</param>
	/// <param name="origin">Where the ray starts, in world space.</param>
	/// <param name="direction">The ray's direction; it is normalized for you.</param>
	/// <param name="maxDistance">How far to cast, in meters.</param>
	/// <param name="hits">Where the hits go. When there are more than fit, the closest are kept.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the ray passes through.</param>
	/// <returns>The number of hits written.</returns>
	int RaycastNonAlloc(
		World world,
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		Span<PhysicsRaycastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Sweeps a sphere from <paramref name="origin"/> along <paramref name="direction"/> and returns the first collider it touches.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="origin">The sphere's center where the cast starts.</param>
	/// <param name="radius">The sphere's radius, in meters.</param>
	/// <param name="direction">The direction to sweep; it is normalized for you.</param>
	/// <param name="maxDistance">How far to sweep, in meters.</param>
	/// <param name="hit">The first hit.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the sphere passes through.</param>
	/// <returns>False when nothing is hit or the radius, direction or distance is not usable.</returns>
	bool TrySphereCast(
		World world,
		Vector3 origin,
		float radius,
		Vector3 direction,
		float maxDistance,
		out PhysicsShapeCastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Sweeps a sphere and fills <paramref name="hits"/> with every collider it touches, closest first.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="origin">The sphere's center where the cast starts.</param>
	/// <param name="radius">The sphere's radius, in meters.</param>
	/// <param name="direction">The direction to sweep; it is normalized for you.</param>
	/// <param name="maxDistance">How far to sweep, in meters.</param>
	/// <param name="hits">Cleared, then filled with the hits.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the sphere passes through.</param>
	/// <returns>The number of hits.</returns>
	int SphereCastAll(
		World world,
		Vector3 origin,
		float radius,
		Vector3 direction,
		float maxDistance,
		ICollection<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>
	/// Sweeps a sphere and writes the colliders it touches into <paramref name="hits"/>, closest first, without
	/// allocating.
	/// </summary>
	/// <param name="world">The world to query.</param>
	/// <param name="origin">The sphere's center where the cast starts.</param>
	/// <param name="radius">The sphere's radius, in meters.</param>
	/// <param name="direction">The direction to sweep; it is normalized for you.</param>
	/// <param name="maxDistance">How far to sweep, in meters.</param>
	/// <param name="hits">Where the hits go. When there are more than fit, the closest are kept.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the sphere passes through.</param>
	/// <returns>The number of hits written.</returns>
	int SphereCastNonAlloc(
		World world,
		Vector3 origin,
		float radius,
		Vector3 direction,
		float maxDistance,
		Span<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Sweeps an oriented box from <paramref name="center"/> along <paramref name="direction"/> and returns the first collider it touches.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="center">The box's center where the cast starts.</param>
	/// <param name="halfExtents">Half the box's size along each of its axes, in meters.</param>
	/// <param name="orientation">The box's rotation, which stays the same along the cast.</param>
	/// <param name="direction">The direction to sweep; it is normalized for you.</param>
	/// <param name="maxDistance">How far to sweep, in meters.</param>
	/// <param name="hit">The first hit.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the box passes through.</param>
	/// <returns>False when nothing is hit or the size, direction or distance is not usable.</returns>
	bool TryBoxCast(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Vector3 direction,
		float maxDistance,
		out PhysicsShapeCastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Sweeps an oriented box and fills <paramref name="hits"/> with every collider it touches, closest first.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="center">The box's center where the cast starts.</param>
	/// <param name="halfExtents">Half the box's size along each of its axes, in meters.</param>
	/// <param name="orientation">The box's rotation, which stays the same along the cast.</param>
	/// <param name="direction">The direction to sweep; it is normalized for you.</param>
	/// <param name="maxDistance">How far to sweep, in meters.</param>
	/// <param name="hits">Cleared, then filled with the hits.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the box passes through.</param>
	/// <returns>The number of hits.</returns>
	int BoxCastAll(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Vector3 direction,
		float maxDistance,
		ICollection<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>
	/// Sweeps an oriented box and writes the colliders it touches into <paramref name="hits"/>, closest first, without
	/// allocating.
	/// </summary>
	/// <param name="world">The world to query.</param>
	/// <param name="center">The box's center where the cast starts.</param>
	/// <param name="halfExtents">Half the box's size along each of its axes, in meters.</param>
	/// <param name="orientation">The box's rotation, which stays the same along the cast.</param>
	/// <param name="direction">The direction to sweep; it is normalized for you.</param>
	/// <param name="maxDistance">How far to sweep, in meters.</param>
	/// <param name="hits">Where the hits go. When there are more than fit, the closest are kept.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the box passes through.</param>
	/// <returns>The number of hits written.</returns>
	int BoxCastNonAlloc(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Vector3 direction,
		float maxDistance,
		Span<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>
	/// Sweeps a capsule along <paramref name="direction"/>, whose length is how far it goes, and returns the first collider
	/// it touches.
	/// </summary>
	/// <remarks>
	/// The capsule is placed the way a <see cref="CapsuleCollider"/> on an entity at <paramref name="position"/> and
	/// <paramref name="rotation"/> would be, unscaled: upright along the rotated Y axis, offset by its
	/// <see cref="CapsuleCollider.Center"/>.
	/// </remarks>
	/// <param name="world">The world to query.</param>
	/// <param name="position">The position of the entity the capsule would be on, where the cast starts.</param>
	/// <param name="rotation">The rotation of that entity, which stays the same along the cast.</param>
	/// <param name="capsule">The capsule's radius, half height and center.</param>
	/// <param name="direction">The capsule's displacement: its direction, scaled to the distance to sweep in meters.</param>
	/// <param name="hit">The first hit. Its fraction is relative to the length of <paramref name="direction"/>.</param>
	/// <param name="layerMask">The layers to hit.</param>
	/// <param name="ignoredEntity">An entity whose collider or character the capsule passes through.</param>
	/// <returns>False when nothing is hit or <paramref name="direction"/> is zero.</returns>
	bool TryCastCapsule(
		World world,
		Vector3 position,
		Quaternion rotation,
		CapsuleCollider capsule,
		Vector3 direction,
		out PhysicsShapeCastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Fills <paramref name="hits"/> with the colliders that overlap a sphere.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="center">The sphere's center, in world space.</param>
	/// <param name="radius">The sphere's radius, in meters.</param>
	/// <param name="hits">Cleared, then filled with the overlapping colliders.</param>
	/// <param name="layerMask">The layers to report.</param>
	/// <param name="ignoredEntity">An entity whose collider or character is left out.</param>
	/// <returns>The number of colliders.</returns>
	int OverlapSphere(
		World world,
		Vector3 center,
		float radius,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Writes the colliders that overlap a sphere into <paramref name="hits"/>, deepest first, without allocating.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="center">The sphere's center, in world space.</param>
	/// <param name="radius">The sphere's radius, in meters.</param>
	/// <param name="hits">Where the colliders go. When there are more than fit, the deepest are kept.</param>
	/// <param name="layerMask">The layers to report.</param>
	/// <param name="ignoredEntity">An entity whose collider or character is left out.</param>
	/// <returns>The number of colliders written.</returns>
	int OverlapSphereNonAlloc(
		World world,
		Vector3 center,
		float radius,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Fills <paramref name="hits"/> with the colliders that overlap an oriented box.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="center">The box's center, in world space.</param>
	/// <param name="halfExtents">Half the box's size along each of its axes, in meters.</param>
	/// <param name="orientation">The box's rotation.</param>
	/// <param name="hits">Cleared, then filled with the overlapping colliders.</param>
	/// <param name="layerMask">The layers to report.</param>
	/// <param name="ignoredEntity">An entity whose collider or character is left out.</param>
	/// <returns>The number of colliders.</returns>
	int OverlapBox(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Writes the colliders that overlap an oriented box into <paramref name="hits"/>, deepest first, without allocating.</summary>
	/// <param name="world">The world to query.</param>
	/// <param name="center">The box's center, in world space.</param>
	/// <param name="halfExtents">Half the box's size along each of its axes, in meters.</param>
	/// <param name="orientation">The box's rotation.</param>
	/// <param name="hits">Where the colliders go. When there are more than fit, the deepest are kept.</param>
	/// <param name="layerMask">The layers to report.</param>
	/// <param name="ignoredEntity">An entity whose collider or character is left out.</param>
	/// <returns>The number of colliders written.</returns>
	int OverlapBoxNonAlloc(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Fills <paramref name="hits"/> with the colliders that overlap a capsule, in the order the physics engine finds them.</summary>
	/// <remarks>
	/// The capsule is placed the way a <see cref="CapsuleCollider"/> on an entity at <paramref name="position"/> and
	/// <paramref name="rotation"/> would be, unscaled. Unlike the other overlaps, a collider made of several parts can be
	/// reported once per part it overlaps.
	/// </remarks>
	/// <param name="world">The world to query.</param>
	/// <param name="position">The position of the entity the capsule would be on.</param>
	/// <param name="rotation">The rotation of that entity.</param>
	/// <param name="capsule">The capsule's radius, half height and center.</param>
	/// <param name="hits">Cleared, then filled with the overlapping colliders.</param>
	/// <param name="layerMask">The layers to report.</param>
	/// <param name="ignoredEntity">An entity whose collider or character is left out.</param>
	/// <returns>The number of hits.</returns>
	int OverlapCapsule(
		World world,
		Vector3 position,
		Quaternion rotation,
		CapsuleCollider capsule,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);

	/// <summary>Writes the colliders that overlap a capsule into <paramref name="hits"/>, deepest first, without allocating.</summary>
	/// <remarks>The capsule is placed like <see cref="OverlapCapsule"/> places it.</remarks>
	/// <param name="world">The world to query.</param>
	/// <param name="position">The position of the entity the capsule would be on.</param>
	/// <param name="rotation">The rotation of that entity.</param>
	/// <param name="capsule">The capsule's radius, half height and center.</param>
	/// <param name="hits">Where the colliders go. When there are more than fit, the deepest are kept.</param>
	/// <param name="layerMask">The layers to report.</param>
	/// <param name="ignoredEntity">An entity whose collider or character is left out.</param>
	/// <returns>The number of colliders written.</returns>
	int OverlapCapsuleNonAlloc(
		World world,
		Vector3 position,
		Quaternion rotation,
		CapsuleCollider capsule,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default);
}
