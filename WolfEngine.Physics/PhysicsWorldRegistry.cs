using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using JoltPhysicsSharp;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

internal static class PhysicsWorldRegistry
{
	private const uint PhysicsObjectLayerCount = CollisionFilter.MaxLayer + 1;
	private const uint BroadPhaseLayerCount = 1;

	private static readonly Lock SyncRoot = new();
	private static readonly Dictionary<World, PhysicsWorldState> WorldStates = new();
	private static int _ownerCount;
	private static bool _foundationHandlersConfigured;

	public static void AcquireOwner()
	{
		lock (SyncRoot)
		{
			if (_foundationHandlersConfigured == false)
			{
				Foundation.SetTraceHandler(Console.WriteLine);
#if DEBUG
				Foundation.SetAssertFailureHandler((expression, message, file, line) =>
				{
					var failureMessage = message ?? expression ?? "Unknown Jolt assertion failure.";
					throw new InvalidOperationException($"[JoltPhysics] Assertion failure at {file}:{line}: {failureMessage}");
				});
#endif
				_foundationHandlersConfigured = true;
			}

			if (_ownerCount == 0 && Foundation.Init() == false)
			{
				throw new InvalidOperationException("Failed to initialize the Jolt physics foundation.");
			}

			_ownerCount++;
		}
	}

	public static void ReleaseOwner()
	{
		lock (SyncRoot)
		{
			if (_ownerCount == 0)
			{
				return;
			}

			_ownerCount--;
			if (_ownerCount != 0)
			{
				return;
			}

			foreach (var state in WorldStates.Values)
			{
				state.Dispose();
			}

			WorldStates.Clear();
			PhysicsMeshShapes.Clear();
			Foundation.Shutdown();
		}
	}

	public static PhysicsWorldState GetOrCreateWorldState(World world)
	{
		lock (SyncRoot)
		{
			if (WorldStates.TryGetValue(world, out var existingState))
			{
				return existingState;
			}

			var broadPhaseLayerInterface = new BroadPhaseLayerInterfaceTable(PhysicsObjectLayerCount, BroadPhaseLayerCount);
			var objectLayerPairFilter = new ObjectLayerPairFilterTable(PhysicsObjectLayerCount);
			var broadPhaseLayer = new BroadPhaseLayer(0);
			for (var i = 0u; i < PhysicsObjectLayerCount; i++)
			{
				var objectLayer = new ObjectLayer(i);
				broadPhaseLayerInterface.MapObjectToBroadPhaseLayer(objectLayer, broadPhaseLayer);
				for (var j = 0u; j < PhysicsObjectLayerCount; j++)
				{
					objectLayerPairFilter.EnableCollision(objectLayer, new ObjectLayer(j));
				}
			}

			var objectVsBroadPhaseLayerFilter = new ObjectVsBroadPhaseLayerFilterTable(
				broadPhaseLayerInterface,
				BroadPhaseLayerCount,
				objectLayerPairFilter,
				PhysicsObjectLayerCount);

			var settings = new PhysicsSystemSettings
			{
				MaxBodies = 65536,
				MaxBodyPairs = 65536,
				MaxContactConstraints = 65536,
				NumBodyMutexes = 0,
				ObjectLayerPairFilter = objectLayerPairFilter,
				BroadPhaseLayerInterface = broadPhaseLayerInterface,
				ObjectVsBroadPhaseLayerFilter = objectVsBroadPhaseLayerFilter
			};

			var physicsSystem = new PhysicsSystem(settings)
			{
				Gravity = new Vector3(0.0f, -9.81f, 0.0f)
			};

			var state = new PhysicsWorldState(
				physicsSystem,
				new JobSystemThreadPool(),
				broadPhaseLayerInterface,
				objectLayerPairFilter,
				objectVsBroadPhaseLayerFilter);
			WorldStates.Add(world, state);
			return state;
		}
	}

	public static bool TryGetWorldState(World world, out PhysicsWorldState state)
	{
		lock (SyncRoot)
		{
			return WorldStates.TryGetValue(world, out state!);
		}
	}

	public static bool TryGetWorldStateCount(out int count)
	{
		lock (SyncRoot)
		{
			count = WorldStates.Count;
			return true;
		}
	}

