using System.Numerics;

namespace WolfEngine.UI;

/// <summary>A vertex being clipped: position and texture coordinate, interpolated together.</summary>
internal readonly record struct UiClipVertex(Vector2 Position, Vector2 Uv);

/// <summary>
/// Rounded-rectangle clipping on the CPU. A rounded rectangle is convex, so each quad is cut against its outline with
/// Sutherland–Hodgman and drawn as a fan; texture coordinates are affine across a quad, so interpolating them along
/// the cut keeps images and glyphs undistorted. Nothing in the renderer changes, so it works the same on every
/// backend.
/// </summary>
internal static class UiClipping
{
	/// <summary>The most vertices one clipped polygon may have; larger results are dropped rather than overrun.</summary>
	public const int MaxPolygonVertices = 1024;

	public static int SegmentsPerCorner(float radius)
	{
		return Math.Clamp((int)MathF.Ceiling(radius * 0.25f), 2, 12);
	}

	/// <summary>
	/// Writes the outline of a rounded rectangle, clockwise on screen (Y down), starting at the top-right corner.
	/// Returns how many points were written.
	/// </summary>
	public static int RoundedRectOutline(Vector2 min, Vector2 max, float radius, Span<Vector2> points)
	{
		var clamped = MathF.Min(MathF.Max(radius, 0), MathF.Min(max.X - min.X, max.Y - min.Y) * 0.5f);
		if (clamped < 0.5f)
		{
			points[0] = new Vector2(min.X, min.Y);
			points[1] = new Vector2(max.X, min.Y);
			points[2] = new Vector2(max.X, max.Y);
			points[3] = new Vector2(min.X, max.Y);
			return 4;
		}

		var segments = SegmentsPerCorner(clamped);
		var count = 0;
		count = AddCorner(points, count, new Vector2(max.X - clamped, min.Y + clamped), clamped, -MathF.PI * 0.5f, 0, segments);
		count = AddCorner(points, count, new Vector2(max.X - clamped, max.Y - clamped), clamped, 0, MathF.PI * 0.5f, segments);
		count = AddCorner(points, count, new Vector2(min.X + clamped, max.Y - clamped), clamped, MathF.PI * 0.5f, MathF.PI, segments);
		count = AddCorner(points, count, new Vector2(min.X + clamped, min.Y + clamped), clamped, MathF.PI, MathF.PI * 1.5f, segments);
		return count;
	}

	public static int MaxOutlinePoints => 4 * (12 + 1);

	/// <summary>Whether <paramref name="point"/> lies inside the rounded rectangle.</summary>
	public static bool InsideRoundedRect(Vector2 point, Vector2 min, Vector2 max, float radius)
	{
		if (point.X < min.X || point.Y < min.Y || point.X >= max.X || point.Y >= max.Y)
		{
			return false;
		}

		var clamped = MathF.Min(MathF.Max(radius, 0), MathF.Min(max.X - min.X, max.Y - min.Y) * 0.5f);
		if (clamped <= 0)
		{
			return true;
		}

		// Distance from the inner rectangle the corner circles are centred on.
		var inner = Vector2.Clamp(point, min + new Vector2(clamped), max - new Vector2(clamped));
		return Vector2.DistanceSquared(point, inner) <= clamped * clamped;
	}

	/// <summary>
	/// Cuts the convex polygon in <paramref name="polygon"/> (the first <paramref name="count"/> vertices) by the
	/// convex outline <paramref name="outline"/>, using <paramref name="scratch"/> as working space. Returns the new
	/// vertex count, written back to <paramref name="polygon"/>; fewer than three means nothing is left.
	/// </summary>
	public static int Clip(UiClipVertex[] polygon, int count, ReadOnlySpan<Vector2> outline, UiClipVertex[] scratch)
	{
		var input = polygon;
		var output = scratch;

		for (var edge = 0; edge < outline.Length && count >= 3; edge++)
		{
			var a = outline[edge];
			var b = outline[(edge + 1) % outline.Length];
			var direction = b - a;

			// Corners of a fully rounded side meet at one point; a near-zero edge there has an arbitrary direction.
			if (direction.LengthSquared() < 1e-4f)
			{
				continue;
			}

			var written = 0;

			for (var i = 0; i < count; i++)
			{
				var current = input[i];
				var next = input[(i + 1) % count];
				var currentSide = Cross(direction, current.Position - a);
				var nextSide = Cross(direction, next.Position - a);

				if (currentSide >= 0)
				{
					if (written >= MaxPolygonVertices)
					{
						return 0;
					}

					output[written++] = current;
				}

				if (currentSide >= 0 != nextSide >= 0)
				{
					if (written >= MaxPolygonVertices)
					{
						return 0;
					}

					var t = currentSide / (currentSide - nextSide);
					output[written++] = new UiClipVertex(
						Vector2.Lerp(current.Position, next.Position, t),
						Vector2.Lerp(current.Uv, next.Uv, t));
				}
			}

			count = written;
			(input, output) = (output, input);
		}

		if (ReferenceEquals(input, polygon) == false)
		{
			Array.Copy(input, polygon, count);
		}

		return count;
	}

	private static float Cross(Vector2 a, Vector2 b)
	{
		return a.X * b.Y - a.Y * b.X;
	}

	private static int AddCorner(Span<Vector2> points, int count, Vector2 center, float radius, float start, float end, int segments)
	{
		for (var i = 0; i <= segments; i++)
		{
			var angle = start + (end - start) * (i / (float)segments);
			points[count++] = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
		}

		return count;
	}
}
