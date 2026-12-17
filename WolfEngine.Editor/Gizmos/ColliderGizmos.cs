using System.Numerics;
using WolfEngine.Gizmos;
using WolfEngine.Physics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor;

/// <summary>
/// Draws physics colliders as wireframes, the way the physics system sizes them: boxes follow the entity's full
/// transform, while spheres and capsules stay round and grow with its largest scale axis.
/// </summary>
internal static class ColliderGizmos
{
	public static readonly ColorRGBA ColliderColor = new(0.2f, 0.8f, 1.0f, 1.0f);

	public static void DrawBox(IGizmoRenderer renderer, Matrix4x4 localToWorld, in BoxCollider collider, ColorRGBA color)
	{
		renderer.DrawWireBox(localToWorld, collider.Center, collider.HalfExtents, color);
	}

	public static void DrawSphere(IGizmoRenderer renderer, Matrix4x4 localToWorld, in SphereCollider collider, ColorRGBA color)
	{
		Decompose(localToWorld, out var scale, out var rotation);
		var center = Vector3.Transform(collider.Center, localToWorld);
		var radius = MathF.Max(0.001f, MathF.Abs(collider.Radius) * MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z)));
		renderer.DrawWireSphere(center, rotation, radius, color);
	}

	public static void DrawCapsule(IGizmoRenderer renderer, Matrix4x4 localToWorld, in CapsuleCollider collider, ColorRGBA color)
	{
		Decompose(localToWorld, out var scale, out var rotation);
		var center = Vector3.Transform(collider.Center, localToWorld);
		var halfHeight = MathF.Max(0.001f, MathF.Abs(collider.HalfHeight) * scale.Y);
		var radius = MathF.Max(0.001f, MathF.Abs(collider.Radius) * MathF.Max(scale.X, scale.Z));
		renderer.DrawWireCapsule(center, rotation, halfHeight, radius, color);
	}

	/// <summary>
	/// Draws a character controller's capsule, sized as the character controller system sizes it: the height is the
	/// full height, ends included, and the capsule stays upright whatever the entity's rotation.
	/// </summary>
	public static void DrawCharacterController(
		IGizmoRenderer renderer,
		Matrix4x4 localToWorld,
		in CharacterController controller,
		ColorRGBA color)
	{
		Decompose(localToWorld, out var scale, out _);
		var radius = MathF.Max(0.001f, MathF.Abs(controller.Radius) * MathF.Max(scale.X, scale.Z));
		var halfHeight = MathF.Max(0.0f, MathF.Abs(controller.Height * scale.Y) * 0.5f - radius);
		var center = localToWorld.Translation + controller.Center * scale;
		renderer.DrawWireCapsule(center, Quaternion.Identity, halfHeight, radius, color);
	}

	private static void Decompose(Matrix4x4 localToWorld, out Vector3 scale, out Quaternion rotation)
	{
		scale = Vector3.One;
		rotation = Quaternion.Identity;
		if (Matrix4x4.Decompose(localToWorld, out var worldScale, out var worldRotation, out _) == false)
		{
			return;
		}

		scale = new Vector3(MathF.Abs(worldScale.X), MathF.Abs(worldScale.Y), MathF.Abs(worldScale.Z));
		var lengthSquared = worldRotation.LengthSquared();
		if (lengthSquared > 1e-8f && float.IsFinite(lengthSquared))
		{
			rotation = Quaternion.Normalize(worldRotation);
		}
	}
}
