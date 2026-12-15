using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine.Gizmos;

/// <summary>Wireframe shapes drawn with an <see cref="IGizmoRenderer"/>.</summary>
public static class GizmoDrawing
{
	public const int CircleSegments = 32;
	private const int ArcSegments = 16;

	/// <summary>
	/// Draws the box with half extents <paramref name="halfExtents"/> around <paramref name="center"/>, both in the
	/// space of <paramref name="localToWorld"/>, so the box follows that transform's rotation and scale.
	/// </summary>
	public static void DrawWireBox(
		this IGizmoRenderer renderer,
		Matrix4x4 localToWorld,
		Vector3 center,
		Vector3 halfExtents,
		ColorRGBA color,
		float thickness = 2.0f)
	{
		var min = center - halfExtents;
		var max = center + halfExtents;
		Span<Vector3> corners =
		[
			new(min.X, min.Y, min.Z),
			new(max.X, min.Y, min.Z),
			new(max.X, min.Y, max.Z),
			new(min.X, min.Y, max.Z),
			new(min.X, max.Y, min.Z),
			new(max.X, max.Y, min.Z),
			new(max.X, max.Y, max.Z),
			new(min.X, max.Y, max.Z)
		];

		for (var i = 0; i < corners.Length; i++)
		{
			corners[i] = Vector3.Transform(corners[i], localToWorld);
		}

		renderer.DrawLine(corners[0], corners[1], color, thickness);
		renderer.DrawLine(corners[1], corners[2], color, thickness);
		renderer.DrawLine(corners[2], corners[3], color, thickness);
		renderer.DrawLine(corners[3], corners[0], color, thickness);
		renderer.DrawLine(corners[4], corners[5], color, thickness);
		renderer.DrawLine(corners[5], corners[6], color, thickness);
		renderer.DrawLine(corners[6], corners[7], color, thickness);
		renderer.DrawLine(corners[7], corners[4], color, thickness);
		renderer.DrawLine(corners[0], corners[4], color, thickness);
		renderer.DrawLine(corners[1], corners[5], color, thickness);
		renderer.DrawLine(corners[2], corners[6], color, thickness);
		renderer.DrawLine(corners[3], corners[7], color, thickness);
	}

	/// <summary>Draws a box of half extents <paramref name="halfExtents"/> at a world position and rotation.</summary>
	public static void DrawWireBox(
		this IGizmoRenderer renderer,
		Vector3 center,
		Quaternion rotation,
		Vector3 halfExtents,
		ColorRGBA color,
		float thickness = 2.0f)
	{
		var localToWorld = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(center);
		renderer.DrawWireBox(localToWorld, Vector3.Zero, halfExtents, color, thickness);
	}

	/// <summary>Draws three rings of a sphere, one around each of the rotated axes.</summary>
	public static void DrawWireSphere(
		this IGizmoRenderer renderer,
		Vector3 center,
		Quaternion rotation,
		float radius,
		ColorRGBA color,
		float thickness = 2.0f)
	{
		var axisX = Vector3.Transform(Vector3.UnitX, rotation);
		var axisY = Vector3.Transform(Vector3.UnitY, rotation);
		var axisZ = Vector3.Transform(Vector3.UnitZ, rotation);
		renderer.DrawCircle(center, axisX, axisY, radius, color, thickness);
		renderer.DrawCircle(center, axisX, axisZ, radius, color, thickness);
		renderer.DrawCircle(center, axisY, axisZ, radius, color, thickness);
	}

	/// <summary>
	/// Draws a capsule along the rotated Y axis. <paramref name="halfHeight"/> is half the length of the straight
	/// part between the two hemisphere centres.
	/// </summary>
	public static void DrawWireCapsule(
		this IGizmoRenderer renderer,
		Vector3 center,
		Quaternion rotation,
		float halfHeight,
		float radius,
		ColorRGBA color,
		float thickness = 2.0f)
	{
		var axisX = Vector3.Transform(Vector3.UnitX, rotation);
		var axisY = Vector3.Transform(Vector3.UnitY, rotation);
		var axisZ = Vector3.Transform(Vector3.UnitZ, rotation);
		var topCenter = center + axisY * halfHeight;
		var bottomCenter = center - axisY * halfHeight;

		renderer.DrawCircle(topCenter, axisX, axisZ, radius, color, thickness);
		renderer.DrawCircle(bottomCenter, axisX, axisZ, radius, color, thickness);

		renderer.DrawLine(topCenter + axisX * radius, bottomCenter + axisX * radius, color, thickness);
		renderer.DrawLine(topCenter - axisX * radius, bottomCenter - axisX * radius, color, thickness);
		renderer.DrawLine(topCenter + axisZ * radius, bottomCenter + axisZ * radius, color, thickness);
		renderer.DrawLine(topCenter - axisZ * radius, bottomCenter - axisZ * radius, color, thickness);

		renderer.DrawArc(topCenter, axisX, axisY, radius, 0.0f, MathF.PI, color, thickness);
		renderer.DrawArc(topCenter, axisZ, axisY, radius, 0.0f, MathF.PI, color, thickness);
		renderer.DrawArc(bottomCenter, axisX, axisY, radius, MathF.PI, MathF.Tau, color, thickness);
		renderer.DrawArc(bottomCenter, axisZ, axisY, radius, MathF.PI, MathF.Tau, color, thickness);
	}

	/// <summary>Draws a circle in the plane of two perpendicular unit axes.</summary>
	public static void DrawCircle(
		this IGizmoRenderer renderer,
		Vector3 center,
		Vector3 axisA,
		Vector3 axisB,
		float radius,
		ColorRGBA color,
		float thickness = 2.0f)
	{
		renderer.DrawArc(center, axisA, axisB, radius, 0.0f, MathF.Tau, color, thickness, CircleSegments);
	}

	/// <summary>Draws three short lines crossing at a point, to mark it.</summary>
	public static void DrawPoint(
		this IGizmoRenderer renderer,
		Vector3 position,
		float size,
		ColorRGBA color,
		float thickness = 2.0f)
	{
		var half = size * 0.5f;
		renderer.DrawLine(position - Vector3.UnitX * half, position + Vector3.UnitX * half, color, thickness);
		renderer.DrawLine(position - Vector3.UnitY * half, position + Vector3.UnitY * half, color, thickness);
		renderer.DrawLine(position - Vector3.UnitZ * half, position + Vector3.UnitZ * half, color, thickness);
	}

	private static void DrawArc(
		this IGizmoRenderer renderer,
		Vector3 center,
		Vector3 axisA,
		Vector3 axisB,
		float radius,
		float startAngle,
		float endAngle,
		ColorRGBA color,
		float thickness,
		int segments = ArcSegments)
	{
		var previous = center + (axisA * MathF.Cos(startAngle) + axisB * MathF.Sin(startAngle)) * radius;
		for (var segment = 1; segment <= segments; segment++)
		{
			var angle = startAngle + (endAngle - startAngle) * (segment / (float)segments);
			var next = center + (axisA * MathF.Cos(angle) + axisB * MathF.Sin(angle)) * radius;
			renderer.DrawLine(previous, next, color, thickness);
			previous = next;
		}
	}
}
