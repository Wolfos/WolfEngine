using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Physics;

namespace WolfEngine.Editor.Automation;

/// <param name="EntityId">The persistent id of the character's entity, when it has one.</param>
/// <param name="Position">The character's feet in world space.</param>
internal sealed record AutomationCharacterResult(
	string? EntityId,
	string EntityName,
	float[] Position,
	bool IsGrounded,
	string GroundState,
	string? GroundEntityName);

/// <param name="Time">Seconds since the walk started.</param>
/// <param name="Flags">The move's collision flags, such as "Sides, Below".</param>
internal sealed record AutomationCharacterSample(
	float Time,
	float[] Position,
	bool IsGrounded,
	string GroundState,
	string Flags,
	string? GroundEntityName);

/// <param name="Distance">How far the character got horizontally, in metres.</param>
/// <param name="IntendedDistance">How far it would have got with nothing in the way.</param>
/// <param name="SideHitCount">Moves whose capsule side touched something, such as a wall.</param>
/// <param name="GroundedFraction">The share of moves that ended standing on walkable ground.</param>
internal sealed record AutomationCharacterWalkResult(
	float[] Start,
	float[] End,
	float Distance,
	float IntendedDistance,
	float MinY,
	float MaxY,
	int SideHitCount,
	float GroundedFraction,
	IReadOnlyList<AutomationCharacterSample> Samples);

