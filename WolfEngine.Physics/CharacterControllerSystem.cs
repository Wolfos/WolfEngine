using System.Numerics;
using JoltPhysicsSharp;
using WolfEngine.ECS;
using WolfEngine.Profiling;

namespace WolfEngine.Physics;

/// <summary>
/// Moves <see cref="CharacterController"/> entities through the physics world, using Jolt's virtual character.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Move"/> and <see cref="SimpleMove"/> act at once, like Unity's: the entity is at its new position and the
/// controller's <see cref="CharacterController.IsGrounded"/>, <see cref="CharacterController.CollisionFlags"/> and
/// <see cref="CharacterController.Velocity"/> are up to date when they return. Call them from gameplay updates or physics
/// updates, on the thread that runs the world's systems, and not while a physics step runs.
/// </para>
/// <para>
/// Each physics step, after the simulation, this system creates characters for new controllers, removes those whose
/// component or entity went away or was disabled, and updates every character that was not moved since the previous step
/// with no motion of its own. That update is what lets a dynamic body that moves into an idle character push it out of
/// the way. Register it after <see cref="RigidbodySystem"/>, which runs the simulation step.
/// </para>
/// <para>
/// Each character has a kinematic inner body in the physics world, on its <see cref="CollisionFilter"/> layer, so
/// raycasts, shape casts and overlaps hit the character and other characters walk into it. Simulated bodies don't
/// collide with that inner body; the character itself pushes them, with at most
/// <see cref="CharacterController.PushStrength"/>, and is pushed by them. Characters ignore sensors.
/// </para>
/// </remarks>
public sealed class CharacterControllerSystem : IPhysicsUpdate, IWorldRemovedListener, IDisposable
{
	private const float FallbackDeltaTime = 1.0f / 60.0f;
	private const float MinimumDimension = 0.001f;
	private const float MaximumSlopeLimitDegrees = 89.0f;
	private static readonly Vector3 Up = Vector3.UnitY;
	private readonly CharacterBodyFilter _bodyFilter = new();
	private readonly CharacterShapeFilter _shapeFilter = new();
	private readonly List<Entity> _entityScratch = new();
	private readonly List<PhysicsCharacterState> _characterScratch = new();
	private bool _disposed;

	public CharacterControllerSystem()
	{
		PhysicsWorldRegistry.AcquireOwner();
	}

	public WorldTag GetTag() => WorldTag.Game;

	/// <summary>Creates and removes characters to match the controllers, then updates the characters that were not moved since the previous step.</summary>
	public void PhysicsUpdate(float fixedDeltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		using (FrameProfiler.Instance.Measure("Physics.CharacterControllers"))
		{
			var state = PhysicsWorldRegistry.GetOrCreateWorldState(world);
			SynchronizeCharacters(world, state);

			var deltaTime = SanitizeDeltaTime(fixedDeltaTime);
			var previousStep = state.StepCount - 1;
			_characterScratch.Clear();
			_characterScratch.AddRange(state.CharactersByEntity.Values);
			for (var i = 0; i < _characterScratch.Count; i++)
			{
				var character = _characterScratch[i];
				if (character.LastMoveStep >= previousStep)
				{
					continue;
				}

				if (SyncCharacter(world, state, character) is not { } current)
				{
					continue;
				}

				UpdateCharacter(world, state, current, Vector3.Zero, deltaTime, isMove: false);
			}

			_characterScratch.Clear();
		}
	}

	/// <summary>
	/// Moves the character by <paramref name="motion"/>, in meters, sliding along what it collides with, climbing steps up to
	/// <see cref="CharacterController.StepOffset"/> and stopping at slopes steeper than
	/// <see cref="CharacterController.SlopeLimit"/>. Like Unity's <c>CharacterController.Move</c>, it adds no gravity.
	/// </summary>
	/// <param name="world">The world the character is in.</param>
	/// <param name="entity">An enabled entity with a <see cref="CharacterController"/>.</param>
	/// <param name="motion">The displacement to attempt this call, in world space.</param>
	/// <param name="deltaTime">
	/// The time the motion covers, in seconds: the frame or fixed step. It sets the speed the character pushes dynamic
	/// bodies with and moves at for <see cref="CharacterController.Velocity"/>; a value that is not positive uses 1/60.
	/// </param>
	/// <returns>Which parts of the capsule touched something, or <see cref="CharacterCollisionFlags.None"/> when the entity has no enabled controller.</returns>
	public CharacterCollisionFlags Move(World world, Entity entity, Vector3 motion, float deltaTime)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (IsCharacterActive(world, entity) == false || IsFinite(motion) == false)
		{
			return CharacterCollisionFlags.None;
		}

