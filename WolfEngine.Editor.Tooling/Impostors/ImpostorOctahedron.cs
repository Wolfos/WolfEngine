using System.Numerics;

namespace WolfEngine.Editor.Tooling.Impostors;

/// <summary>
/// The octahedral layout of an impostor's frames. Mirrors Shaders/Common/impostor_common.slang, which looks frames up
/// for the view direction they were baked from, so the two must change together. See docs/impostors.md.
/// </summary>
/// <remarks>
/// Frame (i, j) of an N by N atlas looks along the negated direction decoded from (i, j) / (N - 1): frames sit on the
/// grid's vertices, so the outer frames of a hemisphere look along the horizon. A frame's plane coordinates (x, y) in
/// [-1, 1] cover the unit sphere of impostor space, with x along <see cref="GetFrameBasis"/>'s right and y along its up.
/// </remarks>
internal static class ImpostorOctahedron
{
	public static Vector2 Encode(Vector3 direction, ImpostorProjection projection)
	{
		if (projection == ImpostorProjection.Hemisphere)
		{
			direction.Y = MathF.Max(direction.Y, 0.0f);
			var hemisphereLength = MathF.Max(MathF.Abs(direction.X) + MathF.Abs(direction.Y) + MathF.Abs(direction.Z), 1e-6f);
			var foldedX = direction.X / hemisphereLength;
			var foldedY = direction.Z / hemisphereLength;

			return new Vector2(foldedX + foldedY, foldedX - foldedY) * 0.5f + new Vector2(0.5f);
		}

		var length = MathF.Max(MathF.Abs(direction.X) + MathF.Abs(direction.Y) + MathF.Abs(direction.Z), 1e-6f);
		var octahedral = new Vector2(direction.X / length, direction.Z / length);
		if (direction.Y < 0.0f)
		{
			octahedral = new Vector2(
				(1.0f - MathF.Abs(octahedral.Y)) * SignNotZero(octahedral.X),
				(1.0f - MathF.Abs(octahedral.X)) * SignNotZero(octahedral.Y));
		}

		return octahedral * 0.5f + new Vector2(0.5f);
	}

	public static Vector3 Decode(Vector2 encoded, ImpostorProjection projection)
	{
		var centred = encoded * 2.0f - Vector2.One;
		if (projection == ImpostorProjection.Hemisphere)
		{
			var foldedX = (centred.X + centred.Y) * 0.5f;
			var foldedY = (centred.X - centred.Y) * 0.5f;
			var height = MathF.Max(1.0f - MathF.Abs(foldedX) - MathF.Abs(foldedY), 0.0f);

			return Vector3.Normalize(new Vector3(foldedX, height, foldedY));
		}

		var direction = new Vector3(centred.X, 1.0f - MathF.Abs(centred.X) - MathF.Abs(centred.Y), centred.Y);
		if (direction.Y < 0.0f)
		{
			var wrappedX = (1.0f - MathF.Abs(direction.Z)) * SignNotZero(direction.X);
			var wrappedZ = (1.0f - MathF.Abs(direction.X)) * SignNotZero(direction.Z);
			direction.X = wrappedX;
			direction.Z = wrappedZ;
		}

		return Vector3.Normalize(direction);
	}

	/// <summary>The direction frame (i, j) was baked from, pointing from the object toward the viewer.</summary>
	public static Vector3 GetFrameDirection(int frameX, int frameY, int framesPerSide, ImpostorProjection projection)
	{
		var last = (float)(framesPerSide - 1);

		return Decode(new Vector2(frameX / last, frameY / last), projection);
	}

	/// <summary>The plane axes of a frame facing along <paramref name="forward"/>.</summary>
	public static (Vector3 Right, Vector3 Up) GetFrameBasis(Vector3 forward)
	{
		var reference = MathF.Abs(forward.Y) > 0.999f ? Vector3.UnitZ : Vector3.UnitY;
		var right = Vector3.Normalize(Vector3.Cross(reference, forward));
		var up = Vector3.Cross(forward, right);

		return (right, up);
	}

	/// <summary>
	/// The three frames around a view direction and their barycentric weights, as the impostor shaders select them.
	/// </summary>
	public static ImpostorFrameSelection SelectFrames(Vector3 toViewer, int framesPerSide, ImpostorProjection projection)
	{
		var last = (float)(framesPerSide - 1);
		var grid = Encode(toViewer, projection) * last;
		var cellX = Math.Clamp(MathF.Floor(grid.X), 0.0f, last - 1.0f);
		var cellY = Math.Clamp(MathF.Floor(grid.Y), 0.0f, last - 1.0f);
		var fractionX = Math.Clamp(grid.X - cellX, 0.0f, 1.0f);
		var fractionY = Math.Clamp(grid.Y - cellY, 0.0f, 1.0f);
		var baseX = (int)cellX;
		var baseY = (int)cellY;
		if (fractionX > fractionY)
		{
			return new ImpostorFrameSelection(
				(baseX, baseY),
				(baseX + 1, baseY),
				(baseX + 1, baseY + 1),
				new Vector3(1.0f - fractionX, fractionX - fractionY, fractionY));
		}

		return new ImpostorFrameSelection(
			(baseX, baseY),
			(baseX, baseY + 1),
			(baseX + 1, baseY + 1),
			new Vector3(1.0f - fractionY, fractionY - fractionX, fractionX));
	}

	private static float SignNotZero(float value) => value >= 0.0f ? 1.0f : -1.0f;
}

internal readonly record struct ImpostorFrameSelection(
	(int X, int Y) First,
	(int X, int Y) Second,
	(int X, int Y) Third,
	Vector3 Weights);