/// <summary>A character controller in the Play-mode scene, walked the way gameplay walks one, for validating character movement.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private const string AutomationCharacterName = "Automation Character";
	private const float AutomationCharacterStep = 1.0f / 60.0f;
	private const float AutomationCharacterGravity = -9.81f;

	private World? _automationCharacterWorld;
	private Entity _automationCharacter;
	private float _automationCharacterFallSpeed;

	/// <summary>
	/// Gives an entity of the Play-mode scene a character controller, or makes a new one, and puts its feet at
	/// <paramref name="position"/>. The character also gets a physics observer, so placed foliage collides with it.
	/// Calling again replaces the previous automation character.
	/// </summary>
	public Task<AutomationCharacterResult> PlaceCharacterAsync(
		Vector3 position,
		Guid? entityId,
		float radius,
		float height,
		float stepOffset,
		float slopeLimit,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.RuntimeScene is not { } scene)
			{
				throw new InvalidOperationException("Characters walk in the Play-mode scene; enter Play mode first.");
			}

			if (radius <= 0.0f || height <= 0.0f)
			{
				throw new InvalidOperationException("The character needs a positive radius and height.");
			}

			var world = scene.World;
			Entity entity;
			if (entityId is { } id)
			{
				if (scene.TryGetEntity(id, out entity) == false)
				{
					throw new InvalidOperationException($"Entity '{id:D}' was not found in the Play-mode scene.");
				}
			}
			else
			{
				entity = world.CreateEntity(AutomationCharacterName, Matrix4x4.CreateTranslation(position));
			}

			var controller = world.HasComponent<CharacterController>(entity)
				? world.GetComponent<CharacterController>(entity)
				: CharacterController.CreateDefault();
			controller.Radius = radius;
			controller.Height = height;
			controller.Center = new Vector3(0.0f, height * 0.5f, 0.0f);
			controller.StepOffset = stepOffset;
			controller.SlopeLimit = slopeLimit;
			if (world.HasComponent<CharacterController>(entity))
			{
				world.GetComponent<CharacterController>(entity) = controller;
			}
			else
			{
				world.AddComponent(entity, controller);
			}

			if (world.HasComponent<PhysicsObserver>(entity) == false)
			{
				world.AddComponent(entity, PhysicsObserver.CreateDefault());
			}

			world.SetWorldPosition(entity, position);
			_automationCharacterWorld = world;
			_automationCharacter = entity;
			_automationCharacterFallSpeed = 0.0f;

			// A move of nothing settles it and fills in the ground state.
			_characterControllers.Move(world, entity, Vector3.Zero, AutomationCharacterStep);

			return DescribeCharacter(scene, entity);
		}, cancellationToken);

	/// <summary>
	/// Walks the automation character at a horizontal velocity for a time, one move per 1/60 s step, with gravity, the way
	/// a gameplay system drives a character. The moves run at once, against the scene as it stands, so simulated bodies
	/// don't move meanwhile. Returns where it went, samples along the way, and how often it was grounded or blocked.
	/// </summary>
	public Task<AutomationCharacterWalkResult> WalkCharacterAsync(
		Vector3 velocity,
		float seconds,
		float jumpSpeed,
		float sampleInterval,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.RuntimeScene is not { } scene ||
			    ReferenceEquals(_automationCharacterWorld, scene.World) == false ||
			    scene.World.IsAlive(_automationCharacter) == false ||
			    scene.World.HasComponent<CharacterController>(_automationCharacter) == false)
			{
				throw new InvalidOperationException("Place a character with place_character in the current Play-mode scene first.");
			}

			if (seconds <= 0.0f || seconds > 120.0f)
			{
				throw new InvalidOperationException("Walk for more than 0 and at most 120 seconds.");
			}

			var world = scene.World;
			var entity = _automationCharacter;
			var horizontal = new Vector3(velocity.X, 0.0f, velocity.Z);
			var steps = (int)MathF.Ceiling(seconds / AutomationCharacterStep);
			var sampleEvery = Math.Max(1, (int)MathF.Round(MathF.Max(sampleInterval, AutomationCharacterStep) / AutomationCharacterStep));
			var start = GetCharacterPosition(world, entity);
			var minY = start.Y;
			var maxY = start.Y;
			var sideHits = 0;
			var groundedMoves = 0;
			var samples = new List<AutomationCharacterSample>();
			if (jumpSpeed > 0.0f && world.GetComponent<CharacterController>(entity).IsGrounded)
			{
				_automationCharacterFallSpeed = jumpSpeed;
			}

			for (var step = 1; step <= steps; step++)
			{
				var grounded = world.GetComponent<CharacterController>(entity).IsGrounded;
				if (grounded && _automationCharacterFallSpeed <= 0.0f)
				{
					_automationCharacterFallSpeed = 0.0f;
				}
				else
				{
					_automationCharacterFallSpeed += AutomationCharacterGravity * AutomationCharacterStep;
				}

				var motion = (horizontal + Vector3.UnitY * _automationCharacterFallSpeed) * AutomationCharacterStep;
				var flags = _characterControllers.Move(world, entity, motion, AutomationCharacterStep);
				var controller = world.GetComponent<CharacterController>(entity);
				if (controller.IsGrounded && _automationCharacterFallSpeed < 0.0f)
				{
					_automationCharacterFallSpeed = 0.0f;
				}

				if ((flags & CharacterCollisionFlags.Above) != 0 && _automationCharacterFallSpeed > 0.0f)
				{
					_automationCharacterFallSpeed = 0.0f;
				}

				var position = GetCharacterPosition(world, entity);
				minY = MathF.Min(minY, position.Y);
				maxY = MathF.Max(maxY, position.Y);
				if ((flags & CharacterCollisionFlags.Sides) != 0)
				{
					sideHits++;
				}

				if (controller.IsGrounded)
				{
					groundedMoves++;
				}

				if (step % sampleEvery == 0 || step == steps)
				{
					samples.Add(new AutomationCharacterSample(
						step * AutomationCharacterStep,
						ToCharacterArray(position),
						controller.IsGrounded,
						controller.GroundState.ToString(),
						flags.ToString(),
						GetCharacterEntityName(world, controller.GroundEntity)));
				}
			}

			var end = GetCharacterPosition(world, entity);
			var travelled = new Vector2(end.X - start.X, end.Z - start.Z).Length();

			return new AutomationCharacterWalkResult(
				ToCharacterArray(start),
				ToCharacterArray(end),
				travelled,
				horizontal.Length() * steps * AutomationCharacterStep,
				minY,
				maxY,
				sideHits,
				groundedMoves / (float)steps,
				samples);
		}, cancellationToken);

	private static AutomationCharacterResult DescribeCharacter(EditorScene scene, Entity entity)
	{
		var world = scene.World;
		var controller = world.GetComponent<CharacterController>(entity);

		return new AutomationCharacterResult(
			scene.EntityIds.TryGetValue(entity, out var id) ? id.ToString("D") : null,
			GetCharacterEntityName(world, entity) ?? entity.ToString(),
			ToCharacterArray(GetCharacterPosition(world, entity)),
			controller.IsGrounded,
			controller.GroundState.ToString(),
			GetCharacterEntityName(world, controller.GroundEntity));
	}

	private static Vector3 GetCharacterPosition(World world, Entity entity)
	{
		return world.TryGetCurrentWorldMatrix(entity, out var matrix) ? matrix.Translation : Vector3.Zero;
	}

	private static string? GetCharacterEntityName(World world, Entity entity)
	{
		return entity.IsValid && world.IsAlive(entity) && world.HasComponent<NameComponent>(entity)
			? world.GetComponent<NameComponent>(entity).Name
			: null;
	}

	private static float[] ToCharacterArray(Vector3 value)
	{
		return [value.X, value.Y, value.Z];
	}
}
