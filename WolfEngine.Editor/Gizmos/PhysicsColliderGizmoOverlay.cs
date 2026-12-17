using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Gizmos;
using WolfEngine.Physics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor;

/// <summary>
/// Draws every box, sphere and capsule collider and character controller near the camera, not only the selected
/// entity's. Shown from the scene view's Gizmos menu, in Edit and Play mode alike, against whichever world the scene
/// view shows. Sensors are drawn in their own colour, since they report overlaps and block nothing.
/// Mesh colliders are not drawn: their triangles would bury everything else.
/// </summary>
internal sealed class PhysicsColliderGizmoOverlay
{
	public static readonly ColorRGBA SensorColor = new(1.0f, 0.6f, 0.1f, 1.0f);
	public static readonly ColorRGBA CharacterColor = new(0.3f, 1.0f, 0.3f, 1.0f);

	private readonly IGizmoRenderer _renderer;

	public PhysicsColliderGizmoOverlay(IGizmoLineRenderer renderer)
	{
		_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
	}

	/// <summary>Colliders whose entity is further than this from the camera are skipped, so open worlds stay readable.</summary>
	public float Radius { get; set; } = 100.0f;

	/// <summary>How many colliders the last call drew.</summary>
	public int LastColliderCount { get; private set; }

	public void Draw(World world, Vector3 cameraPosition)
	{
		ArgumentNullException.ThrowIfNull(world);

		var radiusSquared = Radius * Radius;
		var count = 0;

		foreach (var entry in world.View<BoxCollider>())
		{
			if (TryGetNearbyTransform(world, entry.Entity, cameraPosition, radiusSquared, out var localToWorld) == false)
			{
				continue;
			}

			ColliderGizmos.DrawBox(_renderer, localToWorld, entry.First, GetColor(world, entry.Entity));
			count++;
		}

		foreach (var entry in world.View<SphereCollider>())
		{
			if (TryGetNearbyTransform(world, entry.Entity, cameraPosition, radiusSquared, out var localToWorld) == false)
			{
				continue;
			}

			ColliderGizmos.DrawSphere(_renderer, localToWorld, entry.First, GetColor(world, entry.Entity));
			count++;
		}

		foreach (var entry in world.View<CapsuleCollider>())
		{
			if (TryGetNearbyTransform(world, entry.Entity, cameraPosition, radiusSquared, out var localToWorld) == false)
			{
				continue;
			}

			ColliderGizmos.DrawCapsule(_renderer, localToWorld, entry.First, GetColor(world, entry.Entity));
			count++;
		}

		foreach (var entry in world.View<CharacterController>())
		{
			if (TryGetNearbyTransform(world, entry.Entity, cameraPosition, radiusSquared, out var localToWorld) == false)
			{
				continue;
			}

			ColliderGizmos.DrawCharacterController(_renderer, localToWorld, entry.First, CharacterColor);
			count++;
		}

		LastColliderCount = count;
	}

	private static bool TryGetNearbyTransform(
		World world,
		Entity entity,
		Vector3 cameraPosition,
		float radiusSquared,
		out Matrix4x4 localToWorld)
	{
		localToWorld = Matrix4x4.Identity;
		if (world.HasComponent<WorldTransform>(entity) == false)
		{
			return false;
		}

		localToWorld = world.GetComponent<WorldTransform>(entity).LocalToWorld;

		return Vector3.DistanceSquared(localToWorld.Translation, cameraPosition) <= radiusSquared;
	}

	private static ColorRGBA GetColor(World world, Entity entity)
	{
		if (world.HasComponent<Rigidbody>(entity) &&
		    world.GetComponent<Rigidbody>(entity).IsSensor)
		{
			return SensorColor;
		}

		return ColliderGizmos.ColliderColor;
	}
}
