using JoltPhysicsSharp;
using WolfEngine.ECS;
using WolfEngine.Profiling;

namespace WolfEngine.Physics;

/// <summary>
/// Moves <see cref="BoneHitbox"/> bodies to their bones after animation, and gives hitboxes without a
/// <see cref="Rigidbody"/> a kinematic sensor one.
/// </summary>
/// <remarks>
/// Register it after the animation system, so it runs on the pose that frame's animation produced. Bodies don't exist
/// until the first physics step or query after a hitbox appears; until then, that step creates them at the bone's pose.
/// The bodies are placed rather than swept, so a fast swing doesn't drag them through what lies between two frames.
/// </remarks>
public sealed class BoneHitboxSystem : IUpdate
{
	private readonly List<Entity> _hitboxesWithoutBody = new();

	public WorldTag GetTag() => WorldTag.Game;

	public void Update(float deltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (world.GetComponentCount<BoneHitbox>() == 0)
		{
			return;
		}

		using (FrameProfiler.Instance.Measure("Physics.BoneHitboxes"))
		{
			PhysicsWorldRegistry.TryGetWorldState(world, out var state);
			_hitboxesWithoutBody.Clear();
			foreach (var entry in world.View<BoneHitbox>())
			{
				var entity = entry.Entity;
				if (world.IsEnabled(entity) == false)
				{
					continue;
				}

				if (world.HasComponent<Rigidbody>(entity) == false)
				{
					_hitboxesWithoutBody.Add(entity);
					continue;
				}

				if (state is not null)
				{
					MoveBodyToEntity(world, state, entity);
				}
			}

			for (var i = 0; i < _hitboxesWithoutBody.Count; i++)
			{
				world.AddComponent(_hitboxesWithoutBody[i], BoneHitbox.CreateRigidbody());
			}

			_hitboxesWithoutBody.Clear();
		}
	}

	/// <summary>Places a kinematic hitbox body at its entity's pose. Dynamic bodies, such as a ragdoll's, are left to the simulation.</summary>
	private static void MoveBodyToEntity(World world, PhysicsWorldState state, Entity entity)
	{
		if (state.BodiesByEntity.TryGetValue(entity, out var bodyState) == false ||
		    bodyState.Definition.MotionType != MotionType.Kinematic ||
		    world.TryGetWorldPoseAndScale(entity, out var position, out var rotation, out _) == false)
		{
			return;
		}

		var definition = bodyState.Definition;
		if (definition.Position == position && definition.Rotation == rotation)
		{
			return;
		}

		state.BodyInterface.SetPositionAndRotationWhenChanged(bodyState.BodyId, position, rotation, Activation.DontActivate);
		bodyState.Definition = definition with
		{
			Position = position,
			Rotation = rotation
		};
	}
}