	public static void RemoveWorld(World world)
	{
		lock (SyncRoot)
		{
			if (WorldStates.Remove(world, out var state))
			{
				state.Dispose();
			}
		}
	}
}

internal enum PhysicsBodyOwner
{
	Rigidbody,
	Vehicle,

	/// <summary>
	/// A placed-foliage body streamed in around physics observers by <see cref="FoliageCollisionStreaming"/>. It is in
	/// <see cref="PhysicsWorldState.BodiesByBodyId"/> only, under the terrain's entity, so queries report the terrain.
	/// </summary>
	Foliage,

	/// <summary>
	/// The inner body of a <see cref="CharacterController"/>, owned by <see cref="CharacterControllerSystem"/>. It is in
	/// <see cref="PhysicsWorldState.BodiesByBodyId"/> only, under the character's entity, so queries report the character.
	/// </summary>
	CharacterController
}

internal sealed class PhysicsWorldState : IDisposable
{
	private readonly Lock _contactEventsLock = new();

	public PhysicsWorldState(
		PhysicsSystem physicsSystem,
		JobSystemThreadPool jobSystem,
		BroadPhaseLayerInterfaceTable broadPhaseLayerInterface,
		ObjectLayerPairFilterTable objectLayerPairFilter,
		ObjectVsBroadPhaseLayerFilterTable objectVsBroadPhaseLayerFilter)
	{
		PhysicsSystem = physicsSystem;
		JobSystem = jobSystem;
		BroadPhaseLayerInterface = broadPhaseLayerInterface;
		ObjectLayerPairFilter = objectLayerPairFilter;
		ObjectVsBroadPhaseLayerFilter = objectVsBroadPhaseLayerFilter;
		BodyInterface = physicsSystem.BodyInterface;

		PhysicsSystem.OnContactValidate += OnContactValidate;
		PhysicsSystem.OnContactAdded += OnContactAdded;
		PhysicsSystem.OnContactPersisted += OnContactPersisted;
		PhysicsSystem.OnContactRemoved += OnContactRemoved;
	}

	public PhysicsSystem PhysicsSystem { get; }
	public JobSystemThreadPool JobSystem { get; }
	public BroadPhaseLayerInterfaceTable BroadPhaseLayerInterface { get; }
	public ObjectLayerPairFilterTable ObjectLayerPairFilter { get; }
	public ObjectVsBroadPhaseLayerFilterTable ObjectVsBroadPhaseLayerFilter { get; }
	public BodyInterface BodyInterface { get; }
	public Dictionary<Entity, PhysicsBodyState> BodiesByEntity { get; } = new();
	public Dictionary<BodyID, PhysicsBodyState> BodiesByBodyId { get; } = new();
	public Dictionary<Entity, PhysicsVehicleState> VehiclesByEntity { get; } = new();

	/// <summary>Jolt virtual characters for <see cref="CharacterController"/> components, owned by <see cref="CharacterControllerSystem"/>.</summary>
	public Dictionary<Entity, PhysicsCharacterState> CharactersByEntity { get; } = new();
	public List<PhysicsContactEvent> ContactEvents { get; } = new();

	/// <summary>The callbacks registered for this world through <see cref="IPhysicsSensors"/>, dispatched by <see cref="RigidbodySystem"/> after each step.</summary>
	public PhysicsSensorCallbackList SensorCallbacks { get; } = new();

	public PhysicsInterpolationClock InterpolationClock { get; } = new();

	/// <summary>Placed-foliage bodies around physics observers, owned by <see cref="FoliageCollisionStreaming"/>.</summary>
	public FoliageCollisionWorldState? FoliageCollision { get; set; }

	/// <summary>Fixed steps simulated so far; the step about to run has this index.</summary>
	public long StepCount { get; set; }

	public List<PhysicsWorldPoseSyncItem> InterpolationPoseBuffer { get; } = new();
	/// <summary>The bodies of <see cref="BodiesByEntity"/> that can move: dynamic and kinematic ones. Most are static.</summary>
	public Dictionary<Entity, PhysicsBodyState> NonStaticBodies { get; } = new();

	/// <summary>
	/// Entities with a collider but no body, which each sync tries again: their mesh or terrain may still be loading, or
	/// their collider may be one that can't have a body, such as a mesh on a dynamic rigidbody.
	/// </summary>
	public HashSet<Entity> EntitiesWithoutBody { get; } = new();

