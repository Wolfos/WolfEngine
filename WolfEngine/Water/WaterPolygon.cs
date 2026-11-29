using System.Numerics;

namespace WolfEngine;

/// <summary>Polygon helpers for lake outlines, in the XZ plane with Z as Y.</summary>
public static class WaterPolygon
{
	/// <summary>Twice the signed area: positive when the outline runs counter-clockwise with X right and Z up.</summary>
	public static float SignedArea2(IReadOnlyList<Vector2> polygon)
	{
		var sum = 0.0f;
		for (var i = 0; i < polygon.Count; i++)
		{
			var a = polygon[i];
			var b = polygon[(i + 1) % polygon.Count];
			sum += (a.X * b.Y) - (b.X * a.Y);
		}

		return sum;
	}

	/// <summary>Whether <paramref name="point"/> is inside the outline, by the even-odd rule.</summary>
	public static bool Contains(IReadOnlyList<Vector2> polygon, Vector2 point)
	{
		var inside = false;
		for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
		{
			var a = polygon[i];
			var b = polygon[j];
			if ((a.Y > point.Y) != (b.Y > point.Y))
			{
				var crossingX = a.X + ((point.Y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
				if (point.X < crossingX)
				{
					inside = inside == false;
				}
			}
		}

		return inside;
	}

	/// <summary>
	/// Triangulates a simple outline by ear clipping, as indices into it, three per triangle. Every triangle winds
	/// clockwise in the XZ plane, which is counter-clockwise seen from above, so its front faces up.
	/// An outline that crosses itself triangulates only as far as clipping finds ears.
	/// </summary>
	public static List<int> Triangulate(IReadOnlyList<Vector2> polygon)
	{
		var triangles = new List<int>();
		if (polygon.Count < 3)
		{
			return triangles;
		}

		var remaining = new List<int>(polygon.Count);
		var counterClockwise = SignedArea2(polygon) > 0.0f;
		for (var i = 0; i < polygon.Count; i++)
		{
			remaining.Add(counterClockwise ? i : polygon.Count - 1 - i);
		}

		var guard = polygon.Count * polygon.Count;
		var cursor = 0;
		while (remaining.Count > 3 && guard-- > 0)
		{
			var count = remaining.Count;
			var previous = remaining[(cursor + count - 1) % count];
			var current = remaining[cursor % count];
			var next = remaining[(cursor + 1) % count];
			if (IsEar(polygon, remaining, previous, current, next))
			{
				AddUpFacing(triangles, previous, current, next);
				remaining.RemoveAt(cursor % count);
				cursor = Math.Max(0, (cursor % count) - 1);
				continue;
			}

			cursor = (cursor + 1) % count;
		}

		if (remaining.Count == 3)
		{
			AddUpFacing(triangles, remaining[0], remaining[1], remaining[2]);
		}

		return triangles;
	}

	private static bool IsEar(IReadOnlyList<Vector2> polygon, List<int> remaining, int previous, int current, int next)
	{
		var a = polygon[previous];
		var b = polygon[current];
		var c = polygon[next];

		// The remaining outline runs counter-clockwise, so an ear turns left.
		if (Cross(b - a, c - b) <= 1e-9f)
		{
			return false;
		}

		for (var i = 0; i < remaining.Count; i++)
		{
			var index = remaining[i];
			if (index == previous || index == current || index == next)
			{
				continue;
			}

			if (IsInsideTriangle(polygon[index], a, b, c))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Adds a triangle taken from a counter-clockwise outline, reversed so it is clockwise in XZ and faces up.
	/// </summary>
	private static void AddUpFacing(List<int> triangles, int a, int b, int c)
	{
		triangles.Add(a);
		triangles.Add(c);
		triangles.Add(b);
	}

	private static bool IsInsideTriangle(Vector2 point, Vector2 a, Vector2 b, Vector2 c)
	{
		var ab = Cross(b - a, point - a);
		var bc = Cross(c - b, point - b);
		var ca = Cross(a - c, point - c);

		return ab >= 0.0f && bc >= 0.0f && ca >= 0.0f;
	}

	private static float Cross(Vector2 a, Vector2 b)
	{
		return (a.X * b.Y) - (a.Y * b.X);
	}
}