		using (FrameProfiler.Instance.Measure("Physics.CharacterController.Move"))
		{
			var state = PhysicsWorldRegistry.GetOrCreateWorldState(world);
			var character = state.CharactersByEntity.TryGetValue(entity, out var existing)
				? SyncCharacter(world, state, existing)
				: CreateCharacter(world, state, entity);
			if (character is null)
			{
				return CharacterCollisionFlags.None;
			}

			UpdateCharacter(world, state, character, motion, SanitizeDeltaTime(deltaTime), isMove: true);
			character.LastMoveStep = state.StepCount;

			return world.GetComponent<CharacterController>(entity).CollisionFlags;
		}
	}

	/// <summary>
	/// Moves the character horizontally at <paramref name="speed"/>, in meters per second, and lets it fall under the
	/// physics world's gravity, like Unity's <c>CharacterController.SimpleMove</c>. The vertical part of
	/// <paramref name="speed"/> is ignored.
	/// </summary>
	/// <returns>Whether the character stands on the ground afterwards.</returns>
	public bool SimpleMove(World world, Entity entity, Vector3 speed, float deltaTime)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (IsCharacterActive(world, entity) == false)
		{
			return false;
		}

		deltaTime = SanitizeDeltaTime(deltaTime);
		var gravity = PhysicsWorldRegistry.GetOrCreateWorldState(world).PhysicsSystem.Gravity;
		var controller = world.GetComponent<CharacterController>(entity);
		var fallSpeed = controller.IsGrounded ? 0.0f : controller.SimpleMoveFallSpeed;
		fallSpeed += Vector3.Dot(gravity, Up) * deltaTime;

		var horizontal = speed - Up * Vector3.Dot(speed, Up);
		var motion = (horizontal + Up * fallSpeed) * deltaTime;
		Move(world, entity, motion, deltaTime);

		ref var moved = ref world.GetComponent<CharacterController>(entity);
		moved.SimpleMoveFallSpeed = moved.IsGrounded ? 0.0f : fallSpeed;

		return moved.IsGrounded;
	}

	public void OnWorldRemoved(World world)
	{
		if (world is null)
		{
			return;
		}

		PhysicsWorldRegistry.RemoveWorld(world);
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_bodyFilter.Dispose();
		_shapeFilter.Dispose();
		PhysicsWorldRegistry.ReleaseOwner();
		_disposed = true;
	}

	internal bool TryGetInnerBodyId(World world, Entity entity, out BodyID bodyId)
	{
		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state) &&
		    state.CharactersByEntity.TryGetValue(entity, out var character))
		{
			bodyId = character.Character.InnerBodyID;
			return true;
		}

		bodyId = BodyID.Invalid;
		return false;
	}

	internal int GetTrackedCharacterCount(World world)
	{
		return PhysicsWorldRegistry.TryGetWorldState(world, out var state) ? state.CharactersByEntity.Count : 0;
	}

	private void SynchronizeCharacters(World world, PhysicsWorldState state)
	{
		_entityScratch.Clear();
		foreach (var entity in state.CharactersByEntity.Keys)
		{
			if (IsCharacterActive(world, entity) == false)
			{
				_entityScratch.Add(entity);
			}
		}

		for (var i = 0; i < _entityScratch.Count; i++)
		{
			RemoveCharacter(state, _entityScratch[i]);
		}

		_entityScratch.Clear();
		if (state.CharactersByEntity.Count == world.GetComponentCount<CharacterController>())
		{
			return;
		}

		foreach (var entry in world.View<CharacterController>())
		{
			if (state.CharactersByEntity.ContainsKey(entry.Entity) == false &&
			    IsCharacterActive(world, entry.Entity))
			{
				_entityScratch.Add(entry.Entity);
			}
		}

		for (var i = 0; i < _entityScratch.Count; i++)
		{
			CreateCharacter(world, state, _entityScratch[i]);
		}

		_entityScratch.Clear();
	}

	private static PhysicsCharacterState? CreateCharacter(World world, PhysicsWorldState state, Entity entity)
	{
		if (world.TryGetWorldPoseAndScale(entity, out var position, out _, out var scale) == false)
		{
			return null;
		}

		var definition = CreateDefinition(world, entity, scale);
		var character = PhysicsCharacterState.Create(state, entity, definition, position);
		character.SyncedTransformVersion = GetTransformVersion(world, entity);
		state.CharactersByEntity.Add(entity, character);

		return character;
	}

	private static void RemoveCharacter(PhysicsWorldState state, Entity entity)
	{
		if (state.CharactersByEntity.Remove(entity, out var character))
		{
			character.Dispose(state);
		}
	}

	/// <summary>
	/// Brings a character up to date with its entity before it moves: a new size or collision filter rebuilds it, and a
	/// transform that something else set since the character last wrote it teleports it there.
	/// </summary>
	private static PhysicsCharacterState? SyncCharacter(World world, PhysicsWorldState state, PhysicsCharacterState character)
	{
		var entity = character.Entity;
		if (world.TryGetWorldPoseAndScale(entity, out var position, out _, out var scale) == false)
		{
			return null;
		}

		var version = GetTransformVersion(world, entity);
		var teleported = version != character.SyncedTransformVersion;
		var definition = CreateDefinition(world, entity, scale);
		if (character.Definition.RequiresRebuild(definition))
		{
			var rebuildPosition = teleported ? position : character.Character.Position;
			var lastMoveStep = character.LastMoveStep;
			RemoveCharacter(state, entity);

			character = PhysicsCharacterState.Create(state, entity, definition, rebuildPosition);
			character.LastMoveStep = lastMoveStep;
			state.CharactersByEntity.Add(entity, character);
		}
		else
		{
			character.ApplySettings(definition);

			if (teleported)
			{
				character.Character.Position = position;
			}
		}

		character.SyncedTransformVersion = version;

		return character;
	}

	private void UpdateCharacter(
		World world,
		PhysicsWorldState state,
		PhysicsCharacterState character,
		Vector3 motion,
		float deltaTime,
		bool isMove)
	{
		var entity = character.Entity;
		var virtualCharacter = character.Character;
		var definition = character.Definition;
		var startPosition = virtualCharacter.Position;
		virtualCharacter.LinearVelocity = motion / deltaTime;

		var settings = new ExtendedUpdateSettings
		{
			StickToFloorStepDown = definition.SnapToGround ? -Up * definition.StepOffset : Vector3.Zero,
			WalkStairsStepUp = Up * definition.StepOffset,
			WalkStairsMinStepForward = 0.02f,
			WalkStairsStepForwardTest = 0.15f,
			WalkStairsCosAngleForwardContact = MathF.Cos(75.0f * MathF.PI / 180.0f),
			WalkStairsStepDownExtra = Vector3.Zero
		};
		var layer = new ObjectLayer(definition.Layer);
		_bodyFilter.Begin(state, virtualCharacter.InnerBodyID, definition.Layer, definition.CollidesWith);
		try
		{
			virtualCharacter.ExtendedUpdate(deltaTime, settings, ref layer, state.PhysicsSystem, _bodyFilter, _shapeFilter);
		}
		finally
		{
			_bodyFilter.End();
		}

		var endPosition = virtualCharacter.Position;
		if (world.TryGetWorldPoseAndScale(entity, out _, out var rotation, out _))
		{
			world.ApplyPhysicsWorldPose(entity, endPosition, rotation);
		}

		character.SyncedTransformVersion = GetTransformVersion(world, entity);

		ref var controller = ref world.GetComponent<CharacterController>(entity);
		var groundState = ToGroundState(virtualCharacter.GroundState);
		controller.GroundState = groundState;
		controller.IsGrounded = groundState == CharacterGroundState.OnGround;
		controller.GroundNormal = groundState == CharacterGroundState.InAir
			? Up
			: NormalizeOrUp(virtualCharacter.GroundNormal);
		controller.GroundEntity = groundState != CharacterGroundState.InAir &&
		                          state.BodiesByBodyId.TryGetValue(new BodyID(virtualCharacter.GroundBodyId), out var groundBody)
			? groundBody.Entity
			: default;

		if (isMove == false)
		{
			return;
		}

		controller.Velocity = (endPosition - startPosition) / deltaTime;
		controller.CollisionFlags = GetCollisionFlags(virtualCharacter, endPosition, definition, groundState);
	}

	/// <summary>
	/// Sorts the contacts the move collided with by where they touch the capsule: below the lower cap's center is
	/// <see cref="CharacterCollisionFlags.Below"/>, above the upper cap's center is <see cref="CharacterCollisionFlags.Above"/>,
	/// and anything between is <see cref="CharacterCollisionFlags.Sides"/>. Standing on ground counts as below.
	/// </summary>
	private static CharacterCollisionFlags GetCollisionFlags(
		CharacterVirtual character,
		Vector3 position,
		PhysicsCharacterDefinition definition,
		CharacterGroundState groundState)
	{
		var flags = CharacterCollisionFlags.None;
		if (groundState == CharacterGroundState.OnGround ||
		    groundState == CharacterGroundState.OnSteepGround)
		{
			flags |= CharacterCollisionFlags.Below;
		}

		var capsuleCenter = position + definition.Center;
		var contactCount = character.GetNumActiveContacts();
		for (var i = 0; i < contactCount; i++)
		{
			character.GetActiveContact(i, out var contact);
			if (contact.HadCollision == false || contact.IsSensorB)
			{
				continue;
			}

			var height = Vector3.Dot(contact.Position - capsuleCenter, Up);
			if (height < -definition.CylinderHalfHeight)
			{
				flags |= CharacterCollisionFlags.Below;
			}
			else if (height > definition.CylinderHalfHeight)
			{
				flags |= CharacterCollisionFlags.Above;
			}
			else
			{
				flags |= CharacterCollisionFlags.Sides;
			}
		}

		return flags;
	}

	private static PhysicsCharacterDefinition CreateDefinition(World world, Entity entity, Vector3 worldScale)
	{
		var controller = world.GetComponent<CharacterController>(entity);
		var collisionFilter = world.HasComponent<CollisionFilter>(entity)
			? world.GetComponent<CollisionFilter>(entity)
			: CollisionFilter.CreateDefault();

		var radiusScale = MathF.Max(MathF.Abs(worldScale.X), MathF.Abs(worldScale.Z));
		var radius = MathF.Max(MinimumDimension, MathF.Abs(controller.Radius) * radiusScale);
		var height = MathF.Abs(controller.Height * worldScale.Y);
		var cylinderHalfHeight = MathF.Max(0.0f, height * 0.5f - radius);
		var center = controller.Center * worldScale;
		var slopeLimit = Math.Clamp(controller.SlopeLimit, 0.0f, MaximumSlopeLimitDegrees);

		return new PhysicsCharacterDefinition(
			radius,
			cylinderHalfHeight,
			center,
			MathF.Max(0.0f, controller.StepOffset),
			slopeLimit * MathF.PI / 180.0f,
			MathF.Max(MinimumDimension, controller.SkinWidth),
			MathF.Max(MinimumDimension, controller.Mass),
			MathF.Max(0.0f, controller.PushStrength),
			controller.SnapToGround,
			Math.Min(collisionFilter.Layer, CollisionFilter.MaxLayer),
			collisionFilter.CollidesWith);
	}

	private static bool IsCharacterActive(World world, Entity entity)
	{
		return world.IsAlive(entity) &&
		       world.HasComponent<CharacterController>(entity) &&
		       world.HasComponent<WorldTransform>(entity) &&
		       world.IsEnabled(entity);
	}

	private static uint GetTransformVersion(World world, Entity entity)
	{
		return world.HasComponent<WorldTransform>(entity)
			? world.GetComponent<WorldTransform>(entity).Version
			: 0;
	}

	private static CharacterGroundState ToGroundState(GroundState groundState)
	{
		return groundState switch
		{
			GroundState.OnGround => CharacterGroundState.OnGround,
			GroundState.OnSteepGround => CharacterGroundState.OnSteepGround,
			GroundState.NotSupported => CharacterGroundState.NotSupported,
			_ => CharacterGroundState.InAir
		};
	}

	private static float SanitizeDeltaTime(float deltaTime)
	{
		return float.IsFinite(deltaTime) && deltaTime > 0.0f ? deltaTime : FallbackDeltaTime;
	}

	private static bool IsFinite(Vector3 value)
	{
		return float.IsFinite(value.X) &&
		       float.IsFinite(value.Y) &&
		       float.IsFinite(value.Z);
	}

	private static Vector3 NormalizeOrUp(Vector3 value)
	{
		return value.LengthSquared() > 0.0f ? Vector3.Normalize(value) : Up;
	}

	/// <summary>
	/// Decides what a character collides with: bodies on layers in its collision mask whose own mask includes the
	/// character's layer, never sensors, and never its own inner body.
	/// </summary>
	private sealed class CharacterBodyFilter : BodyFilter
	{
		private PhysicsWorldState? _state;
		private BodyID _innerBodyId = BodyID.Invalid;
		private uint _layer;
		private uint _collidesWith = uint.MaxValue;

		public void Begin(PhysicsWorldState state, BodyID innerBodyId, uint layer, uint collidesWith)
		{
			_state = state;
			_innerBodyId = innerBodyId;
			_layer = layer;
			_collidesWith = collidesWith;
		}

		public void End()
		{
			_state = null;
			_innerBodyId = BodyID.Invalid;
		}

		protected override bool ShouldCollide(BodyID bodyId)
		{
			return _innerBodyId.IsInvalid || bodyId != _innerBodyId;
		}

		protected override bool ShouldCollideLocked(Body body)
		{
			if (body.ID == _innerBodyId || body.IsSensor)
			{
				return false;
			}

			var bodyLayer = body.ObjectLayer.Value;
			if (bodyLayer > CollisionFilter.MaxLayer || (_collidesWith & (1u << (int)bodyLayer)) == 0)
			{
				return false;
			}

			if (_state is not null &&
			    _state.BodiesByBodyId.TryGetValue(body.ID, out var bodyState) &&
			    (bodyState.Definition.CollidesWith & (1u << (int)_layer)) == 0)
			{
				return false;
			}

			return true;
		}
	}

	private sealed class CharacterShapeFilter : ShapeFilter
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
}