	/// <summary>Tells when colliders, filters or vehicles were added, removed, enabled or disabled.</summary>
	public PhysicsMembershipWatch MembershipWatch { get; } = new();

	/// <summary>Reused by each sync.</summary>
	public List<Entity> ChangedEntitiesScratch { get; } = new();
	public List<Entity> BodiesToRemoveScratch { get; } = new();
	public List<Entity> EntitiesWithoutBodyScratch { get; } = new();

	/// <summary>Reused by each sync for the entities the world recorded as moved, and which of them it has seen.</summary>
	public List<Entity> MovedEntitiesScratch { get; } = new();
	public HashSet<Entity> MovedEntitiesVisitedScratch { get; } = new();

	/// <summary>Records a body as its entity's.</summary>
	public void AddBody(PhysicsBodyState bodyState)
	{
		BodiesByEntity.Add(bodyState.Entity, bodyState);
		BodiesByBodyId.Add(bodyState.BodyId, bodyState);
		EntitiesWithoutBody.Remove(bodyState.Entity);
		if (bodyState.Definition.MotionType != MotionType.Static)
		{
			NonStaticBodies.Add(bodyState.Entity, bodyState);
		}
	}

	/// <summary>Forgets an entity's body, so the next sync gives the entity another if it still has a collider.</summary>
	public bool RemoveBody(Entity entity, [NotNullWhen(true)] out PhysicsBodyState? bodyState)
	{
		if (BodiesByEntity.Remove(entity, out bodyState) == false)
		{
			return false;
		}

		BodiesByBodyId.Remove(bodyState.BodyId);
		NonStaticBodies.Remove(entity);
		EntitiesWithoutBody.Add(entity);

		return true;
	}

	public void Dispose()
	{
		FoliageCollision?.Dispose(this);
		FoliageCollision = null;

		foreach (var characterState in CharactersByEntity.Values)
		{
			characterState.Dispose(this);
		}

		CharactersByEntity.Clear();

		foreach (var vehicleState in VehiclesByEntity.Values)
		{
			vehicleState.Dispose(this);
		}

		VehiclesByEntity.Clear();

		foreach (var bodyState in BodiesByEntity.Values)
		{
			BodyInterface.RemoveAndDestroyBody(bodyState.BodyId);
			bodyState.Dispose();
		}

		BodiesByEntity.Clear();
		BodiesByBodyId.Clear();
		NonStaticBodies.Clear();
		EntitiesWithoutBody.Clear();
		ContactEvents.Clear();
		SensorCallbacks.Clear();
		PhysicsSystem.Dispose();
		JobSystem.Dispose();
		ObjectVsBroadPhaseLayerFilter.Dispose();
		ObjectLayerPairFilter.Dispose();
		BroadPhaseLayerInterface.Dispose();
	}

	private ValidateResult OnContactValidate(
		PhysicsSystem _,
		in Body bodyA,
		in Body bodyB,
		RVector3 __,
		in CollideShapeResult ___)
	{
		if (BodiesByBodyId.TryGetValue(bodyA.ID, out var bodyStateA) == false ||
		    BodiesByBodyId.TryGetValue(bodyB.ID, out var bodyStateB) == false)
		{
			return ValidateResult.AcceptContact;
		}

		// A character's inner body is there for queries and other characters. The character itself pushes simulated
		// bodies and is pushed by them, so the simulation leaves its inner body alone.
		if (bodyStateA.Owner == PhysicsBodyOwner.CharacterController ||
		    bodyStateB.Owner == PhysicsBodyOwner.CharacterController)
		{
			return ValidateResult.RejectContact;
		}

		return CanBodiesCollide(bodyStateA.Definition, bodyStateB.Definition)
			? ValidateResult.AcceptContact
			: ValidateResult.RejectContact;
	}

	private void OnContactAdded(
		PhysicsSystem _,
		in Body bodyA,
		in Body bodyB,
		in ContactManifold manifold,
		ref ContactSettings settings)
	{
		AddContactEvent(PhysicsContactEventType.Added, bodyA, bodyB, manifold, settings);
	}

