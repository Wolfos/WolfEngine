using System.Numerics;
using JoltPhysicsSharp;
using WolfEngine.ECS;
using WolfEngine.Profiling;

namespace WolfEngine.Physics;

/// <summary>
/// Sphere and box casts, sphere, box and capsule overlaps, and ray casts that return every hit.
/// </summary>
/// <remarks>
/// <para>
/// Every query takes a layer mask, which keeps colliders whose <see cref="CollisionFilter.Layer"/> bit is set, and an
/// entity to ignore, such as the character doing the query. Casts take a direction, normalized for you, and a finite
/// maximum distance in meters, the way Unity's do.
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
/// colliders in the same frame. They may be called from several threads; they take turns.
/// </para>
/// </remarks>
public sealed partial class RigidbodySystem
{
	/// <summary>Distinct query shapes kept before the cache starts over, so a game that varies sizes freely doesn't grow it without bound.</summary>
	private const int MaximumCachedQueryShapes = 64;

	private readonly Lock _querySync = new();
	private readonly Dictionary<PhysicsQueryShapeKey, Shape> _queryShapes = new();
	private readonly MutableObjectLayerFilter _queryObjectLayerFilter = new();
	private readonly MutableBodyFilter _queryBodyFilter = new();
	private readonly List<RayCastResult> _rayCastResults = new();
	private readonly List<ShapeCastResult> _shapeCastResults = new();
	private readonly List<CollideShapeResult> _collideShapeResults = new();
	private readonly List<PhysicsRaycastHit> _raycastHitScratch = new();
	private readonly List<PhysicsShapeCastHit> _shapeCastHitScratch = new();
	private readonly List<PhysicsOverlapHit> _overlapHitScratch = new();
	private readonly Dictionary<BodyID, int> _hitIndexByBody = new();
	private readonly List<float> _hitOrders = new();

	/// <summary>Sweeps a sphere from <paramref name="origin"/> along <paramref name="direction"/> and returns the first collider it touches.</summary>
	/// <param name="origin">The sphere's center where the cast starts.</param>
	/// <returns>False when nothing is hit or the radius, direction or distance is not usable.</returns>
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
		ArgumentNullException.ThrowIfNull(world);
		hit = default;

		if (IsValidRadius(radius) == false)
		{
			return false;
		}

		var key = PhysicsQueryShapeKey.Sphere(radius);
		var transform = Matrix4x4.CreateTranslation(origin);

