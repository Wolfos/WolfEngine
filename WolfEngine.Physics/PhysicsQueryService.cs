using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Mathematics;

namespace WolfEngine.Physics;

/// <summary>
/// The engine's <see cref="IPhysicsQueries"/>. It runs the queries of the host's <see cref="RigidbodySystem"/>, which
/// find each world's physics state from the world, so they share its cached shapes and its lock.
/// </summary>
internal sealed class PhysicsQueryService : IPhysicsQueries
{
	private readonly RigidbodySystem _rigidbodies;

	public PhysicsQueryService(RigidbodySystem rigidbodies)
	{
		ArgumentNullException.ThrowIfNull(rigidbodies);

		_rigidbodies = rigidbodies;
	}

	public bool TryRaycast(
		World world,
		in Ray ray,
		float maxDistance,
		out PhysicsRaycastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.TryRaycast(world, ray, maxDistance, out hit, layerMask, ignoredEntity);
	}

	public bool TryRaycast(
		World world,
		Vector3 origin,
		Vector3 direction,
		out PhysicsRaycastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.TryRaycast(world, origin, direction, out hit, layerMask, ignoredEntity);
	}

	public int RaycastAll(
		World world,
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		ICollection<PhysicsRaycastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.RaycastAll(world, origin, direction, maxDistance, hits, layerMask, ignoredEntity);
	}

	public int RaycastNonAlloc(
		World world,
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		Span<PhysicsRaycastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.RaycastNonAlloc(world, origin, direction, maxDistance, hits, layerMask, ignoredEntity);
	}

	public bool TrySphereCast(
		World world,
		Vector3 origin,
		float radius,
		Vector3 direction,
		float maxDistance,
		out PhysicsShapeCastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.TrySphereCast(world, origin, radius, direction, maxDistance, out hit, layerMask, ignoredEntity);
	}

	public int SphereCastAll(
		World world,
		Vector3 origin,
		float radius,
		Vector3 direction,
		float maxDistance,
		ICollection<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.SphereCastAll(world, origin, radius, direction, maxDistance, hits, layerMask, ignoredEntity);
	}

	public int SphereCastNonAlloc(
		World world,
		Vector3 origin,
		float radius,
		Vector3 direction,
		float maxDistance,
		Span<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.SphereCastNonAlloc(world, origin, radius, direction, maxDistance, hits, layerMask, ignoredEntity);
	}

	public bool TryBoxCast(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Vector3 direction,
		float maxDistance,
		out PhysicsShapeCastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.TryBoxCast(world, center, halfExtents, orientation, direction, maxDistance, out hit, layerMask, ignoredEntity);
	}

	public int BoxCastAll(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Vector3 direction,
		float maxDistance,
		ICollection<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.BoxCastAll(world, center, halfExtents, orientation, direction, maxDistance, hits, layerMask, ignoredEntity);
	}

	public int BoxCastNonAlloc(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Vector3 direction,
		float maxDistance,
		Span<PhysicsShapeCastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.BoxCastNonAlloc(world, center, halfExtents, orientation, direction, maxDistance, hits, layerMask, ignoredEntity);
	}

	public bool TryCastCapsule(
		World world,
		Vector3 position,
		Quaternion rotation,
		CapsuleCollider capsule,
		Vector3 direction,
		out PhysicsShapeCastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.TryCastCapsule(world, position, rotation, capsule, direction, out hit, layerMask, ignoredEntity);
	}

	public int OverlapSphere(
		World world,
		Vector3 center,
		float radius,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.OverlapSphere(world, center, radius, hits, layerMask, ignoredEntity);
	}

	public int OverlapSphereNonAlloc(
		World world,
		Vector3 center,
		float radius,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.OverlapSphereNonAlloc(world, center, radius, hits, layerMask, ignoredEntity);
	}

	public int OverlapBox(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.OverlapBox(world, center, halfExtents, orientation, hits, layerMask, ignoredEntity);
	}

	public int OverlapBoxNonAlloc(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.OverlapBoxNonAlloc(world, center, halfExtents, orientation, hits, layerMask, ignoredEntity);
	}

	public int OverlapCapsule(
		World world,
		Vector3 position,
		Quaternion rotation,
		CapsuleCollider capsule,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.OverlapCapsule(world, position, rotation, capsule, hits, layerMask, ignoredEntity);
	}

	public int OverlapCapsuleNonAlloc(
		World world,
		Vector3 position,
		Quaternion rotation,
		CapsuleCollider capsule,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		return _rigidbodies.OverlapCapsuleNonAlloc(world, position, rotation, capsule, hits, layerMask, ignoredEntity);
	}
}