	private void OnContactPersisted(
		PhysicsSystem _,
		in Body bodyA,
		in Body bodyB,
		in ContactManifold manifold,
		ref ContactSettings settings)
	{
		AddContactEvent(PhysicsContactEventType.Persisted, bodyA, bodyB, manifold, settings);
	}

	private void OnContactRemoved(PhysicsSystem _, ref SubShapeIDPair subShapePair)
	{
		AddRemovedContactEvent(subShapePair);
	}

	private void AddContactEvent(
		PhysicsContactEventType eventType,
		in Body bodyA,
		in Body bodyB,
		in ContactManifold manifold,
		ContactSettings settings)
	{
		if (BodiesByBodyId.TryGetValue(bodyA.ID, out var bodyStateA) == false ||
		    BodiesByBodyId.TryGetValue(bodyB.ID, out var bodyStateB) == false)
		{
			return;
		}

		var pointOnA = manifold.PointCount > 0
			? manifold.GetWorldSpaceContactPointOn1(0)
			: Vector3.Zero;
		var pointOnB = manifold.PointCount > 0
			? manifold.GetWorldSpaceContactPointOn2(0)
			: Vector3.Zero;
		var contactEvent = new PhysicsContactEvent(
			eventType,
			bodyStateA.Entity,
			bodyStateB.Entity,
			NormalizeDirection(manifold.WorldSpaceNormal),
			pointOnA,
			pointOnB,
			manifold.PenetrationDepth,
			settings.IsSensor);

		lock (_contactEventsLock)
		{
			ContactEvents.Add(contactEvent);
		}
	}

	private void AddRemovedContactEvent(SubShapeIDPair subShapePair)
	{
		if (BodiesByBodyId.TryGetValue(subShapePair.Body1ID, out var bodyStateA) == false ||
		    BodiesByBodyId.TryGetValue(subShapePair.Body2ID, out var bodyStateB) == false)
		{
			return;
		}

		lock (_contactEventsLock)
		{
			ContactEvents.Add(new PhysicsContactEvent(
				PhysicsContactEventType.Removed,
				bodyStateA.Entity,
				bodyStateB.Entity,
				Vector3.Zero,
				Vector3.Zero,
				Vector3.Zero,
				0.0f,
				false));
		}
	}

	private static bool CanBodiesCollide(PhysicsBodyDefinition bodyA, PhysicsBodyDefinition bodyB)
	{
		var layerABit = 1u << (int)bodyA.Layer;
		var layerBBit = 1u << (int)bodyB.Layer;
		return (bodyA.CollidesWith & layerBBit) != 0 &&
		       (bodyB.CollidesWith & layerABit) != 0;
	}

	private static Vector3 NormalizeDirection(Vector3 value)
	{
		return value.LengthSquared() > 0.0f ? Vector3.Normalize(value) : Vector3.UnitY;
	}
}

internal sealed class PhysicsBodyState : IDisposable
{
	public PhysicsBodyState(
		Entity entity,
		BodyID bodyId,
		PhysicsBodyDefinition definition,
		Shape baseShape,
		RotatedTranslatedShape? translatedShape,
		PhysicsBodyOwner owner)
	{
		Entity = entity;
		BodyId = bodyId;
		Definition = definition;
		BaseShape = baseShape;
		TranslatedShape = translatedShape;
		Owner = owner;
	}

	public Entity Entity { get; }
	public BodyID BodyId { get; }
	public PhysicsBodyDefinition Definition { get; set; }
	public Shape BaseShape { get; }
	public RotatedTranslatedShape? TranslatedShape { get; }
	public PhysicsBodyOwner Owner { get; }

	public PhysicsBodyInterpolationState Interpolation;

	/// <summary>The entity's <see cref="WorldTransform.Version"/> when this body last matched its pose.</summary>
	public uint SyncedTransformVersion;

	/// <summary>
	/// The fixed step a kinematic move was queued for, or -1. A move sets the velocity that reaches the target in one
	/// step, and Jolt keeps that velocity until something replaces it.
	/// </summary>
	public long KinematicMoveStep = -1;

	public void Dispose()
	{
		TranslatedShape?.Dispose();
		BaseShape.Dispose();
	}
}

/// <summary>Fixed-step samples used to render an interpolated physics pose.</summary>
internal struct PhysicsBodyInterpolationState
{
	private const float PositionEpsilonSquared = 0.000001f;
	private const float RotationDotEpsilon = 0.999999f;