/// <summary>A character's capsule and settings, in world units, as last applied to its Jolt character.</summary>
internal readonly record struct PhysicsCharacterDefinition(
	float Radius,
	float CylinderHalfHeight,
	Vector3 Center,
	float StepOffset,
	float SlopeLimitRadians,
	float SkinWidth,
	float Mass,
	float PushStrength,
	bool SnapToGround,
	uint Layer,
	uint CollidesWith)
{
	/// <summary>
	/// How far, in meters, a dimension may differ from the built capsule before the character is rebuilt. The world scale
	/// read back from a rotated transform carries float noise of about 1e-7, and rebuilding for it would drop the
	/// character's contacts every time its entity turns.
	/// </summary>
	private const float ShapeTolerance = 1e-4f;

	/// <summary>Whether going from this definition to <paramref name="next"/> changes the shape or the layers, which Jolt fixes when the character is made.</summary>
	public bool RequiresRebuild(PhysicsCharacterDefinition next)
	{
		return IsNearlyEqual(Radius, next.Radius) == false ||
		       IsNearlyEqual(CylinderHalfHeight, next.CylinderHalfHeight) == false ||
		       IsNearlyEqual(Center.X, next.Center.X) == false ||
		       IsNearlyEqual(Center.Y, next.Center.Y) == false ||
		       IsNearlyEqual(Center.Z, next.Center.Z) == false ||
		       IsNearlyEqual(SkinWidth, next.SkinWidth) == false ||
		       Layer != next.Layer ||
		       CollidesWith != next.CollidesWith;
	}

	/// <summary>
	/// <paramref name="next"/> with this definition's shape, for a character that keeps its capsule. Keeping the built
	/// dimensions means changes too small to rebuild for can't add up unnoticed.
	/// </summary>
	public PhysicsCharacterDefinition WithShapeOf(PhysicsCharacterDefinition next)
	{
		return next with
		{
			Radius = Radius,
			CylinderHalfHeight = CylinderHalfHeight,
			Center = Center,
			SkinWidth = SkinWidth
		};
	}

	private static bool IsNearlyEqual(float a, float b)
	{
		return MathF.Abs(a - b) <= ShapeTolerance;
	}
}

