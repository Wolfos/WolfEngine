using System.Numerics;
using JoltPhysicsSharp;
using WolfEngine.ECS;
using WolfEngine.Profiling;

namespace WolfEngine.Physics;

public sealed partial class RigidbodySystem : IPhysicsUpdate, IPreRender, IWorldRemovedListener, IDisposable
{
	private const int CollisionSteps = 1;
	private static readonly Vector3 QueryShapeScale = Vector3.One;
	private readonly PhysicsQueryBroadPhaseLayerFilter _broadPhaseLayerFilter = new();
	private readonly PhysicsQueryShapeFilter _shapeFilter = new();
	private readonly object _sensorCallbacksLock = new();
	private readonly List<IPhysicsSensorCallbackRegistration> _sensorCallbacks = new();
	private bool _disposed;

	public RigidbodySystem()
	{
		PhysicsWorldRegistry.AcquireOwner();
	}

	public WorldTag GetTag() => WorldTag.Game;

	public void PhysicsUpdate(float fixedDeltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		using (FrameProfiler.Instance.Measure("Physics.Update"))
		{
			var state = PhysicsWorldRegistry.GetOrCreateWorldState(world);
			state.ContactEvents.Clear();
			SynchronizeBodies(world, state, fixedDeltaTime);
			FoliageCollisionStreaming.Update(world, state);

			using (FrameProfiler.Instance.Measure("Physics.Step"))
			{
				var updateError = state.PhysicsSystem.Update(fixedDeltaTime, CollisionSteps, state.JobSystem);
				if (updateError != PhysicsUpdateError.None)
				{
					throw new InvalidOperationException($"Jolt physics update failed: {updateError}.");
				}
			}

			state.StepCount++;

			state.InterpolationClock.OnFixedStep(fixedDeltaTime);
			SyncDynamicBodiesBackToWorld(world, state);
			VehicleSystem.SyncVehicleVisuals(world, state, fixedDeltaTime);
			DispatchSensorCallbacks(world, state);
		}
	}