	public bool HasHistory;
	public Vector3 PreviousPosition;
	public Quaternion PreviousRotation;
	public Vector3 CurrentPosition;
	public Quaternion CurrentRotation;
	public Vector3 LinearVelocity;
	public Vector3 AngularVelocity;
	private bool _hasAppliedPose;
	private Vector3 _appliedPosition;
	private Quaternion _appliedRotation;

	/// <summary>Records the latest fixed-step pose.</summary>
	public void PushSample(Vector3 position, Quaternion rotation, Vector3 linearVelocity, Vector3 angularVelocity)
	{
		if (HasHistory)
		{
			PreviousPosition = CurrentPosition;
			PreviousRotation = CurrentRotation;
		}
		else
		{
			PreviousPosition = position;
			PreviousRotation = rotation;
			HasHistory = true;
		}

		CurrentPosition = position;
		CurrentRotation = rotation;
		LinearVelocity = linearVelocity;
		AngularVelocity = angularVelocity;
	}

	/// <summary>Records a pose and derives its velocity from sample history.</summary>
	public void PushDerivedSample(Vector3 position, Quaternion rotation, float fixedDeltaTime)
	{
		var hadHistory = HasHistory;
		var lastPosition = CurrentPosition;
		var lastRotation = CurrentRotation;
		PushSample(position, rotation, Vector3.Zero, Vector3.Zero);
		if (hadHistory == false || fixedDeltaTime <= 0.0f)
		{
			return;
		}

		LinearVelocity = (position - lastPosition) / fixedDeltaTime;
		AngularVelocity = DeriveAngularVelocity(lastRotation, rotation, fixedDeltaTime);
	}

	/// <summary>Clears sample history.</summary>
	public void Invalidate()
	{
		HasHistory = false;
		_hasAppliedPose = false;
	}

	public readonly void Evaluate(
		RigidbodyInterpolation mode,
		float alpha,
		float timeSinceLastStep,
		out Vector3 position,
		out Quaternion rotation)
	{
		if (mode == RigidbodyInterpolation.Extrapolate)
		{
			position = CurrentPosition + LinearVelocity * timeSinceLastStep;
			rotation = IntegrateRotation(CurrentRotation, AngularVelocity, timeSinceLastStep);
			return;
		}

		position = Vector3.Lerp(PreviousPosition, CurrentPosition, alpha);
		rotation = Quaternion.Slerp(PreviousRotation, CurrentRotation, alpha);
	}

	/// <summary>Returns whether this pose differs from the last pose applied to the transform.</summary>
	public bool TryTrackAppliedPose(Vector3 position, Quaternion rotation)
	{
		if (_hasAppliedPose &&
		    Vector3.DistanceSquared(_appliedPosition, position) <= PositionEpsilonSquared &&
		    MathF.Abs(Quaternion.Dot(_appliedRotation, rotation)) >= RotationDotEpsilon)
		{
			return false;
		}

		_hasAppliedPose = true;
		_appliedPosition = position;
		_appliedRotation = rotation;
		return true;
	}

	private static Vector3 DeriveAngularVelocity(Quaternion from, Quaternion to, float deltaTime)
	{
		var delta = to * Quaternion.Conjugate(from);
		if (delta.W < 0.0f)
		{
			delta = -delta;
		}

		var axis = new Vector3(delta.X, delta.Y, delta.Z);
		var sinHalfAngle = axis.Length();
		if (sinHalfAngle <= 0.000001f)
		{
			return Vector3.Zero;
		}

		var angle = 2.0f * MathF.Atan2(sinHalfAngle, Math.Clamp(delta.W, -1.0f, 1.0f));
		return axis * (angle / (sinHalfAngle * deltaTime));
	}

	private static Quaternion IntegrateRotation(Quaternion rotation, Vector3 angularVelocity, float deltaTime)
	{
		var angularSpeed = angularVelocity.Length();
		var angle = angularSpeed * deltaTime;
		if (angle <= 0.000001f)
		{
			return rotation;
		}

		var delta = Quaternion.CreateFromAxisAngle(angularVelocity / angularSpeed, angle);
		return Quaternion.Normalize(delta * rotation);
	}
}