/// <summary>A <see cref="CharacterController"/>'s Jolt virtual character, its shape, and its inner body's registration.</summary>
internal sealed class PhysicsCharacterState
{
	private PhysicsCharacterState(
		Entity entity,
		CharacterVirtual character,
		PhysicsCharacterDefinition definition,
		Shape baseShape,
		RotatedTranslatedShape? offsetShape,
		PhysicsBodyState innerBody)
	{
		Entity = entity;
		Character = character;
		Definition = definition;
		BaseShape = baseShape;
		OffsetShape = offsetShape;
		InnerBody = innerBody;
	}

	public Entity Entity { get; }
	public CharacterVirtual Character { get; }
	public PhysicsCharacterDefinition Definition { get; private set; }
	public Shape BaseShape { get; }
	public RotatedTranslatedShape? OffsetShape { get; }
	public PhysicsBodyState InnerBody { get; }

	/// <summary>The entity's <see cref="WorldTransform.Version"/> when the character last matched it.</summary>
	public uint SyncedTransformVersion { get; set; }

	/// <summary>The physics step the character was last moved in by gameplay, or -1.</summary>
	public long LastMoveStep { get; set; } = -1;

	public static PhysicsCharacterState Create(
		PhysicsWorldState state,
		Entity entity,
		PhysicsCharacterDefinition definition,
		Vector3 position)
	{
		Shape baseShape = definition.CylinderHalfHeight > 0.0f
			? new CapsuleShape(definition.CylinderHalfHeight, definition.Radius)
			: new SphereShape(definition.Radius);
		var offsetShape = definition.Center == Vector3.Zero
			? null
			: new RotatedTranslatedShape(definition.Center, Quaternion.Identity, baseShape);
		Shape shape = offsetShape is null ? baseShape : offsetShape;

		// Contacts below the lower cap's center can hold the character up; anything higher only pushes it.
		var lowerCapCenter = definition.Center.Y - definition.CylinderHalfHeight;
		var settings = new CharacterVirtualSettings
		{
			Shape = shape,
			Up = Vector3.UnitY,
			SupportingVolume = new Plane(Vector3.UnitY, -lowerCapCenter),
			MaxSlopeAngle = definition.SlopeLimitRadians,
			Mass = definition.Mass,
			MaxStrength = definition.PushStrength,
			CharacterPadding = definition.SkinWidth,
			EnhancedInternalEdgeRemoval = true,
			InnerBodyShape = shape,
			InnerBodyLayer = new ObjectLayer(definition.Layer)
		};
		var rotation = Quaternion.Identity;
		var character = new CharacterVirtual(settings, position, rotation, 0, state.PhysicsSystem);

		var innerBodyDefinition = new PhysicsBodyDefinition(
			PhysicsShapeDefinition.CreateCapsule(definition.CylinderHalfHeight, definition.Radius, definition.Center),
			position,
			rotation,
			Vector3.Zero,
			Vector3.Zero,
			definition.Mass,
			0.0f,
			false,
			true,
			false,
			false,
			definition.Layer,
			definition.CollidesWith,
			MotionType.Kinematic);
		var innerBody = new PhysicsBodyState(
			entity,
			character.InnerBodyID,
			innerBodyDefinition,
			baseShape,
			offsetShape,
			PhysicsBodyOwner.CharacterController);
		state.BodiesByBodyId[character.InnerBodyID] = innerBody;

		return new PhysicsCharacterState(entity, character, definition, baseShape, offsetShape, innerBody);
	}

