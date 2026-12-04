using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.ECS;
using WolfEngine.Profiling;

namespace WolfEngine.Physics;

/// <summary>
/// Moves every <see cref="RootMotion"/> entity by the root motion its <see cref="Animator"/> produced this frame.
/// </summary>
/// <remarks>
/// <para>
/// Register it right after <see cref="AnimationSystem"/>, so it takes the motion of the pose just evaluated, and before
/// <see cref="TransformSystem"/>, so the move shows in the same frame. Gameplay systems registered after it read
/// <see cref="RootMotion.Delta"/> for the current frame.
/// </para>
/// <para>
/// With <see cref="RootMotionMode.Apply"/> an entity turns by the yaw first and then moves by the translation, turned
/// and scaled by its transform as the frame started: through <see cref="CharacterControllerSystem.Move"/> when it has
/// a <see cref="CharacterController"/> and the system was given one, otherwise by setting its local position.
/// Root motion adds no gravity; gameplay that needs it uses <see cref="RootMotionMode.Manual"/> and adds the delta to its
/// own motion in a single move.
/// </para>
/// </remarks>
public sealed class RootMotionSystem : IUpdate
{
	private readonly CharacterControllerSystem? _characterControllers;
	private readonly List<Entity> _entities = new();

	/// <summary>A system that moves entities by their transforms only.</summary>
	public RootMotionSystem() : this(null)
	{
	}

	/// <param name="characterControllers">Moves entities with a character controller; null to move every entity by its transform.</param>
	public RootMotionSystem(CharacterControllerSystem? characterControllers)
	{
		_characterControllers = characterControllers;
	}

	public WorldTag GetTag() => WorldTag.Game;

	public void Update(float deltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		using var profile = FrameProfiler.Instance.Measure("Root motion");

		// Moves change transforms and controllers, so gather the entities before touching them.
		_entities.Clear();
		foreach (var entry in world.View<RootMotion>())
		{
			_entities.Add(entry.Entity);
		}

		foreach (var entity in _entities)
		{
			if (world.IsAlive(entity) == false || world.HasComponent<RootMotion>(entity) == false)
			{
				continue;
			}

			var delta = TakeDelta(world, entity);
			ref var rootMotion = ref world.GetComponent<RootMotion>(entity);
			rootMotion.Delta = delta;
			if (rootMotion.Mode != RootMotionMode.Apply || delta.IsZero)
			{
				continue;
			}

			Apply(world, entity, delta, deltaTime);
		}

		_entities.Clear();
	}

	/// <summary>
	/// The motion of the entity's animator since it was last taken, or zero when the entity is disabled or the animator
	/// did not evaluate. Asks the animator to keep evaluating while it is off screen.
	/// </summary>
	private static RootMotionDelta TakeDelta(World world, Entity entity)
	{
		ref var rootMotion = ref world.GetComponent<RootMotion>(entity);
		if (world.IsEnabled(entity) == false)
		{
			return default;
		}

		if (RootMotion.TryResolveAnimator(world, entity, ref rootMotion, out var animatorEntity) == false)
		{
			return default;
		}

		ref var animator = ref world.GetComponent<Animator>(animatorEntity);
		animator.RootMotionRequested = true;
		if (animator.GraphInstance is not { } instance)
		{
			return default;
		}

		if (ReferenceEquals(rootMotion.AppliedInstance, instance) && rootMotion.AppliedEvaluation == instance.Evaluations)
		{
			return default;
		}

		rootMotion.AppliedInstance = instance;
		rootMotion.AppliedEvaluation = instance.Evaluations;

		return instance.RootMotion;
	}

	private void Apply(World world, Entity entity, in RootMotionDelta delta, float deltaTime)
	{
		if (world.HasComponent<LocalTransform>(entity) == false)
		{
			return;
		}

		// The translation is in the frame the entity had when the evaluation started, before this turn.
		var worldMotion = RootMotion.ToWorld(world, entity, delta);
		var local = world.GetComponent<LocalTransform>(entity);
		var localMotion = Vector3.TransformNormal(delta.Translation, local.GetTransform());
		if (delta.Yaw != 0.0f)
		{
			world.SetLocalRotation(entity, Quaternion.Normalize(local.LocalRotation * delta.Rotation));
		}

		if (_characterControllers is not null && world.HasComponent<CharacterController>(entity))
		{
			_characterControllers.Move(world, entity, worldMotion, deltaTime);
			return;
		}

		if (localMotion != Vector3.Zero)
		{
			world.SetLocalPosition(entity, local.LocalPosition + localMotion);
		}
	}
}