internal sealed class PhysicsShapeHandle : IDisposable
{
	/// <param name="children">
	/// Shapes <paramref name="baseShape"/> was built from, such as a terrain's tile heightfields, released after it.
	/// </param>
	public PhysicsShapeHandle(
		Shape baseShape,
		RotatedTranslatedShape? translatedShape,
		Shape shape,
		IReadOnlyList<Shape>? children = null)
	{
		BaseShape = baseShape;
		TranslatedShape = translatedShape;
		Shape = shape;
		Children = children ?? [];
	}

	public Shape BaseShape { get; }
	public RotatedTranslatedShape? TranslatedShape { get; }
	public Shape Shape { get; }
	public IReadOnlyList<Shape> Children { get; }

	public void Dispose()
	{
		TranslatedShape?.Dispose();
		BaseShape.Dispose();
		for (var i = 0; i < Children.Count; i++)
		{
			Children[i].Dispose();
		}
	}
}

internal readonly record struct PhysicsShapeDefinition(
	PhysicsColliderKind Kind,
	Vector3 BoxHalfExtents,
	float CapsuleHalfHeight,
	float CapsuleRadius,
	float SphereRadius,
	Vector3 Center,
	Mesh? Mesh,
	Vector3 MeshScale,
	PhysicsHeightfieldTile[]? TerrainTiles)
{
	public static PhysicsShapeDefinition CreateBox(Vector3 halfExtents, Vector3 center)
	{
		return new PhysicsShapeDefinition(PhysicsColliderKind.Box, halfExtents, 0.0f, 0.0f, 0.0f, center, null, Vector3.One, null);
	}

	public static PhysicsShapeDefinition CreateCapsule(float halfHeight, float radius, Vector3 center)
	{
		return new PhysicsShapeDefinition(PhysicsColliderKind.Capsule, Vector3.Zero, halfHeight, radius, 0.0f, center, null, Vector3.One, null);
	}

	public static PhysicsShapeDefinition CreateSphere(float radius, Vector3 center)
	{
		return new PhysicsShapeDefinition(PhysicsColliderKind.Sphere, Vector3.Zero, 0.0f, 0.0f, radius, center, null, Vector3.One, null);
	}

	public static PhysicsShapeDefinition CreateMesh(Mesh mesh, Vector3 meshScale)
	{
		return new PhysicsShapeDefinition(PhysicsColliderKind.Mesh, Vector3.Zero, 0.0f, 0.0f, 0.0f, Vector3.Zero, mesh, meshScale, null);
	}

	/// <summary>A terrain collider: one heightfield per tile, all in the terrain entity's space.</summary>
	public static PhysicsShapeDefinition CreateTerrain(PhysicsHeightfieldTile[] tiles)
	{
		return new PhysicsShapeDefinition(
			PhysicsColliderKind.Terrain,
			Vector3.Zero,
			0.0f,
			0.0f,
			0.0f,
			Vector3.Zero,
			null,
			Vector3.One,
			tiles);
	}
}

/// <summary>
/// One terrain tile's heightfield: heights from 0 to 1, row by row, placed with its first sample at
/// <see cref="Offset"/> and scaled by <see cref="Scale"/> (sample spacing along X and Z, height scale along Y). Hole
/// samples hold <see cref="HeightfieldHoles.NoCollisionValue"/>, and <see cref="HolePatchTriangles"/> are the solid
/// triangles beside the holes that marking took with it, three corners each in sample space.
/// </summary>
internal readonly record struct PhysicsHeightfieldTile(
	float[] HeightSamples,
	Vector3 Offset,
	Vector3 Scale,
	uint SampleCount,
	Vector3[] HolePatchTriangles);

internal readonly record struct PhysicsBodyDefinition(
	PhysicsShapeDefinition Shape,
	Vector3 Position,
	Quaternion Rotation,
	Vector3 LinearVelocity,
	Vector3 AngularVelocity,
	float Mass,
	float GravityFactor,
	bool StartActivated,
	bool AllowSleeping,
	bool UseManifoldReduction,
	bool IsSensor,
	uint Layer,
	uint CollidesWith,
	MotionType MotionType,
	Vector3 WorldScale = default);

internal enum PhysicsColliderKind
{
	Terrain,
	Box,
	Sphere,
	Capsule,
	Mesh
}