	/// <summary>Applies interpolated physics poses before rendering.</summary>
	public void PreRender(float deltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state) == false)
		{
			return;
		}

		using (FrameProfiler.Instance.Measure("Physics.Interpolate"))
		{
			ApplyInterpolatedPoses(world, state);
		}
	}

	/// <summary>
	/// Publishes the host's fixed-step accumulator, which is how far the frame about to be rendered has
	/// advanced past the last completed fixed step.
	/// </summary>
	/// <remarks>
	/// Call once per frame after that frame's fixed steps have run and before <see cref="PreRender"/>.
	/// A host that never calls this poses every body at its newest simulation sample, so interpolation
	/// degrades to the behavior of <see cref="RigidbodyInterpolation.None"/> rather than to something worse.
	/// </remarks>
	public void PublishFixedStepAccumulator(World world, float accumulatedTime, float fixedDeltaTime)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state))
		{
			state.InterpolationClock.PublishAccumulatedTime(accumulatedTime, fixedDeltaTime);
		}
	}

	/// <summary>
	/// Registers a callback for contacts where an entity with <typeparamref name="TSensor"/> is a sensor
	/// and the other entity has <typeparamref name="TOther"/>. The callback receives the sensor entity first.
	/// </summary>
	/// <remarks>
	/// Callbacks are dispatched after Jolt has completed its simulation step and dynamic bodies have been
	/// synchronized back to the world. Dispose the returned subscription to stop receiving contacts.
	/// </remarks>
	public IDisposable RegisterSensorCallback<TSensor, TOther>(Action<World, Entity, Entity, PhysicsContactEvent> callback)
		where TSensor : struct, IEntityComponent
		where TOther : struct, IEntityComponent
	{
		ArgumentNullException.ThrowIfNull(callback);

		var registration = new PhysicsSensorCallbackRegistration<TSensor, TOther>(callback);
		lock (_sensorCallbacksLock)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			_sensorCallbacks.Add(registration);
		}

		return new PhysicsSensorCallbackSubscription(this, registration);
	}

	public void OnWorldRemoved(World world)
	{
		if (world is null)
		{
			return;
		}

		PhysicsWorldRegistry.RemoveWorld(world);
		TerrainRuntimeRegistry.RemoveWorld(world);
	}

	public bool TryMoveKinematicBody(
		World world,
		Entity entity,
		Vector3 worldPosition,
		Quaternion worldRotation,
		float fixedDeltaTime)
	{
		ArgumentNullException.ThrowIfNull(world);
		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state) == false ||
		    state.BodiesByEntity.TryGetValue(entity, out var bodyState) == false ||
		    bodyState.Definition.MotionType != MotionType.Kinematic)
		{
			return false;
		}

		worldRotation = Normalize(worldRotation);
		state.BodyInterface.MoveKinematic(bodyState.BodyId, worldPosition, worldRotation, fixedDeltaTime);
		bodyState.KinematicMoveStep = state.StepCount;
		world.ApplyPhysicsWorldPose(entity, worldPosition, worldRotation);

		var updatedDefinition = bodyState.Definition with
		{
			Position = worldPosition,
			Rotation = worldRotation
		};
		bodyState.Definition = updatedDefinition;
		bodyState.SyncedTransformVersion = GetTransformVersion(world, entity);
		return true;
	}

	/// <summary>Casts a valid world ray up to a maximum distance.</summary>
	/// <remarks>The hit fraction is relative to <paramref name="maxDistance"/>. Invalid rays or distances return false.</remarks>
	public bool TryRaycast(
		World world,
		in global::WolfEngine.Mathematics.Ray ray,
		float maxDistance,
		out PhysicsRaycastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);
		hit = default;
		if (ray.IsValid == false || float.IsFinite(maxDistance) == false || maxDistance <= 0.0f)
		{
			return false;
		}

		return TryRaycast(world, ray.Origin, ray.Direction * maxDistance, out hit, layerMask, ignoredEntity);
	}

	/// <summary>
	/// Casts a ray using a direction displacement. The displacement length determines the maximum query distance.
	/// </summary>
	/// <remarks>Prefer the overload accepting <see cref="global::WolfEngine.Mathematics.Ray"/> and a max distance when available.</remarks>
	public bool TryRaycast(
		World world,
		Vector3 origin,
		Vector3 direction,
		out PhysicsRaycastHit hit,
		uint layerMask = uint.MaxValue,
		Entity ignoredEntity = default)
	{
		ArgumentNullException.ThrowIfNull(world);
		hit = default;

		if (direction.LengthSquared() <= 0.0f)
		{
			return false;
		}

		using (FrameProfiler.Instance.Measure("Physics.Query.Raycast"))
		{
			var state = EnsureWorldStateForQueries(world);
			using var objectLayerFilter = new PhysicsQueryObjectLayerFilter(layerMask);
			using var bodyFilter = new PhysicsQueryBodyFilter(GetIgnoredBodyId(state, ignoredEntity));
			var ray = new Ray(origin, direction);
			if (state.PhysicsSystem.NarrowPhaseQuery.CastRay(
				    ray,
				    out var rayHit,
				    _broadPhaseLayerFilter,
				    objectLayerFilter,
				    bodyFilter) == false)
			{
				return false;
			}

			if (TryCreateBodyQueryHit(state, rayHit.BodyID, out var entity, out var isSensor, out var layer) == false)
			{
				return false;
			}

			var point = origin + direction * rayHit.Fraction;
			var bodyShape = state.BodyInterface.GetTransformedShape(state.PhysicsSystem.BodyLockInterfaceNoLock, rayHit.BodyID);
			var subShapeId = new SubShapeID(rayHit.subShapeID2);
			var normal = NormalizeDirection(bodyShape.GetWorldSpaceSurfaceNormal(subShapeId, point));
			hit = new PhysicsRaycastHit(entity, point, normal, rayHit.Fraction, isSensor, layer, rayHit.Fraction * direction.Length(), rayHit.subShapeID2);
			return true;
		}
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
		ArgumentNullException.ThrowIfNull(world);
		hit = default;

		if (direction.LengthSquared() <= 0.0f)
		{
			return false;
		}

		using (FrameProfiler.Instance.Measure("Physics.Query.CastCapsule"))
		{
			var state = EnsureWorldStateForQueries(world);
			var queryShapeDefinition = CreateCapsuleShapeDefinition(capsule, Vector3.One) with { Center = Vector3.Zero };
			var shapeHandle = CreateShape(queryShapeDefinition);
			try
			{
				var normalizedRotation = Normalize(rotation);
				var centerOffset = Vector3.Transform(capsule.Center, normalizedRotation);
				var shapeTransform = Matrix4x4.CreateFromQuaternion(normalizedRotation) *
				                     Matrix4x4.CreateTranslation(position + centerOffset);
				using var objectLayerFilter = new PhysicsQueryObjectLayerFilter(layerMask);
				using var bodyFilter = new PhysicsQueryBodyFilter(GetIgnoredBodyId(state, ignoredEntity));
				var hits = new List<ShapeCastResult>(capacity: 8);
				// JoltPhysicsSharp reads query transforms in Jolt's column-vector layout, so the System.Numerics
				// transform is transposed; passed as-is, its translation is lost and the query runs at the origin.
				// CastShape takes no scale (the shape is built at scale 1), and a zero base offset keeps results in
				// world space. The hit fraction is already relative to the cast direction.
				var baseOffset = Vector3.Zero;
				if (state.PhysicsSystem.NarrowPhaseQuery.CastShape(
					    shapeHandle.Shape,
					    Matrix4x4.Transpose(shapeTransform),
					    direction,
					    baseOffset,
					    CollisionCollectorType.ClosestHit,
					    hits,
					    _broadPhaseLayerFilter,
					    objectLayerFilter,
					    bodyFilter,
					    _shapeFilter) == false ||
				    hits.Count == 0)
				{
					return false;
				}

				var shapeHit = hits[0];
				if (TryCreateBodyQueryHit(state, shapeHit.BodyID2, out var entity, out var isSensor, out var layer) == false)
				{
					return false;
				}

				hit = new PhysicsShapeCastHit(
					entity,
					shapeHit.ContactPointOn2,
					-NormalizeDirection(shapeHit.PenetrationAxis),
					Math.Clamp(shapeHit.Fraction, 0.0f, 1.0f),
					shapeHit.PenetrationDepth,
					isSensor,
					layer,
					Math.Clamp(shapeHit.Fraction, 0.0f, 1.0f) * direction.Length(),
					shapeHit.SubShapeID2.Value);
				return true;
			}
			finally
			{
				shapeHandle.Dispose();
			}
		}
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
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(hits);
		hits.Clear();

		using (FrameProfiler.Instance.Measure("Physics.Query.OverlapCapsule"))
		{
			var state = EnsureWorldStateForQueries(world);
			var queryShapeDefinition = CreateCapsuleShapeDefinition(capsule, Vector3.One) with { Center = Vector3.Zero };
			var shapeHandle = CreateShape(queryShapeDefinition);
			try
			{
				var normalizedRotation = Normalize(rotation);
				var centerOffset = Vector3.Transform(capsule.Center, normalizedRotation);
				var shapeTransform = Matrix4x4.CreateFromQuaternion(normalizedRotation) *
				                     Matrix4x4.CreateTranslation(position + centerOffset);
				var baseOffset = Vector3.Zero;
				using var objectLayerFilter = new PhysicsQueryObjectLayerFilter(layerMask);
				using var bodyFilter = new PhysicsQueryBodyFilter(GetIgnoredBodyId(state, ignoredEntity));
				var overlapHits = new List<CollideShapeResult>(capacity: 8);
				// Transposed into Jolt's layout, like the cast above. The scale argument comes before the transform.
				if (state.PhysicsSystem.NarrowPhaseQuery.CollideShape(
					    shapeHandle.Shape,
					    QueryShapeScale,
					    Matrix4x4.Transpose(shapeTransform),
					    baseOffset,
					    CollisionCollectorType.AllHit,
					    overlapHits,
					    _broadPhaseLayerFilter,
					    objectLayerFilter,
					    bodyFilter,
					    _shapeFilter) == false)
				{
					return 0;
				}

				for (var i = 0; i < overlapHits.Count; i++)
				{
					var overlapHit = overlapHits[i];
					if (TryCreateBodyQueryHit(state, overlapHit.BodyID2, out var entity, out var isSensor, out var layer) == false)
					{
						continue;
					}

					hits.Add(new PhysicsOverlapHit(
						entity,
						overlapHit.ContactPointOn2,
						-NormalizeDirection(overlapHit.PenetrationAxis),
						overlapHit.PenetrationDepth,
						isSensor,
						layer,
						overlapHit.SubShapeID2.Value));
				}

				return hits.Count;
			}
			finally
			{
				shapeHandle.Dispose();
			}
		}
	}

	public IReadOnlyList<PhysicsContactEvent> GetContactEvents(World world)
	{
		ArgumentNullException.ThrowIfNull(world);
		return PhysicsWorldRegistry.TryGetWorldState(world, out var state) ? state.ContactEvents : Array.Empty<PhysicsContactEvent>();
	}

	public bool TrySampleTerrainHeight(World world, Vector3 worldPosition, out float height, out Entity terrainEntity)
	{
		if (TrySampleTerrainSurface(world, worldPosition, out var sample))
		{
			height = sample.Point.Y;
			terrainEntity = sample.Entity;
			return true;
		}

		height = 0.0f;
		terrainEntity = default;
		return false;
	}

	public bool TrySampleTerrainNormal(World world, Vector3 worldPosition, out Vector3 normal, out Entity terrainEntity)
	{
		if (TrySampleTerrainSurface(world, worldPosition, out var sample))
		{
			normal = sample.Normal;
			terrainEntity = sample.Entity;
			return true;
		}

		normal = Vector3.UnitY;
		terrainEntity = default;
		return false;
	}

	public bool TrySampleTerrainSurface(World world, Vector3 worldPosition, out TerrainSurfaceSample sample)
	{
		ArgumentNullException.ThrowIfNull(world);
		sample = default;
		var foundHit = false;
		var bestPoint = Vector3.Zero;
		var bestNormal = Vector3.UnitY;
		var bestEntity = default(Entity);
		foreach (var entry in world.View<WorldTransform, TerrainComponent>())
		{
			if (world.TryGetWorldPoseAndScale(entry.Entity, out _, out _, out _) == false)
			{
				continue;
			}

			var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(world, entry.Entity);
			if (runtime.EnsureBuilt(entry.Second) == false ||
			    runtime.TrySampleSurface(entry.First.LocalToWorld, worldPosition, out var point, out var normal) == false)
			{
				continue;
			}

			if (foundHit && point.Y <= bestPoint.Y)
			{
				continue;
			}

			foundHit = true;
			bestPoint = point;
			bestNormal = normal;
			bestEntity = entry.Entity;
		}

		if (foundHit == false)
		{
			return false;
		}

		sample = new TerrainSurfaceSample(bestEntity, bestPoint, bestNormal);
		return true;
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		DisposeQueries();
		_broadPhaseLayerFilter.Dispose();
		_shapeFilter.Dispose();
		lock (_sensorCallbacksLock)
		{
			_disposed = true;
			_sensorCallbacks.Clear();
		}
		PhysicsWorldRegistry.ReleaseOwner();
	}

	private void DispatchSensorCallbacks(World world, PhysicsWorldState state)
	{
		IPhysicsSensorCallbackRegistration[] registrations;
		lock (_sensorCallbacksLock)
		{
			if (_sensorCallbacks.Count == 0 || state.ContactEvents.Count == 0)
			{
				return;
			}

			registrations = _sensorCallbacks.ToArray();
		}

		foreach (var contactEvent in state.ContactEvents)
		{
			var entityAIsSensor = state.BodiesByEntity.TryGetValue(contactEvent.EntityA, out var bodyA) && bodyA.Definition.IsSensor;
			var entityBIsSensor = state.BodiesByEntity.TryGetValue(contactEvent.EntityB, out var bodyB) && bodyB.Definition.IsSensor;
			if (entityAIsSensor == false && entityBIsSensor == false)
			{
				continue;
			}

			foreach (var registration in registrations)
			{
				if (entityAIsSensor)
				{
					registration.TryDispatch(world, contactEvent.EntityA, contactEvent.EntityB, contactEvent);
				}

				if (entityBIsSensor)
				{
					registration.TryDispatch(world, contactEvent.EntityB, contactEvent.EntityA, contactEvent);
				}
			}
		}
	}

	internal void UnregisterSensorCallback(IPhysicsSensorCallbackRegistration registration)
	{
		lock (_sensorCallbacksLock)
		{
			_sensorCallbacks.Remove(registration);
		}
	}

	internal int GetTrackedWorldCount() => PhysicsWorldRegistry.TryGetWorldStateCount(out var count) ? count : 0;

	internal int GetTrackedBodyCount(World world)
	{
		return PhysicsWorldRegistry.TryGetWorldState(world, out var state) ? state.BodiesByEntity.Count : 0;
	}

	internal bool TryGetBodyMotionType(World world, Entity entity, out MotionType motionType)
	{
		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state) &&
		    state.BodiesByEntity.TryGetValue(entity, out var bodyState))
		{
			motionType = state.BodyInterface.GetMotionType(bodyState.BodyId);
			return true;
		}

		motionType = MotionType.Static;
		return false;
	}

	internal bool TryGetTrackedBodyId(World world, Entity entity, out BodyID bodyId)
	{
		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state) &&
		    state.BodiesByEntity.TryGetValue(entity, out var bodyState))
		{
			bodyId = bodyState.BodyId;
			return true;
		}

		bodyId = BodyID.Invalid;
		return false;
	}

	/// <summary>
	/// Brings the physics bodies up to date with their entities: creates bodies for new colliders, removes stale
	/// ones, and applies changes to the rest. Checking a body for changes means comparing its collider, rigidbody
	/// and filter against what was last applied, which adds up across a scene. With
	/// <paramref name="movedBodiesOnly"/>, only bodies the world recorded as moved are checked, so the cost follows
	/// what changed rather than the size of the scene. Queries use that: they see anything moved or removed since
	/// the last step, while other edits, such as a collider's size, reach them on the next physics step.
	/// </summary>
	private static void SynchronizeBodies(World world, PhysicsWorldState state, float fixedDeltaTime, bool movedBodiesOnly = false)
	{
		using (FrameProfiler.Instance.Measure("Physics.SyncBodies"))
		{
			var changed = false;
			var bodiesToRemove = new List<Entity>();
			var totalColliderCount = world.GetEnabledComponentCount<BoxCollider>() +
			                         world.GetEnabledComponentCount<SphereCollider>() +
			                         world.GetEnabledComponentCount<CapsuleCollider>() +
			                         world.GetEnabledComponentCount<MeshCollider>() +
			                         world.GetEnabledComponentCount<TerrainComponent>();

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.ApplyChanges"))
			{
				// Always drained, so a full sync also clears what it has just covered.
				world.TrackTransformChanges();
				var movedEntities = state.MovedEntitiesScratch;
				var movedEntitiesComplete = world.DrainTransformChanges(movedEntities);

				// More bodies than colliders means some collider went away, and only checking every body finds which.
				var checkEveryBody = movedBodiesOnly == false ||
				                     movedEntitiesComplete == false ||
				                     state.BodiesByEntity.Count > totalColliderCount;
				if (checkEveryBody)
				{
					foreach (var entry in state.BodiesByEntity)
					{
						SyncBody(world, state, entry.Key, entry.Value, fixedDeltaTime, movedBodiesOnly, bodiesToRemove);
					}
				}
				else
				{
					var visited = state.MovedEntitiesVisitedScratch;
					visited.Clear();
					for (var i = 0; i < movedEntities.Count; i++)
					{
						var entity = movedEntities[i];
						if (visited.Add(entity) && state.BodiesByEntity.TryGetValue(entity, out var bodyState))
						{
							SyncBody(world, state, entity, bodyState, fixedDeltaTime, movedBodiesOnly, bodiesToRemove);
						}
					}
				}
			}

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.Remove"))
			{
				for (var i = 0; i < bodiesToRemove.Count; i++)
				{
					RemoveBody(state, bodiesToRemove[i]);
					changed = true;
				}
			}

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.CreateBox"))
			{
				if (state.LastBoxColliderCount != world.GetEnabledComponentCount<BoxCollider>() ||
				    state.BodiesByEntity.Count < totalColliderCount)
				{
					CreateBodiesForView(world, state, world.View<BoxCollider>(), ref changed);
				}

				state.LastBoxColliderCount = world.GetEnabledComponentCount<BoxCollider>();
			}

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.CreateSphere"))
			{
				if (state.LastSphereColliderCount != world.GetEnabledComponentCount<SphereCollider>() ||
				    state.BodiesByEntity.Count < totalColliderCount)
				{
					CreateBodiesForView(world, state, world.View<SphereCollider>(), ref changed);
				}

				state.LastSphereColliderCount = world.GetEnabledComponentCount<SphereCollider>();
			}

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.CreateCapsule"))
			{
				if (state.LastCapsuleColliderCount != world.GetEnabledComponentCount<CapsuleCollider>() ||
				    state.BodiesByEntity.Count < totalColliderCount)
				{
					CreateBodiesForView(world, state, world.View<CapsuleCollider>(), ref changed);
				}

				state.LastCapsuleColliderCount = world.GetEnabledComponentCount<CapsuleCollider>();
			}

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.CreateMesh"))
			{
				if (state.LastMeshColliderCount != world.GetEnabledComponentCount<MeshCollider>() ||
				    state.BodiesByEntity.Count < totalColliderCount)
				{
					CreateBodiesForView(world, state, world.View<MeshCollider>(), ref changed);
				}

				state.LastMeshColliderCount = world.GetEnabledComponentCount<MeshCollider>();
			}

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.CreateTerrain"))
			{
				if (state.LastTerrainColliderCount != world.GetEnabledComponentCount<TerrainComponent>() ||
				    state.BodiesByEntity.Count < totalColliderCount)
				{
					CreateBodiesForView(world, state, world.View<TerrainComponent>(), ref changed);
				}

				state.LastTerrainColliderCount = world.GetEnabledComponentCount<TerrainComponent>();
			}

			if (changed)
			{
				using (FrameProfiler.Instance.Measure("Physics.SyncBodies.OptimizeBroadPhase"))
				{
					state.PhysicsSystem.OptimizeBroadPhase();
				}
			}
		}
	}

	private static void SyncBody(
		World world,
		PhysicsWorldState state,
		Entity entity,
		PhysicsBodyState bodyState,
		float fixedDeltaTime,
		bool movedBodiesOnly,
		List<Entity> bodiesToRemove)
	{
		if (bodyState.Owner != PhysicsBodyOwner.Rigidbody)
		{
			return;
		}

		var transformMoved = HasTransformMoved(world, entity, bodyState);
		if (movedBodiesOnly && transformMoved == false && IsLocalTransformDirty(world, entity) == false)
		{
			return;
		}

		var currentDefinition = CreateDefinition(world, entity, bodyState.Definition, transformMoved);
		if (currentDefinition is null || RequiresBodyRecreation(bodyState.Definition, currentDefinition.Value))
		{
			bodiesToRemove.Add(entity);
			return;
		}

		ApplyBodyChanges(state, bodyState, currentDefinition.Value, fixedDeltaTime);
		bodyState.SyncedTransformVersion = GetTransformVersion(world, entity);
	}

	private static void CreateBodiesForView<TCollider>(
		World world,
		PhysicsWorldState state,
		View<TCollider> view,
		ref bool changed)
		where TCollider : struct, IEntityComponent
	{
		foreach (var entry in view)
		{
			var entity = entry.Entity;
			if (world.IsAlive(entity) == false || state.BodiesByEntity.ContainsKey(entity))
			{
				continue;
			}

			var definition = CreateDefinition(world, entity);
			if (definition is null)
			{
				continue;
			}

			CreateBody(state, entity, definition.Value, PhysicsBodyOwner.Rigidbody);
			state.BodiesByEntity[entity].SyncedTransformVersion = GetTransformVersion(world, entity);
			changed = true;
		}
	}

	private static PhysicsBodyDefinition? CreateDefinition(
		World world,
		Entity entity,
		PhysicsBodyDefinition? previousDefinition = null,
		bool transformMoved = false)
	{
		if (world.IsAlive(entity) == false || TryGetColliderKind(world, entity, out var colliderKind) == false)
		{
			return null;
		}

		if (world.IsEffectivelyEnabled<Vehicle>(entity))
		{
			return null;
		}

		var isTerrainCollider = colliderKind == PhysicsColliderKind.Terrain;
		var hasRigidbody = isTerrainCollider == false && world.HasComponent<Rigidbody>(entity);
		var rigidbody = hasRigidbody ? world.GetComponent<Rigidbody>(entity) : CreateStaticFallback();
		var collisionFilter = world.HasComponent<CollisionFilter>(entity)
			? world.GetComponent<CollisionFilter>(entity)
			: CollisionFilter.CreateDefault();
		var transformDirty = world.HasComponent<LocalTransform>(entity) && world.GetComponent<LocalTransform>(entity).IsDirty;
		var rigidbodyChanged = HasRigidbodyChanged(previousDefinition, hasRigidbody, rigidbody);
		var shapeChanged = HasShapeChanged(world, entity, colliderKind);
		var collisionFilterChanged = HasCollisionFilterChanged(world, entity, colliderKind, collisionFilter);
		if (previousDefinition is { } cachedDefinition &&
		    transformDirty == false &&
		    transformMoved == false &&
		    rigidbodyChanged == false &&
		    shapeChanged == false &&
		    collisionFilterChanged == false)
		{
			return cachedDefinition;
		}

		var worldPosition = Vector3.Zero;
		var worldRotation = Quaternion.Identity;
		var worldScale = Vector3.One;
		world.TryGetWorldPoseAndScale(entity, out worldPosition, out worldRotation, out worldScale);

		if (colliderKind == PhysicsColliderKind.Mesh &&
		    IsMeshColliderBodySupported(hasRigidbody, rigidbody) == false)
		{
			return null;
		}

		if (TryCreateShapeDefinition(world, entity, colliderKind, worldScale, collisionFilter, out var shapeDefinition) == false)
		{
			return null;
		}

		CacheRigidbodyState(world, entity, hasRigidbody, rigidbody);

		return new PhysicsBodyDefinition(
			shapeDefinition,
			worldPosition,
			Normalize(worldRotation),
			rigidbody.LinearVelocity,
			rigidbody.AngularVelocity,
			rigidbody.Mass,
			rigidbody.GravityFactor,
			rigidbody.StartActivated,
			rigidbody.AllowSleeping,
			rigidbody.UseManifoldReduction,
			rigidbody.IsSensor,
			ClampLayer(collisionFilter.Layer),
			collisionFilter.CollidesWith,
			GetMotionType(hasRigidbody, rigidbody));
	}

	private static bool TryCreateShapeDefinition(
		World world,
		Entity entity,
		PhysicsColliderKind colliderKind,
		Vector3 worldScale,
		CollisionFilter collisionFilter,
		out PhysicsShapeDefinition shapeDefinition)
	{
		if (colliderKind == PhysicsColliderKind.Box)
		{
			ref var collider = ref world.GetComponent<BoxCollider>(entity);
			UpdateBoxColliderCache(ref collider, worldScale, collisionFilter);
			shapeDefinition = PhysicsShapeDefinition.CreateBox(collider.CachedScaledHalfExtents, collider.CachedScaledCenter);
			return true;
		}

		if (colliderKind == PhysicsColliderKind.Capsule)
		{
			ref var collider = ref world.GetComponent<CapsuleCollider>(entity);
			UpdateCapsuleColliderCache(ref collider, worldScale, collisionFilter);
			shapeDefinition = PhysicsShapeDefinition.CreateCapsule(collider.CachedScaledHalfHeight, collider.CachedScaledRadius, collider.CachedScaledCenter);
			return true;
		}

		if (colliderKind == PhysicsColliderKind.Sphere)
		{
			ref var collider = ref world.GetComponent<SphereCollider>(entity);
			UpdateSphereColliderCache(ref collider, worldScale, collisionFilter);
			shapeDefinition = PhysicsShapeDefinition.CreateSphere(collider.CachedScaledRadius, collider.CachedScaledCenter);
			return true;
		}

		if (colliderKind == PhysicsColliderKind.Mesh)
		{
			ref var collider = ref world.GetComponent<MeshCollider>(entity);
			if (collider.TryValidate() == false)
			{
				shapeDefinition = default;
				return false;
			}

			UpdateMeshColliderCache(ref collider, collisionFilter);
			shapeDefinition = PhysicsShapeDefinition.CreateMesh(collider.Mesh!, SanitizeMeshScale(worldScale));
			return true;
		}

		if (colliderKind == PhysicsColliderKind.Terrain)
		{
			ref var terrain = ref world.GetComponent<TerrainComponent>(entity);
			var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(world, entity);
			if (runtime.EnsureBuilt(terrain) == false)
			{
				shapeDefinition = default;
				return false;
			}

			if (runtime.HeightSampleWidth != runtime.HeightSampleHeight)
			{
				LogTerrainHeightfieldRequirement(entity, ref terrain, runtime, "Terrain heightfield physics requires a square heightmap.");
				shapeDefinition = default;
				return false;
			}

			var terrainScale = SanitizeTerrainScale(worldScale);
			var sampleSpacing = new Vector3(
				runtime.SampleSpacing.X * terrainScale.X,
				runtime.ResolvedHeightScale * terrainScale.Y,
				runtime.SampleSpacing.Y * terrainScale.Z);
			var tiles = new PhysicsHeightfieldTile[runtime.Tiles.Count];
			for (var i = 0; i < tiles.Length; i++)
			{
				var tile = runtime.Tiles[i];
				if (tile.HeightSamples.IsEmpty)
				{
					shapeDefinition = default;
					return false;
				}

				var minCorner = runtime.TileLayout.GetTileMinCorner(tile.Coordinate);
				tiles[i] = new PhysicsHeightfieldTile(
					tile.HeightSamples.ToArray(),
					new Vector3(minCorner.X * terrainScale.X, 0.0f, minCorner.Y * terrainScale.Z),
					sampleSpacing,
					(uint)tile.SampleWidth);
			}

			if (tiles.Length == 0)
			{
				shapeDefinition = default;
				return false;
			}

			UpdateTerrainColliderCache(ref terrain, runtime.RuntimeVersion, collisionFilter);
			shapeDefinition = PhysicsShapeDefinition.CreateTerrain(tiles);
			return true;
		}

		shapeDefinition = default;
		return false;
	}

	private static PhysicsShapeDefinition CreateBoxShapeDefinition(BoxCollider collider, Vector3 worldScale)
	{
		var halfExtents = Vector3.Max(new Vector3(0.001f), Multiply(collider.HalfExtents, worldScale));
		var center = Multiply(collider.Center, worldScale);
		return PhysicsShapeDefinition.CreateBox(halfExtents, center);
	}

	private static PhysicsShapeDefinition CreateCapsuleShapeDefinition(CapsuleCollider collider, Vector3 worldScale)
	{
		var halfHeight = MathF.Max(0.001f, MathF.Abs(collider.HalfHeight * worldScale.Y));
		var radiusScale = MathF.Max(MathF.Abs(worldScale.X), MathF.Abs(worldScale.Z));
		var radius = MathF.Max(0.001f, MathF.Abs(collider.Radius * radiusScale));
		var center = Multiply(collider.Center, worldScale);
		return PhysicsShapeDefinition.CreateCapsule(halfHeight, radius, center);
	}

	internal static void CreateBody(PhysicsWorldState state, Entity entity, PhysicsBodyDefinition definition, PhysicsBodyOwner owner)
	{
		var shapeHandle = CreateShape(definition.Shape);
		using var bodySettings = new BodyCreationSettings(
			shapeHandle.Shape,
			definition.Position,
			definition.Rotation,
			definition.MotionType,
			new ObjectLayer(definition.Layer));
		bodySettings.LinearVelocity = definition.LinearVelocity;
		bodySettings.AngularVelocity = definition.AngularVelocity;
		bodySettings.GravityFactor = definition.GravityFactor;
		bodySettings.AllowSleeping = definition.AllowSleeping;
		bodySettings.UseManifoldReduction = definition.UseManifoldReduction;
		bodySettings.IsSensor = definition.IsSensor;
		if (definition.MotionType != MotionType.Static)
		{
			bodySettings.OverrideMassProperties = OverrideMassProperties.CalculateInertia;
			bodySettings.MassPropertiesOverride = new MassProperties
			{
				Mass = MathF.Max(0.001f, definition.Mass)
			};
		}

		var bodyId = state.BodyInterface.CreateAndAddBody(
			bodySettings,
			definition.StartActivated ? Activation.Activate : Activation.DontActivate);
		var bodyState = new PhysicsBodyState(entity, bodyId, definition, shapeHandle.BaseShape, shapeHandle.TranslatedShape, owner);
		state.BodiesByEntity.Add(entity, bodyState);
		state.BodiesByBodyId.Add(bodyId, bodyState);
	}

	internal static void RemoveBody(PhysicsWorldState state, Entity entity)
	{
		if (state.BodiesByEntity.Remove(entity, out var bodyState))
		{
			state.BodiesByBodyId.Remove(bodyState.BodyId);
			state.BodyInterface.RemoveAndDestroyBody(bodyState.BodyId);
			bodyState.Dispose();
		}
	}

	private static void ApplyBodyChanges(
		PhysicsWorldState state,
		PhysicsBodyState bodyState,
		PhysicsBodyDefinition currentDefinition,
		float fixedDeltaTime)
	{
		var previousDefinition = bodyState.Definition;
		var bodyId = bodyState.BodyId;
		var activation = currentDefinition.StartActivated ? Activation.Activate : Activation.DontActivate;

		if (previousDefinition.Position != currentDefinition.Position ||
		    previousDefinition.Rotation != currentDefinition.Rotation)
		{
			// Do not interpolate across authored transform changes.
			bodyState.Interpolation.Invalidate();
			if (currentDefinition.MotionType == MotionType.Kinematic && fixedDeltaTime > 0.0f)
			{
				state.BodyInterface.MoveKinematic(
					bodyId,
					currentDefinition.Position,
					currentDefinition.Rotation,
					fixedDeltaTime);
				bodyState.KinematicMoveStep = state.StepCount;
			}
			else
			{
				state.BodyInterface.SetPositionAndRotationWhenChanged(
					bodyId,
					currentDefinition.Position,
					currentDefinition.Rotation,
					activation);
			}
		}

		// A kinematic move's velocity only belongs to the step it was queued for. Once that step has run, the body
		// would otherwise keep flying past its target.
		var kinematicMoveFinished = bodyState.KinematicMoveStep >= 0 && bodyState.KinematicMoveStep < state.StepCount;
		if (kinematicMoveFinished)
		{
			bodyState.KinematicMoveStep = -1;
		}

		if (kinematicMoveFinished ||
		    previousDefinition.LinearVelocity != currentDefinition.LinearVelocity ||
		    previousDefinition.AngularVelocity != currentDefinition.AngularVelocity)
		{
			state.BodyInterface.SetLinearAndAngularVelocity(
				bodyId,
				currentDefinition.LinearVelocity,
				currentDefinition.AngularVelocity);
		}

		if (MathF.Abs(previousDefinition.GravityFactor - currentDefinition.GravityFactor) > 0.0001f)
		{
			state.BodyInterface.SetGravityFactor(bodyId, currentDefinition.GravityFactor);
		}

		if (previousDefinition.AllowSleeping != currentDefinition.AllowSleeping)
		{
			if (currentDefinition.AllowSleeping == false)
			{
				state.BodyInterface.ResetSleepTimer(bodyId);
				state.BodyInterface.ActivateBody(bodyId);
			}
		}

		if (previousDefinition.UseManifoldReduction != currentDefinition.UseManifoldReduction)
		{
			state.BodyInterface.SetUseManifoldReduction(bodyId, currentDefinition.UseManifoldReduction);
		}

		if (previousDefinition.IsSensor != currentDefinition.IsSensor)
		{
			state.BodyInterface.SetIsSensor(bodyId, currentDefinition.IsSensor);
		}

		if (previousDefinition.Layer != currentDefinition.Layer)
		{
			state.BodyInterface.SetObjectLayer(bodyId, new ObjectLayer(currentDefinition.Layer));
		}

		if (previousDefinition.StartActivated != currentDefinition.StartActivated)
		{
			if (currentDefinition.StartActivated)
			{
				state.BodyInterface.ActivateBody(bodyId);
			}
			else
			{
				state.BodyInterface.DeactivateBody(bodyId);
			}
		}

		bodyState.Definition = currentDefinition;
	}

	private static void SyncDynamicBodiesBackToWorld(World world, PhysicsWorldState state)
	{
		using (FrameProfiler.Instance.Measure("Physics.SyncBack"))
		{
			var changedPoses = new List<PhysicsWorldPoseSyncItem>();
			foreach (var pair in state.BodiesByEntity)
			{
				var bodyState = pair.Value;
				if (bodyState.Definition.MotionType != MotionType.Dynamic || world.HasComponent<LocalTransform>(pair.Key) == false)
				{
					continue;
				}

				Vector3 position;
				Quaternion rotation;
				using (FrameProfiler.Instance.Measure("Physics.SyncBack.ReadPose"))
				{
					position = state.BodyInterface.GetPosition(bodyState.BodyId);
					rotation = Normalize(state.BodyInterface.GetRotation(bodyState.BodyId));
				}

				var worldPosition = position;
				if (bodyState.Owner == PhysicsBodyOwner.Vehicle &&
				    state.VehiclesByEntity.TryGetValue(pair.Key, out var vehicleState))
				{
					worldPosition = vehicleState.Definition.GetEntityPosition(position, rotation);
				}

				var linearVelocity = bodyState.Definition.LinearVelocity;
				var angularVelocity = bodyState.Definition.AngularVelocity;
				var interpolation = RigidbodyInterpolation.None;
				if (world.HasComponent<Rigidbody>(pair.Key))
				{
					using (FrameProfiler.Instance.Measure("Physics.SyncBack.ReadVelocity"))
					{
						ref var rigidbody = ref world.GetComponent<Rigidbody>(pair.Key);
						rigidbody.LinearVelocity = state.BodyInterface.GetLinearVelocity(bodyState.BodyId);
						rigidbody.AngularVelocity = state.BodyInterface.GetAngularVelocity(bodyState.BodyId);
						linearVelocity = rigidbody.LinearVelocity;
						angularVelocity = rigidbody.AngularVelocity;
						interpolation = rigidbody.Interpolation;
						CacheRigidbodyState(ref rigidbody);
					}
				}

				bodyState.Interpolation.PushSample(worldPosition, rotation, linearVelocity, angularVelocity);

				if (interpolation == RigidbodyInterpolation.None &&
				    HasWorldPoseChanged(bodyState.Definition.Position, bodyState.Definition.Rotation, position, rotation))
				{
					changedPoses.Add(new PhysicsWorldPoseSyncItem(pair.Key, worldPosition, rotation));
				}

				bodyState.Definition = bodyState.Definition with
				{
					Position = position,
					Rotation = rotation,
					LinearVelocity = linearVelocity,
					AngularVelocity = angularVelocity
				};
			}

			if (changedPoses.Count > 0)
			{
				using (FrameProfiler.Instance.Measure("Physics.SyncBack.WritePose"))
				{
					world.ApplyPhysicsWorldPoses(changedPoses);
				}
			}
		}
	}

	private static void ApplyInterpolatedPoses(World world, PhysicsWorldState state)
	{
		var alpha = state.InterpolationClock.Alpha;
		var timeSinceLastStep = state.InterpolationClock.TimeSinceLastStep;
		var changedPoses = state.InterpolationPoseBuffer;
		changedPoses.Clear();

		foreach (var pair in state.BodiesByEntity)
		{
			var bodyState = pair.Value;
			if (bodyState.Definition.MotionType != MotionType.Dynamic ||
			    bodyState.Interpolation.HasHistory == false ||
			    world.IsAlive(pair.Key) == false ||
			    world.HasComponent<Rigidbody>(pair.Key) == false ||
			    world.HasComponent<LocalTransform>(pair.Key) == false)
			{
				continue;
			}

			var interpolation = world.GetComponent<Rigidbody>(pair.Key).Interpolation;
			if (interpolation == RigidbodyInterpolation.None)
			{
				continue;
			}

			// Preserve authored changes until the simulation consumes them.
			if (world.GetComponent<LocalTransform>(pair.Key).IsDirty)
			{
				continue;
			}

			bodyState.Interpolation.Evaluate(interpolation, alpha, timeSinceLastStep, out var position, out var rotation);
			if (bodyState.Interpolation.TryTrackAppliedPose(position, rotation) == false)
			{
				continue;
			}

			changedPoses.Add(new PhysicsWorldPoseSyncItem(pair.Key, position, rotation));
		}

		// Apply wheels with their chassis so parent transforms match this frame.
		VehicleSystem.CollectInterpolatedWheelPoses(world, state, alpha, timeSinceLastStep, changedPoses);

		if (changedPoses.Count > 0)
		{
			using (FrameProfiler.Instance.Measure("Physics.Interpolate.WritePose"))
			{
				world.ApplyPhysicsWorldPoses(changedPoses);
			}
		}
	}

	private static bool TryCreateBodyQueryHit(
		PhysicsWorldState state,
		BodyID bodyId,
		out Entity entity,
		out bool isSensor,
		out uint layer)
	{
		if (state.BodiesByBodyId.TryGetValue(bodyId, out var bodyState))
		{
			entity = bodyState.Entity;
			isSensor = bodyState.Definition.IsSensor;
			layer = bodyState.Definition.Layer;
			return true;
		}

		entity = default;
		isSensor = false;
		layer = CollisionFilter.DefaultLayer;
		return false;
	}

	private static BodyID GetIgnoredBodyId(PhysicsWorldState state, Entity ignoredEntity)
	{
		if (ignoredEntity.IsValid == false)
		{
			return BodyID.Invalid;
		}

		if (state.BodiesByEntity.TryGetValue(ignoredEntity, out var ignoredBodyState))
		{
			return ignoredBodyState.BodyId;
		}

		if (state.CharactersByEntity.TryGetValue(ignoredEntity, out var ignoredCharacter))
		{
			return ignoredCharacter.Character.InnerBodyID;
		}

		return BodyID.Invalid;
	}

	/// <summary>
	/// Whether a static or kinematic body's entity moved since the body last matched it. This catches moves the
	/// transform system has already resolved, which clears <see cref="LocalTransform.IsDirty"/> before the next fixed
	/// step whenever the move happened in a frame update.
	/// </summary>
	/// <remarks>
	/// Dynamic bodies are posed by the simulation, and their own pose writes and render interpolation also change the
	/// entity's world transform, so only an unresolved authored change moves them.
	/// </remarks>
	private static bool HasTransformMoved(World world, Entity entity, PhysicsBodyState bodyState)
	{
		if (bodyState.Definition.MotionType == MotionType.Dynamic)
		{
			return false;
		}

		return GetTransformVersion(world, entity) != bodyState.SyncedTransformVersion;
	}

	/// <summary>Whether its local transform was set since the transform pass last resolved it.</summary>
	private static bool IsLocalTransformDirty(World world, Entity entity)
	{
		return world.HasComponent<LocalTransform>(entity) && world.GetComponent<LocalTransform>(entity).IsDirty;
	}

	private static uint GetTransformVersion(World world, Entity entity)
	{
		return world.HasComponent<WorldTransform>(entity)
			? world.GetComponent<WorldTransform>(entity).Version
			: 0;
	}

	private static bool RequiresBodyRecreation(
		PhysicsBodyDefinition previousDefinition,
		PhysicsBodyDefinition currentDefinition)
	{
		return previousDefinition.MotionType != currentDefinition.MotionType ||
		       previousDefinition.Shape != currentDefinition.Shape;
	}

	private static MotionType GetMotionType(bool hasRigidbody, Rigidbody rigidbody)
	{
		if (hasRigidbody == false)
		{
			return MotionType.Static;
		}

		return rigidbody.BodyType switch
		{
			RigidbodyBodyType.Static => MotionType.Static,
			RigidbodyBodyType.Kinematic => MotionType.Kinematic,
			_ => MotionType.Dynamic
		};
	}

	private static Rigidbody CreateStaticFallback()
	{
		var rigidbody = Rigidbody.CreateDefault();
		rigidbody.BodyType = RigidbodyBodyType.Static;
		rigidbody.StartActivated = false;
		return rigidbody;
	}

	private static bool TryGetColliderKind(World world, Entity entity, out PhysicsColliderKind colliderKind)
	{
		if (world.IsEffectivelyEnabled<TerrainComponent>(entity))
		{
			colliderKind = PhysicsColliderKind.Terrain;
			return true;
		}

		if (world.IsEffectivelyEnabled<BoxCollider>(entity))
		{
			colliderKind = PhysicsColliderKind.Box;
			return true;
		}

		if (world.IsEffectivelyEnabled<SphereCollider>(entity))
		{
			colliderKind = PhysicsColliderKind.Sphere;
			return true;
		}

		if (world.IsEffectivelyEnabled<CapsuleCollider>(entity))
		{
			colliderKind = PhysicsColliderKind.Capsule;
			return true;
		}

		if (world.IsEffectivelyEnabled<MeshCollider>(entity))
		{
			colliderKind = PhysicsColliderKind.Mesh;
			return true;
		}

		colliderKind = default;
		return false;
	}

	private static bool HasRigidbodyChanged(PhysicsBodyDefinition? previousDefinition, bool hasRigidbody, Rigidbody rigidbody)
	{
		if (hasRigidbody == false)
		{
			return previousDefinition is { MotionType: not MotionType.Static };
		}

		return rigidbody.PhysicsCacheValid == false ||
		       rigidbody.CachedBodyType != rigidbody.BodyType ||
		       MathF.Abs(rigidbody.CachedMass - rigidbody.Mass) > 0.0001f ||
		       rigidbody.CachedLinearVelocity != rigidbody.LinearVelocity ||
		       rigidbody.CachedAngularVelocity != rigidbody.AngularVelocity ||
		       MathF.Abs(rigidbody.CachedGravityFactor - rigidbody.GravityFactor) > 0.0001f ||
		       rigidbody.CachedStartActivated != rigidbody.StartActivated ||
		       rigidbody.CachedAllowSleeping != rigidbody.AllowSleeping ||
		       rigidbody.CachedUseManifoldReduction != rigidbody.UseManifoldReduction ||
		       rigidbody.CachedIsSensor != rigidbody.IsSensor;
	}

	private static bool HasShapeChanged(World world, Entity entity, PhysicsColliderKind colliderKind)
	{
		if (colliderKind == PhysicsColliderKind.Terrain)
		{
			ref var terrain = ref world.GetComponent<TerrainComponent>(entity);
			var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(world, entity);
			runtime.EnsureBuilt(terrain);
			return terrain.PhysicsCacheValid == false ||
			       terrain.CachedRuntimeVersion != runtime.RuntimeVersion;
		}

		if (colliderKind == PhysicsColliderKind.Box)
		{
			ref var collider = ref world.GetComponent<BoxCollider>(entity);
			return collider.PhysicsCacheValid == false ||
			       collider.CachedHalfExtents != collider.HalfExtents ||
			       collider.CachedCenter != collider.Center;
		}

		if (colliderKind == PhysicsColliderKind.Sphere)
		{
			ref var collider = ref world.GetComponent<SphereCollider>(entity);
			return collider.PhysicsCacheValid == false ||
			       MathF.Abs(collider.CachedRadius - collider.Radius) > 0.0001f ||
			       collider.CachedCenter != collider.Center;
		}

		if (colliderKind == PhysicsColliderKind.Mesh)
		{
			ref var collider = ref world.GetComponent<MeshCollider>(entity);
			return collider.PhysicsCacheValid == false ||
			       collider.CachedMeshAssetId != collider.MeshAsset.NodeId ||
			       ReferenceEquals(collider.CachedMesh, collider.Mesh) == false;
		}

		ref var capsule = ref world.GetComponent<CapsuleCollider>(entity);
		return capsule.PhysicsCacheValid == false ||
		       MathF.Abs(capsule.CachedRadius - capsule.Radius) > 0.0001f ||
		       MathF.Abs(capsule.CachedHalfHeight - capsule.HalfHeight) > 0.0001f ||
		       capsule.CachedCenter != capsule.Center;
	}

	private static PhysicsShapeHandle CreateShape(PhysicsShapeDefinition definition)
	{
		Shape baseShape = definition.Kind switch
		{
			PhysicsColliderKind.Terrain => CreateTerrainShape(definition.TerrainTiles!),
			PhysicsColliderKind.Box => new BoxShape(definition.BoxHalfExtents),
			PhysicsColliderKind.Sphere => new SphereShape(definition.SphereRadius),
			PhysicsColliderKind.Capsule => new CapsuleShape(definition.CapsuleHalfHeight, definition.CapsuleRadius),
			PhysicsColliderKind.Mesh => CreateMeshShape(definition.Mesh!, definition.MeshScale),
			_ => throw new InvalidOperationException($"Unsupported physics shape kind '{definition.Kind}'.")
		};

		if (definition.Center == Vector3.Zero)
		{
			return new PhysicsShapeHandle(baseShape, null, baseShape);
		}

		var translatedShape = new RotatedTranslatedShape(definition.Center, Quaternion.Identity, baseShape);
		return new PhysicsShapeHandle(baseShape, translatedShape, translatedShape);
	}

	private static Vector3 Multiply(Vector3 left, Vector3 right)
	{
		return new Vector3(left.X * right.X, left.Y * right.Y, left.Z * right.Z);
	}

	private static Quaternion Normalize(Quaternion rotation)
	{
		return rotation.LengthSquared() > 0.0f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
	}

	private static Vector3 NormalizeDirection(Vector3 value)
	{
		return value.LengthSquared() > 0.0f ? Vector3.Normalize(value) : Vector3.UnitY;
	}

	private static uint ClampLayer(uint layer)
	{
		return layer <= CollisionFilter.MaxLayer ? layer : CollisionFilter.MaxLayer;
	}

	private static bool HasCollisionFilterChanged(
		World world,
		Entity entity,
		PhysicsColliderKind colliderKind,
		CollisionFilter collisionFilter)
	{
		var layer = ClampLayer(collisionFilter.Layer);
		return colliderKind switch
		{
			PhysicsColliderKind.Terrain => world.GetComponent<TerrainComponent>(entity).PhysicsCacheValid == false ||
			                               world.GetComponent<TerrainComponent>(entity).CachedLayer != layer ||
			                               world.GetComponent<TerrainComponent>(entity).CachedCollidesWith != collisionFilter.CollidesWith,
			PhysicsColliderKind.Box => world.GetComponent<BoxCollider>(entity).PhysicsCacheValid == false ||
			                           world.GetComponent<BoxCollider>(entity).CachedLayer != layer ||
			                           world.GetComponent<BoxCollider>(entity).CachedCollidesWith != collisionFilter.CollidesWith,
			PhysicsColliderKind.Sphere => world.GetComponent<SphereCollider>(entity).PhysicsCacheValid == false ||
			                              world.GetComponent<SphereCollider>(entity).CachedLayer != layer ||
			                              world.GetComponent<SphereCollider>(entity).CachedCollidesWith != collisionFilter.CollidesWith,
			PhysicsColliderKind.Capsule => world.GetComponent<CapsuleCollider>(entity).PhysicsCacheValid == false ||
			                               world.GetComponent<CapsuleCollider>(entity).CachedLayer != layer ||
			                               world.GetComponent<CapsuleCollider>(entity).CachedCollidesWith != collisionFilter.CollidesWith,
			PhysicsColliderKind.Mesh => world.GetComponent<MeshCollider>(entity).PhysicsCacheValid == false ||
			                            world.GetComponent<MeshCollider>(entity).CachedLayer != layer ||
			                            world.GetComponent<MeshCollider>(entity).CachedCollidesWith != collisionFilter.CollidesWith,
			_ => true
		};
	}

	private static void UpdateBoxColliderCache(ref BoxCollider collider, Vector3 worldScale, CollisionFilter collisionFilter)
	{
		collider.CachedHalfExtents = collider.HalfExtents;
		collider.CachedCenter = collider.Center;
		collider.CachedWorldScale = worldScale;
		collider.CachedScaledHalfExtents = Vector3.Max(new Vector3(0.001f), Multiply(collider.HalfExtents, worldScale));
		collider.CachedScaledCenter = Multiply(collider.Center, worldScale);
		collider.CachedLayer = ClampLayer(collisionFilter.Layer);
		collider.CachedCollidesWith = collisionFilter.CollidesWith;
		collider.PhysicsCacheValid = true;
	}

	private static void UpdateCapsuleColliderCache(ref CapsuleCollider collider, Vector3 worldScale, CollisionFilter collisionFilter)
	{
		collider.CachedRadius = collider.Radius;
		collider.CachedHalfHeight = collider.HalfHeight;
		collider.CachedCenter = collider.Center;
		collider.CachedWorldScale = worldScale;
		collider.CachedScaledHalfHeight = MathF.Max(0.001f, MathF.Abs(collider.HalfHeight * worldScale.Y));
		var radiusScale = MathF.Max(MathF.Abs(worldScale.X), MathF.Abs(worldScale.Z));
		collider.CachedScaledRadius = MathF.Max(0.001f, MathF.Abs(collider.Radius * radiusScale));
		collider.CachedScaledCenter = Multiply(collider.Center, worldScale);
		collider.CachedLayer = ClampLayer(collisionFilter.Layer);
		collider.CachedCollidesWith = collisionFilter.CollidesWith;
		collider.PhysicsCacheValid = true;
	}

	private static void UpdateSphereColliderCache(ref SphereCollider collider, Vector3 worldScale, CollisionFilter collisionFilter)
	{
		collider.CachedRadius = collider.Radius;
		collider.CachedCenter = collider.Center;
		var radiusScale = MathF.Max(MathF.Abs(worldScale.X), MathF.Max(MathF.Abs(worldScale.Y), MathF.Abs(worldScale.Z)));
		collider.CachedScaledRadius = MathF.Max(0.001f, MathF.Abs(collider.Radius) * radiusScale);
		collider.CachedScaledCenter = Multiply(collider.Center, worldScale);
		collider.CachedLayer = ClampLayer(collisionFilter.Layer);
		collider.CachedCollidesWith = collisionFilter.CollidesWith;
		collider.PhysicsCacheValid = true;
	}

	private static void UpdateMeshColliderCache(ref MeshCollider collider, CollisionFilter collisionFilter)
	{
		collider.CachedMeshAssetId = collider.MeshAsset.NodeId;
		collider.CachedMesh = collider.Mesh;
		collider.CachedLayer = ClampLayer(collisionFilter.Layer);
		collider.CachedCollidesWith = collisionFilter.CollidesWith;
		collider.PhysicsCacheValid = true;
	}

	private static void UpdateTerrainColliderCache(ref TerrainComponent terrain, int runtimeVersion, CollisionFilter collisionFilter)
	{
		terrain.CachedRuntimeVersion = runtimeVersion;
		terrain.CachedLayer = ClampLayer(collisionFilter.Layer);
		terrain.CachedCollidesWith = collisionFilter.CollidesWith;
		terrain.CachedHeightfieldFailureVersion = -1;
		terrain.PhysicsCacheValid = true;
	}

	private static void CacheRigidbodyState(World world, Entity entity, bool hasRigidbody, Rigidbody rigidbody)
	{
		if (hasRigidbody == false)
		{
			return;
		}

		ref var current = ref world.GetComponent<Rigidbody>(entity);
		current = rigidbody;
		CacheRigidbodyState(ref current);
	}

	private static void CacheRigidbodyState(ref Rigidbody rigidbody)
	{
		rigidbody.CachedBodyType = rigidbody.BodyType;
		rigidbody.CachedMass = rigidbody.Mass;
		rigidbody.CachedLinearVelocity = rigidbody.LinearVelocity;
		rigidbody.CachedAngularVelocity = rigidbody.AngularVelocity;
		rigidbody.CachedGravityFactor = rigidbody.GravityFactor;
		rigidbody.CachedStartActivated = rigidbody.StartActivated;
		rigidbody.CachedAllowSleeping = rigidbody.AllowSleeping;
		rigidbody.CachedUseManifoldReduction = rigidbody.UseManifoldReduction;
		rigidbody.CachedIsSensor = rigidbody.IsSensor;
		rigidbody.PhysicsCacheValid = true;
	}

	private static bool IsMeshColliderBodySupported(bool hasRigidbody, Rigidbody rigidbody)
	{
		return hasRigidbody == false || rigidbody.BodyType == RigidbodyBodyType.Static;
	}

	private static PhysicsWorldState EnsureWorldStateForQueries(World world)
	{
		var state = PhysicsWorldRegistry.GetOrCreateWorldState(world);
		SynchronizeBodies(world, state, 0.0f, movedBodiesOnly: true);
		return state;
	}

	private static Shape CreateMeshShape(Mesh mesh, Vector3 worldScale)
	{
		var vertices = CreateMeshVertices(mesh, worldScale);
		var triangles = CreateMeshTriangles(mesh);
		using var settings = new MeshShapeSettings(vertices, triangles);
		settings.Sanitize();
		return new MeshShape(settings);
	}

	/// <summary>
	/// One Jolt heightfield per terrain tile, each placed by its offset. A terrain of one tile is that heightfield alone;
	/// more tiles are combined into a static compound, so the terrain stays one body however many tiles it has.
	/// </summary>
	private static Shape CreateTerrainShape(PhysicsHeightfieldTile[] tiles)
	{
		if (tiles.Length == 1)
		{
			return CreateHeightfieldShape(tiles[0]);
		}

		using var compoundSettings = new StaticCompoundShapeSettings();
		var tileSettings = new HeightFieldShapeSettings[tiles.Length];
		try
		{
			for (var i = 0; i < tiles.Length; i++)
			{
				var tile = tiles[i];
				tileSettings[i] = new HeightFieldShapeSettings(tile.HeightSamples.AsSpan(), tile.Offset, tile.Scale, tile.SampleCount);
				compoundSettings.AddShape(Vector3.Zero, Quaternion.Identity, tileSettings[i]);
			}

			return new StaticCompoundShape(compoundSettings);
		}
		finally
		{
			for (var i = 0; i < tileSettings.Length; i++)
			{
				tileSettings[i]?.Dispose();
			}
		}
	}

	private static Shape CreateHeightfieldShape(PhysicsHeightfieldTile tile)
	{
		using var settings = new HeightFieldShapeSettings(tile.HeightSamples.AsSpan(), tile.Offset, tile.Scale, tile.SampleCount);
		return new HeightFieldShape(settings);
	}

	private static Vector3[] CreateMeshVertices(Mesh mesh, Vector3 worldScale)
	{
		var scale = SanitizeMeshScale(worldScale);
		var vertices = new Vector3[mesh.Vertices.Length];
		for (var i = 0; i < mesh.Vertices.Length; i++)
		{
			var vertex = mesh.Vertices[i];
			vertices[i] = new Vector3(vertex.X * scale.X, vertex.Y * scale.Y, vertex.Z * scale.Z);
		}

		return vertices;
	}

	private static IndexedTriangle[] CreateMeshTriangles(Mesh mesh)
	{
		var triangleCount = mesh.Indices.Length / 3;
		var triangles = new IndexedTriangle[triangleCount];
		for (var i = 0; i < triangleCount; i++)
		{
			var baseIndex = i * 3;
			triangles[i] = new IndexedTriangle(
				mesh.Indices[baseIndex],
				mesh.Indices[baseIndex + 1],
				mesh.Indices[baseIndex + 2]);
		}

		return triangles;
	}

	private static Vector3 SanitizeMeshScale(Vector3 scale)
	{
		return new Vector3(
			SanitizeMeshScaleComponent(scale.X),
			SanitizeMeshScaleComponent(scale.Y),
			SanitizeMeshScaleComponent(scale.Z));
	}

	private static Vector3 SanitizeTerrainScale(Vector3 scale)
	{
		return new Vector3(
			SanitizeMeshScaleComponent(scale.X),
			SanitizeMeshScaleComponent(scale.Y),
			SanitizeMeshScaleComponent(scale.Z));
	}

	private static float SanitizeMeshScaleComponent(float value)
	{
		if (MathF.Abs(value) >= 0.001f)
		{
			return value;
		}

		return value < 0.0f ? -0.001f : 0.001f;
	}

	private static void LogTerrainHeightfieldRequirement(
		Entity entity,
		ref TerrainComponent terrain,
		TerrainRuntimeData runtime,
		string reason)
	{
		if (terrain.CachedHeightfieldFailureVersion == runtime.RuntimeVersion)
		{
			return;
		}

		terrain.CachedHeightfieldFailureVersion = runtime.RuntimeVersion;
		Console.WriteLine(
			$"Terrain heightfield collider skipped for entity {entity.Index}:{entity.Generation}: {reason} " +
			$"({runtime.HeightSampleWidth}x{runtime.HeightSampleHeight} samples).");
	}

	private static bool HasWorldPoseChanged(
		Vector3 previousPosition,
		Quaternion previousRotation,
		Vector3 currentPosition,
		Quaternion currentRotation)
	{
		return Vector3.DistanceSquared(previousPosition, currentPosition) > 0.000001f ||
		       MathF.Abs(Quaternion.Dot(previousRotation, currentRotation)) < 0.999999f;
	}

	private sealed class PhysicsQueryBroadPhaseLayerFilter : BroadPhaseLayerFilter
	{
		protected override bool ShouldCollide(BroadPhaseLayer layer)
		{
			return true;
		}
	}

	private sealed class PhysicsQueryObjectLayerFilter : ObjectLayerFilter
	{
		private readonly uint _layerMask;

		public PhysicsQueryObjectLayerFilter(uint layerMask)
		{
			_layerMask = layerMask;
		}

		protected override bool ShouldCollide(ObjectLayer layer)
		{
			return (layer.Value <= CollisionFilter.MaxLayer) &&
			       ((_layerMask & (1u << (int)layer.Value)) != 0);
		}
	}

	private sealed class PhysicsQueryShapeFilter : ShapeFilter
	{
		protected override bool ShouldCollide(Shape shape2, in SubShapeID subShapeIdOfShape2)
		{
			return true;
		}

		protected override bool ShouldCollide(
			Shape shape1,
			in SubShapeID subShapeIdOfShape1,
			Shape shape2,
			in SubShapeID subShapeIdOfShape2)
		{
			return true;
		}
	}

	private sealed class PhysicsQueryBodyFilter : BodyFilter
	{
		private readonly BodyID _ignoredBodyId;

		public PhysicsQueryBodyFilter(BodyID ignoredBodyId)
		{
			_ignoredBodyId = ignoredBodyId;
		}

		protected override bool ShouldCollide(BodyID bodyId)
		{
			return _ignoredBodyId.IsInvalid || bodyId != _ignoredBodyId;
		}

		protected override bool ShouldCollideLocked(Body body)
		{
			return _ignoredBodyId.IsInvalid || body.ID != _ignoredBodyId;
		}
	}
}