		return TryCastFirst(world, "Physics.Query.SphereCast", key, transform, direction, maxDistance, layerMask, ignoredEntity, out hit);
	}

	/// <summary>Sweeps a sphere and fills <paramref name="hits"/> with every collider it touches, closest first.</summary>
	/// <returns>The number of hits.</returns>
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
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(hits);
		hits.Clear();

		if (IsValidRadius(radius) == false)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Sphere(radius);
		var transform = Matrix4x4.CreateTranslation(origin);

		return CastAll(world, "Physics.Query.SphereCastAll", key, transform, direction, maxDistance, layerMask, ignoredEntity, hits, Span<PhysicsShapeCastHit>.Empty);
	}

	/// <summary>Sweeps a sphere and writes the colliders it touches into <paramref name="hits"/>, closest first, without allocating.</summary>
	/// <returns>The number of hits written.</returns>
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
		ArgumentNullException.ThrowIfNull(world);

		if (IsValidRadius(radius) == false || hits.IsEmpty)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Sphere(radius);
		var transform = Matrix4x4.CreateTranslation(origin);

		return CastAll(world, "Physics.Query.SphereCastAll", key, transform, direction, maxDistance, layerMask, ignoredEntity, null, hits);
	}

	/// <summary>Sweeps an oriented box from <paramref name="center"/> along <paramref name="direction"/> and returns the first collider it touches.</summary>
	/// <param name="halfExtents">Half the box's size along each of its axes, in meters.</param>
	/// <param name="orientation">The box's rotation, which stays the same along the cast.</param>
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
		ArgumentNullException.ThrowIfNull(world);
		hit = default;

		if (IsValidHalfExtents(halfExtents) == false)
		{
			return false;
		}

		var key = PhysicsQueryShapeKey.Box(halfExtents);
		var transform = CreateQueryTransform(center, orientation);

		return TryCastFirst(world, "Physics.Query.BoxCast", key, transform, direction, maxDistance, layerMask, ignoredEntity, out hit);
	}

	/// <summary>Sweeps an oriented box and fills <paramref name="hits"/> with every collider it touches, closest first.</summary>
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
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(hits);
		hits.Clear();

		if (IsValidHalfExtents(halfExtents) == false)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Box(halfExtents);
		var transform = CreateQueryTransform(center, orientation);

		return CastAll(world, "Physics.Query.BoxCastAll", key, transform, direction, maxDistance, layerMask, ignoredEntity, hits, Span<PhysicsShapeCastHit>.Empty);
	}

	/// <summary>Sweeps an oriented box and writes the colliders it touches into <paramref name="hits"/>, closest first, without allocating.</summary>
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
		ArgumentNullException.ThrowIfNull(world);

		if (IsValidHalfExtents(halfExtents) == false || hits.IsEmpty)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Box(halfExtents);
		var transform = CreateQueryTransform(center, orientation);

		return CastAll(world, "Physics.Query.BoxCastAll", key, transform, direction, maxDistance, layerMask, ignoredEntity, null, hits);
	}

	/// <summary>Casts a ray and fills <paramref name="hits"/> with every collider it passes through, closest first.</summary>
	/// <returns>The number of hits.</returns>
	public int RaycastAll(
		World world,
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		ICollection<PhysicsRaycastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(hits);
		hits.Clear();

		return RaycastAllCore(world, origin, direction, maxDistance, layerMask, ignoredEntity, hits, Span<PhysicsRaycastHit>.Empty);
	}

	/// <summary>Casts a ray and writes the colliders it passes through into <paramref name="hits"/>, closest first, without allocating.</summary>
	/// <returns>The number of hits written.</returns>
	public int RaycastNonAlloc(
		World world,
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		Span<PhysicsRaycastHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (hits.IsEmpty)
		{
			return 0;
		}

		return RaycastAllCore(world, origin, direction, maxDistance, layerMask, ignoredEntity, null, hits);
	}

	/// <summary>Fills <paramref name="hits"/> with the colliders that overlap a sphere.</summary>
	/// <returns>The number of colliders.</returns>
	public int OverlapSphere(
		World world,
		Vector3 center,
		float radius,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(hits);
		hits.Clear();

		if (IsValidRadius(radius) == false)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Sphere(radius);
		var transform = Matrix4x4.CreateTranslation(center);

		return OverlapAll(world, "Physics.Query.OverlapSphere", key, transform, layerMask, ignoredEntity, hits, Span<PhysicsOverlapHit>.Empty);
	}

	/// <summary>Writes the colliders that overlap a sphere into <paramref name="hits"/>, deepest first, without allocating.</summary>
	/// <returns>The number of colliders written.</returns>
	public int OverlapSphereNonAlloc(
		World world,
		Vector3 center,
		float radius,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (IsValidRadius(radius) == false || hits.IsEmpty)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Sphere(radius);
		var transform = Matrix4x4.CreateTranslation(center);

		return OverlapAll(world, "Physics.Query.OverlapSphere", key, transform, layerMask, ignoredEntity, null, hits);
	}

	/// <summary>Fills <paramref name="hits"/> with the colliders that overlap an oriented box.</summary>
	/// <param name="halfExtents">Half the box's size along each of its axes, in meters.</param>
	public int OverlapBox(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		ICollection<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(hits);
		hits.Clear();

		if (IsValidHalfExtents(halfExtents) == false)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Box(halfExtents);
		var transform = CreateQueryTransform(center, orientation);

		return OverlapAll(world, "Physics.Query.OverlapBox", key, transform, layerMask, ignoredEntity, hits, Span<PhysicsOverlapHit>.Empty);
	}

	/// <summary>Writes the colliders that overlap an oriented box into <paramref name="hits"/>, deepest first, without allocating.</summary>
	public int OverlapBoxNonAlloc(
		World world,
		Vector3 center,
		Vector3 halfExtents,
		Quaternion orientation,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (IsValidHalfExtents(halfExtents) == false || hits.IsEmpty)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Box(halfExtents);
		var transform = CreateQueryTransform(center, orientation);

		return OverlapAll(world, "Physics.Query.OverlapBox", key, transform, layerMask, ignoredEntity, null, hits);
	}

	/// <summary>
	/// Writes the colliders that overlap a capsule into <paramref name="hits"/>, deepest first, without allocating. The
	/// capsule is placed like <see cref="OverlapCapsule"/> places it.
	/// </summary>
	public int OverlapCapsuleNonAlloc(
		World world,
		Vector3 position,
		Quaternion rotation,
		CapsuleCollider capsule,
		Span<PhysicsOverlapHit> hits,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (hits.IsEmpty)
		{
			return 0;
		}

		var key = PhysicsQueryShapeKey.Capsule(
			MathF.Max(0.001f, MathF.Abs(capsule.HalfHeight)),
			MathF.Max(0.001f, MathF.Abs(capsule.Radius)));
		var normalizedRotation = Normalize(rotation);
		var transform = CreateQueryTransform(position + Vector3.Transform(capsule.Center, normalizedRotation), normalizedRotation);

		return OverlapAll(world, "Physics.Query.OverlapCapsule", key, transform, layerMask, ignoredEntity, null, hits);
	}

	private bool TryCastFirst(
		World world,
		string profileName,
		PhysicsQueryShapeKey key,
		Matrix4x4 transform,
		Vector3 direction,
		float maxDistance,
		uint layerMask,
		Entity ignoredEntity,
		out PhysicsShapeCastHit hit)
	{
		hit = default;
		if (TryGetCastDisplacement(direction, maxDistance, out var displacement) == false)
		{
			return false;
		}

		using (FrameProfiler.Instance.Measure(profileName))
		{
			lock (_querySync)
			{
				var state = EnsureWorldStateForQueries(world);
				var count = CollectShapeCast(state, key, transform, displacement, maxDistance, layerMask, ignoredEntity, CollisionCollectorType.ClosestHit);
				if (count == 0)
				{
					return false;
				}

				hit = _shapeCastHitScratch[0];
				return true;
			}
		}
	}

	private int CastAll(
		World world,
		string profileName,
		PhysicsQueryShapeKey key,
		Matrix4x4 transform,
		Vector3 direction,
		float maxDistance,
		uint layerMask,
		Entity ignoredEntity,
		ICollection<PhysicsShapeCastHit>? collection,
		Span<PhysicsShapeCastHit> span)
	{
		if (TryGetCastDisplacement(direction, maxDistance, out var displacement) == false)
		{
			return 0;
		}

		using (FrameProfiler.Instance.Measure(profileName))
		{
			lock (_querySync)
			{
				var state = EnsureWorldStateForQueries(world);
				var count = CollectShapeCast(state, key, transform, displacement, maxDistance, layerMask, ignoredEntity, CollisionCollectorType.AllHit);

				return CopyHits(_shapeCastHitScratch, count, collection, span);
			}
		}
	}

	private int OverlapAll(
		World world,
		string profileName,
		PhysicsQueryShapeKey key,
		Matrix4x4 transform,
		uint layerMask,
		Entity ignoredEntity,
		ICollection<PhysicsOverlapHit>? collection,
		Span<PhysicsOverlapHit> span)
	{
		using (FrameProfiler.Instance.Measure(profileName))
		{
			lock (_querySync)
			{
				var state = EnsureWorldStateForQueries(world);
				var count = CollectOverlaps(state, key, transform, layerMask, ignoredEntity);

				return CopyHits(_overlapHitScratch, count, collection, span);
			}
		}
	}

	private int RaycastAllCore(
		World world,
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		uint layerMask,
		Entity ignoredEntity,
		ICollection<PhysicsRaycastHit>? collection,
		Span<PhysicsRaycastHit> span)
	{
		if (TryGetCastDisplacement(direction, maxDistance, out var displacement) == false)
		{
			return 0;
		}

		using (FrameProfiler.Instance.Measure("Physics.Query.RaycastAll"))
		{
			lock (_querySync)
			{
				var state = EnsureWorldStateForQueries(world);
				_queryObjectLayerFilter.LayerMask = layerMask;
				_queryBodyFilter.IgnoredBodyId = GetIgnoredBodyId(state, ignoredEntity);
				_rayCastResults.Clear();
				_raycastHitScratch.Clear();
				_hitIndexByBody.Clear();
				_hitOrders.Clear();

				var ray = new Ray(origin, displacement);
				state.PhysicsSystem.NarrowPhaseQuery.CastRay(
					ray,
					new RayCastSettings(),
					CollisionCollectorType.AllHit,
					_rayCastResults,
					_broadPhaseLayerFilter,
					_queryObjectLayerFilter,
					_queryBodyFilter,
					_shapeFilter);

				for (var i = 0; i < _rayCastResults.Count; i++)
				{
					var rayHit = _rayCastResults[i];
					if (TryCreateBodyQueryHit(state, rayHit.BodyID, out var entity, out var isSensor, out var layer) == false)
					{
						continue;
					}

					var point = origin + displacement * rayHit.Fraction;
					var bodyShape = state.BodyInterface.GetTransformedShape(state.PhysicsSystem.BodyLockInterfaceNoLock, rayHit.BodyID);
					var normal = NormalizeDirection(bodyShape.GetWorldSpaceSurfaceNormal(new SubShapeID(rayHit.subShapeID2), point));
					var hit = new PhysicsRaycastHit(entity, point, normal, rayHit.Fraction, isSensor, layer, rayHit.Fraction * maxDistance, rayHit.subShapeID2);
					KeepClosest(state, _raycastHitScratch, rayHit.BodyID, hit, hit.Fraction);
				}

				_raycastHitScratch.Sort(RaycastHitDistanceComparer.Instance);
				_queryBodyFilter.IgnoredBodyId = BodyID.Invalid;

				return CopyHits(_raycastHitScratch, _raycastHitScratch.Count, collection, span);
			}
		}
	}

	/// <summary>Casts a cached shape and leaves one hit per body in <see cref="_shapeCastHitScratch"/>, closest first.</summary>
	private int CollectShapeCast(
		PhysicsWorldState state,
		PhysicsQueryShapeKey key,
		Matrix4x4 transform,
		Vector3 displacement,
		float maxDistance,
		uint layerMask,
		Entity ignoredEntity,
		CollisionCollectorType collectorType)
	{
		var shape = GetQueryShape(key);
		_queryObjectLayerFilter.LayerMask = layerMask;
		_queryBodyFilter.IgnoredBodyId = GetIgnoredBodyId(state, ignoredEntity);
		_shapeCastResults.Clear();
		_shapeCastHitScratch.Clear();
		_hitIndexByBody.Clear();
		_hitOrders.Clear();

		// Transposed into Jolt's layout and cast with a zero base offset, like TryCastCapsule.
		var baseOffset = Vector3.Zero;
		state.PhysicsSystem.NarrowPhaseQuery.CastShape(
			shape,
			Matrix4x4.Transpose(transform),
			displacement,
			baseOffset,
			collectorType,
			_shapeCastResults,
			_broadPhaseLayerFilter,
			_queryObjectLayerFilter,
			_queryBodyFilter,
			_shapeFilter);

		for (var i = 0; i < _shapeCastResults.Count; i++)
		{
			var shapeHit = _shapeCastResults[i];
			if (TryCreateBodyQueryHit(state, shapeHit.BodyID2, out var entity, out var isSensor, out var layer) == false)
			{
				continue;
			}

			var fraction = Math.Clamp(shapeHit.Fraction, 0.0f, 1.0f);
			var hit = new PhysicsShapeCastHit(
				entity,
				shapeHit.ContactPointOn2,
				-NormalizeDirection(shapeHit.PenetrationAxis),
				fraction,
				shapeHit.PenetrationDepth,
				isSensor,
				layer,
				fraction * maxDistance,
				shapeHit.SubShapeID2.Value);
			KeepClosest(state, _shapeCastHitScratch, shapeHit.BodyID2, hit, fraction);
		}

		_shapeCastHitScratch.Sort(ShapeCastHitDistanceComparer.Instance);
		_queryBodyFilter.IgnoredBodyId = BodyID.Invalid;

		return _shapeCastHitScratch.Count;
	}

	/// <summary>Collides a cached shape and leaves one hit per body in <see cref="_overlapHitScratch"/>, deepest first.</summary>
	private int CollectOverlaps(
		PhysicsWorldState state,
		PhysicsQueryShapeKey key,
		Matrix4x4 transform,
		uint layerMask,
		Entity ignoredEntity)
	{
		var shape = GetQueryShape(key);
		_queryObjectLayerFilter.LayerMask = layerMask;
		_queryBodyFilter.IgnoredBodyId = GetIgnoredBodyId(state, ignoredEntity);
		_collideShapeResults.Clear();
		_overlapHitScratch.Clear();
		_hitIndexByBody.Clear();
		_hitOrders.Clear();

		var scale = QueryShapeScale;
		var baseOffset = Vector3.Zero;
		state.PhysicsSystem.NarrowPhaseQuery.CollideShape(
			shape,
			scale,
			Matrix4x4.Transpose(transform),
			baseOffset,
			CollisionCollectorType.AllHit,
			_collideShapeResults,
			_broadPhaseLayerFilter,
			_queryObjectLayerFilter,
			_queryBodyFilter,
			_shapeFilter);

		for (var i = 0; i < _collideShapeResults.Count; i++)
		{
			var overlapHit = _collideShapeResults[i];
			if (TryCreateBodyQueryHit(state, overlapHit.BodyID2, out var entity, out var isSensor, out var layer) == false)
			{
				continue;
			}

			var hit = new PhysicsOverlapHit(
				entity,
				overlapHit.ContactPointOn2,
				-NormalizeDirection(overlapHit.PenetrationAxis),
				overlapHit.PenetrationDepth,
				isSensor,
				layer,
				overlapHit.SubShapeID2.Value);
			KeepClosest(state, _overlapHitScratch, overlapHit.BodyID2, hit, -overlapHit.PenetrationDepth);
		}

		_overlapHitScratch.Sort(OverlapHitDepthComparer.Instance);
		_queryBodyFilter.IgnoredBodyId = BodyID.Invalid;

		return _overlapHitScratch.Count;
	}

	/// <summary>
	/// Keeps one hit per body: the one with the lowest <paramref name="order"/>. A placed-foliage body holds a whole cell
	/// of trees, so each of its hits is kept, and <see cref="PhysicsShapeCastHit.SubShapeId"/> tells the trees apart.
	/// </summary>
	private void KeepClosest<THit>(PhysicsWorldState state, List<THit> hits, BodyID bodyId, THit hit, float order)
		where THit : struct
	{
		if (state.BodiesByBodyId.TryGetValue(bodyId, out var bodyState) &&
		    bodyState.Owner == PhysicsBodyOwner.Foliage)
		{
			hits.Add(hit);
			_hitOrders.Add(order);
			return;
		}

		if (_hitIndexByBody.TryGetValue(bodyId, out var index) == false)
		{
			_hitIndexByBody.Add(bodyId, hits.Count);
			hits.Add(hit);
			_hitOrders.Add(order);
			return;
		}

		if (order < _hitOrders[index])
		{
			hits[index] = hit;
			_hitOrders[index] = order;
		}
	}

	private static int CopyHits<THit>(List<THit> source, int count, ICollection<THit>? collection, Span<THit> span)
	{
		if (collection is not null)
		{
			for (var i = 0; i < count; i++)
			{
				collection.Add(source[i]);
			}

			return count;
		}

		var written = Math.Min(count, span.Length);
		for (var i = 0; i < written; i++)
		{
			span[i] = source[i];
		}

		return written;
	}

	private Shape GetQueryShape(PhysicsQueryShapeKey key)
	{
		if (_queryShapes.TryGetValue(key, out var shape))
		{
			return shape;
		}

		if (_queryShapes.Count >= MaximumCachedQueryShapes)
		{
			DisposeQueryShapes();
		}

		shape = key.Kind switch
		{
			PhysicsColliderKind.Sphere => new SphereShape(key.Size.X),
			PhysicsColliderKind.Capsule => new CapsuleShape(key.Size.X, key.Size.Y),
			PhysicsColliderKind.Box => new BoxShape(key.Size, GetBoxConvexRadius(key.Size)),
			_ => throw new InvalidOperationException($"Unsupported query shape kind '{key.Kind}'.")
		};
		_queryShapes.Add(key, shape);

		return shape;
	}

	private void DisposeQueryShapes()
	{
		foreach (var shape in _queryShapes.Values)
		{
			shape.Dispose();
		}

		_queryShapes.Clear();
	}

	/// <summary>Jolt rounds a box's edges by its convex radius, which must fit inside the box.</summary>
	private static float GetBoxConvexRadius(Vector3 halfExtents)
	{
		var smallest = MathF.Min(halfExtents.X, MathF.Min(halfExtents.Y, halfExtents.Z));

		return MathF.Min(0.05f, smallest * 0.5f);
	}

	private static Matrix4x4 CreateQueryTransform(Vector3 position, Quaternion rotation)
	{
		return Matrix4x4.CreateFromQuaternion(Normalize(rotation)) * Matrix4x4.CreateTranslation(position);
	}

	private static bool TryGetCastDisplacement(Vector3 direction, float maxDistance, out Vector3 displacement)
	{
		displacement = Vector3.Zero;
		var lengthSquared = direction.LengthSquared();
		if (float.IsFinite(lengthSquared) == false ||
		    lengthSquared <= 0.0f ||
		    float.IsFinite(maxDistance) == false ||
		    maxDistance <= 0.0f)
		{
			return false;
		}

		displacement = direction / MathF.Sqrt(lengthSquared) * maxDistance;
		return true;
	}

	private static bool IsValidRadius(float radius)
	{
		return float.IsFinite(radius) && radius > 0.0f;
	}

	private static bool IsValidHalfExtents(Vector3 halfExtents)
	{
		return float.IsFinite(halfExtents.X) &&
		       float.IsFinite(halfExtents.Y) &&
		       float.IsFinite(halfExtents.Z) &&
		       halfExtents.X > 0.0f &&
		       halfExtents.Y > 0.0f &&
		       halfExtents.Z > 0.0f;
	}

	/// <summary>A cached query shape: its kind and size (sphere radius in X; capsule half height and radius in X and Y; box half extents).</summary>
	private readonly record struct PhysicsQueryShapeKey(PhysicsColliderKind Kind, Vector3 Size)
	{
		public static PhysicsQueryShapeKey Sphere(float radius)
		{
			return new PhysicsQueryShapeKey(PhysicsColliderKind.Sphere, new Vector3(radius, 0.0f, 0.0f));
		}

		public static PhysicsQueryShapeKey Capsule(float halfHeight, float radius)
		{
			return new PhysicsQueryShapeKey(PhysicsColliderKind.Capsule, new Vector3(halfHeight, radius, 0.0f));
		}

		public static PhysicsQueryShapeKey Box(Vector3 halfExtents)
		{
			return new PhysicsQueryShapeKey(PhysicsColliderKind.Box, halfExtents);
		}
	}

	/// <summary>Releases the cached query shapes and filters. Called from <see cref="Dispose"/>.</summary>
	private void DisposeQueries()
	{
		lock (_querySync)
		{
			DisposeQueryShapes();
			_queryObjectLayerFilter.Dispose();
			_queryBodyFilter.Dispose();
		}
	}

	private sealed class RaycastHitDistanceComparer : IComparer<PhysicsRaycastHit>
	{
		public static readonly RaycastHitDistanceComparer Instance = new();

		public int Compare(PhysicsRaycastHit x, PhysicsRaycastHit y)
		{
			return x.Fraction.CompareTo(y.Fraction);
		}
	}

	private sealed class ShapeCastHitDistanceComparer : IComparer<PhysicsShapeCastHit>
	{
		public static readonly ShapeCastHitDistanceComparer Instance = new();

		public int Compare(PhysicsShapeCastHit x, PhysicsShapeCastHit y)
		{
			return x.Fraction.CompareTo(y.Fraction);
		}
	}

	private sealed class OverlapHitDepthComparer : IComparer<PhysicsOverlapHit>
	{
		public static readonly OverlapHitDepthComparer Instance = new();

		public int Compare(PhysicsOverlapHit x, PhysicsOverlapHit y)
		{
			return y.PenetrationDepth.CompareTo(x.PenetrationDepth);
		}
	}

	private sealed class MutableObjectLayerFilter : ObjectLayerFilter
	{
		public uint LayerMask { get; set; } = uint.MaxValue;

		protected override bool ShouldCollide(ObjectLayer layer)
		{
			return layer.Value <= CollisionFilter.MaxLayer &&
			       (LayerMask & (1u << (int)layer.Value)) != 0;
		}
	}

	private sealed class MutableBodyFilter : BodyFilter
	{
		public BodyID IgnoredBodyId { get; set; } = BodyID.Invalid;

		protected override bool ShouldCollide(BodyID bodyId)
		{
			return IgnoredBodyId.IsInvalid || bodyId != IgnoredBodyId;
		}

		protected override bool ShouldCollideLocked(Body body)
		{
			return IgnoredBodyId.IsInvalid || body.ID != IgnoredBodyId;
		}
	}
}