	/// <summary>Applies the settings Jolt can change on an existing character.</summary>
	public void ApplySettings(PhysicsCharacterDefinition definition)
	{
		if (Definition.SlopeLimitRadians != definition.SlopeLimitRadians)
		{
			Character.MaxSlopeAngle = definition.SlopeLimitRadians;
		}

		if (Definition.Mass != definition.Mass)
		{
			Character.Mass = definition.Mass;
		}

		if (Definition.PushStrength != definition.PushStrength)
		{
			Character.MaxStrength = definition.PushStrength;
		}

		Definition = Definition.WithShapeOf(definition);
	}

	/// <summary>Removes the character and its inner body. The physics system must still exist.</summary>
	public void Dispose(PhysicsWorldState state)
	{
		var innerBodyId = Character.InnerBodyID;
		state.BodiesByBodyId.Remove(innerBodyId);
		Character.Dispose();

		// Destroying the character through JoltPhysicsSharp leaves its inner body in the physics system. Left there, it
		// is an invisible capsule that the next character built in the same place, as when its size changes, is pushed
		// out of. A destroyed body's ID goes stale, so this is safe even if Jolt removes the body itself later.
		var bodies = state.BodyInterface;
		if (innerBodyId.IsInvalid == false &&
		    bodies.IsAdded(innerBodyId))
		{
			bodies.RemoveAndDestroyBody(innerBodyId);
		}

		OffsetShape?.Dispose();
		BaseShape.Dispose();
	}
}
