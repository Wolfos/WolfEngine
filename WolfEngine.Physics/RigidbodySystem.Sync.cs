using WolfEngine.ECS;
using WolfEngine.Profiling;

namespace WolfEngine.Physics;

internal sealed partial class RigidbodySystem
{
	/// <summary>
	/// Brings the physics bodies up to date with their entities: creates bodies for new colliders, removes stale ones, and
	/// applies changes to the rest.
	/// </summary>
	/// <remarks>
	/// Comparing a whole body with its entity is expensive, and a large world has tens of thousands that never change, so
	/// only bodies something changed for are compared: those the world recorded as moved, those whose collider, filter or
	/// rigidbody differs from what physics last applied, and, when components were added, removed, enabled or disabled,
	/// those that no longer match. With <paramref name="movedBodiesOnly"/> the edited components, which take a scan to
	/// find, are left to the next physics step. Queries use that.
	/// </remarks>
	private static void SynchronizeBodies(World world, PhysicsWorldState state, float fixedDeltaTime, bool movedBodiesOnly = false)
	{
		using (FrameProfiler.Instance.Measure("Physics.SyncBodies"))
		{
			var membershipChanged = state.MembershipWatch.Update(world);
			var bodiesToRemove = state.BodiesToRemoveScratch;
			bodiesToRemove.Clear();

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.ApplyChanges"))
			{
				ApplyChanges(world, state, fixedDeltaTime, movedBodiesOnly, membershipChanged, bodiesToRemove);
			}

			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.Remove"))
			{
				foreach (var entity in bodiesToRemove)
				{
					RemoveBody(state, entity);
				}
			}

			var changed = bodiesToRemove.Count > 0;
			using (FrameProfiler.Instance.Measure("Physics.SyncBodies.Create"))
			{
				if (membershipChanged)
				{
					FindEntitiesWithoutBody(world, state);
				}

				changed |= CreateMissingBodies(world, state);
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

	private static void ApplyChanges(
		World world,
		PhysicsWorldState state,
		float fixedDeltaTime,
		bool movedBodiesOnly,
		bool membershipChanged,
		List<Entity> bodiesToRemove)
	{
		// Always drained, so a step also clears what it has just covered.
		world.TrackTransformChanges();
		var movedEntities = state.MovedEntitiesScratch;
		var movedEntitiesComplete = world.DrainTransformChanges(movedEntities);

		var changedEntities = state.ChangedEntitiesScratch;
		changedEntities.Clear();
		if (membershipChanged)
		{
			CollectMembershipChanges(world, state, changedEntities);
		}

		if (movedBodiesOnly == false)
		{
			CollectEditedComponents(world, state, changedEntities);
		}

		var visited = state.MovedEntitiesVisitedScratch;
		visited.Clear();
		foreach (var entity in changedEntities)
		{
			if (visited.Add(entity) && state.BodiesByEntity.TryGetValue(entity, out var bodyState))
			{
				SyncBody(world, state, entity, bodyState, fixedDeltaTime, onlyIfMoved: false, bodiesToRemove);
			}
		}

		if (movedEntitiesComplete == false)
		{
			foreach (var entry in state.BodiesByEntity)
			{
				if (visited.Add(entry.Key))
				{
					SyncBody(world, state, entry.Key, entry.Value, fixedDeltaTime, movedBodiesOnly, bodiesToRemove);
				}
			}

			return;
		}

		foreach (var entity in movedEntities)
		{
			if (visited.Add(entity) && state.BodiesByEntity.TryGetValue(entity, out var bodyState))
			{
				SyncBody(world, state, entity, bodyState, fixedDeltaTime, movedBodiesOnly, bodiesToRemove);
			}
		}
	}

	/// <summary>Finds the bodies whose entity died, or whose collider or filter was added, removed, enabled or disabled.</summary>
	private static void CollectMembershipChanges(World world, PhysicsWorldState state, List<Entity> changedEntities)
	{
		var pools = new ColliderPools(world);
		var filters = world.GetPool<CollisionFilter>();
		var vehicles = world.GetPool<Vehicle>();
		foreach (var (entity, bodyState) in state.BodiesByEntity)
		{
			if (bodyState.Owner != PhysicsBodyOwner.Rigidbody) continue;

			if (world.IsAlive(entity) == false ||
			    pools.TryGetKind(entity, out var kind) == false ||
			    kind != bodyState.Definition.Shape.Kind ||
			    vehicles.HasEnabled(entity))
			{
				changedEntities.Add(entity);
				continue;
			}

			var filter = filters.Has(entity) ? filters.Get(entity) : CollisionFilter.CreateDefault();
			if (DiffersFromBody(filter, bodyState))
			{
				changedEntities.Add(entity);
			}
		}
	}

	/// <summary>
	/// Finds the bodies whose components were edited in place. The components hold what physics last applied, so this walks
	/// their arrays and looks nothing up for a component that didn't change.
	/// </summary>
	private static void CollectEditedComponents(World world, PhysicsWorldState state, List<Entity> changedEntities)
	{
		var boxes = world.GetPool<BoxCollider>();
		var spheres = world.GetPool<SphereCollider>();
		var capsules = world.GetPool<CapsuleCollider>();
		var meshes = world.GetPool<MeshCollider>();
		var rigidbodies = world.GetPool<Rigidbody>();
		CollectEdited(boxes, boxes.EnabledCount, changedEntities);
		CollectEdited(spheres, spheres.EnabledCount, changedEntities);
		CollectEdited(capsules, capsules.EnabledCount, changedEntities);
		CollectEdited(meshes, meshes.EnabledCount, changedEntities);

		// A disabled rigidbody still decides its collider's body.
		CollectEdited(rigidbodies, rigidbodies.Count, changedEntities);

		// There are few terrains, and they change with their runtime data rather than their component.
		foreach (var terrain in world.GetPool<TerrainComponent>().EnabledEntitiesSpan)
		{
			changedEntities.Add(terrain);
		}

		var filters = world.GetPool<CollisionFilter>();
		var filterEntities = filters.AllEntitiesSpan;
		var filterData = filters.DataSpan;
		for (var i = 0; i < filterEntities.Length; i++)
		{
			if (state.BodiesByEntity.TryGetValue(filterEntities[i], out var bodyState) && DiffersFromBody(filterData[i], bodyState))
			{
				changedEntities.Add(filterEntities[i]);
			}
		}

		// Moving bodies also change by losing their rigidbody, finishing a kinematic move, or a pose set while the
		// transform pass hasn't resolved it.
		foreach (var (entity, bodyState) in state.NonStaticBodies)
		{
			if (bodyState.KinematicMoveStep >= 0 ||
			    rigidbodies.Has(entity) == false ||
			    IsLocalTransformDirty(world, entity))
			{
				changedEntities.Add(entity);
			}
		}
	}

	private static void CollectEdited<T>(ComponentPool<T> pool, int count, List<Entity> changedEntities)
		where T : struct, IEntityComponent, IPhysicsSyncedComponent
	{
		var entities = pool.AllEntitiesSpan[..count];
		var data = pool.DataSpan;
		for (var i = 0; i < entities.Length; i++)
		{
			if (DiffersFromPhysics(ref data[i]))
			{
				changedEntities.Add(entities[i]);
			}
		}
	}

	// By reference through the generic constraint, so the component is neither boxed nor copied.
	private static bool DiffersFromPhysics<T>(ref T component) where T : struct, IPhysicsSyncedComponent
	{
		return component.DiffersFromPhysics();
	}

	private static bool DiffersFromBody(in CollisionFilter filter, PhysicsBodyState bodyState)
	{
		var definition = bodyState.Definition;

		return definition.Layer != ClampLayer(filter.Layer) || definition.CollidesWith != filter.CollidesWith;
	}

	private static void SyncBody(
		World world,
		PhysicsWorldState state,
		Entity entity,
		PhysicsBodyState bodyState,
		float fixedDeltaTime,
		bool onlyIfMoved,
		List<Entity> bodiesToRemove)
	{
		if (bodyState.Owner != PhysicsBodyOwner.Rigidbody)
		{
			return;
		}

		var transformMoved = HasTransformMoved(world, entity, bodyState);
		if (onlyIfMoved && transformMoved == false && IsLocalTransformDirty(world, entity) == false)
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

	private static void FindEntitiesWithoutBody(World world, PhysicsWorldState state)
	{
		state.EntitiesWithoutBody.Clear();
		AddEntitiesWithoutBody(state, world.GetPool<BoxCollider>().EnabledEntitiesSpan);
		AddEntitiesWithoutBody(state, world.GetPool<SphereCollider>().EnabledEntitiesSpan);
		AddEntitiesWithoutBody(state, world.GetPool<CapsuleCollider>().EnabledEntitiesSpan);
		AddEntitiesWithoutBody(state, world.GetPool<MeshCollider>().EnabledEntitiesSpan);
		AddEntitiesWithoutBody(state, world.GetPool<TerrainComponent>().EnabledEntitiesSpan);
	}

	private static void AddEntitiesWithoutBody(PhysicsWorldState state, ReadOnlySpan<Entity> entities)
	{
		foreach (var entity in entities)
		{
			if (state.BodiesByEntity.ContainsKey(entity) == false)
			{
				state.EntitiesWithoutBody.Add(entity);
			}
		}
	}

	/// <returns>Whether any body was created.</returns>
	private static bool CreateMissingBodies(World world, PhysicsWorldState state)
	{
		if (state.EntitiesWithoutBody.Count == 0) return false;

		// Creating a body takes its entity out of the set.
		var entities = state.EntitiesWithoutBodyScratch;
		entities.Clear();
		entities.AddRange(state.EntitiesWithoutBody);

		var created = false;
		foreach (var entity in entities)
		{
			if (world.IsAlive(entity) == false)
			{
				state.EntitiesWithoutBody.Remove(entity);
				continue;
			}

			if (state.BodiesByEntity.ContainsKey(entity)) continue;

			var definition = CreateDefinition(world, entity);
			if (definition is null) continue;

			CreateBody(state, entity, definition.Value, PhysicsBodyOwner.Rigidbody);
			state.BodiesByEntity[entity].SyncedTransformVersion = GetTransformVersion(world, entity);
			created = true;
		}

		return created;
	}

	/// <summary>The collider pools, looked up once, for code that asks for many entities' colliders.</summary>
	private readonly struct ColliderPools(World world)
	{
		private readonly ComponentPool<TerrainComponent> _terrains = world.GetPool<TerrainComponent>();
		private readonly ComponentPool<BoxCollider> _boxes = world.GetPool<BoxCollider>();
		private readonly ComponentPool<SphereCollider> _spheres = world.GetPool<SphereCollider>();
		private readonly ComponentPool<CapsuleCollider> _capsules = world.GetPool<CapsuleCollider>();
		private readonly ComponentPool<MeshCollider> _meshes = world.GetPool<MeshCollider>();

		/// <summary>The collider an entity's body is made of: its first enabled one, in this order.</summary>
		public bool TryGetKind(Entity entity, out PhysicsColliderKind kind)
		{
			if (_terrains.HasEnabled(entity))
			{
				kind = PhysicsColliderKind.Terrain;
				return true;
			}

			if (_boxes.HasEnabled(entity))
			{
				kind = PhysicsColliderKind.Box;
				return true;
			}

			if (_spheres.HasEnabled(entity))
			{
				kind = PhysicsColliderKind.Sphere;
				return true;
			}

			if (_capsules.HasEnabled(entity))
			{
				kind = PhysicsColliderKind.Capsule;
				return true;
			}

			kind = PhysicsColliderKind.Mesh;

			return _meshes.HasEnabled(entity);
		}
	}
}
