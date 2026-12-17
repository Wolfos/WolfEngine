using System.Numerics;

namespace WolfEngine;

/// <summary>
/// Sampling and geometry for splines: evenly spaced samples with frames and channels, closest point, and outlines in
/// the XZ plane (point-in-polygon and triangulation). Shared by <see cref="Spline"/> and the systems that build on it,
/// such as water. See docs/splines.md.
/// </summary>
internal static class SplineMath
{
	public const float DefaultSpacingMeters = 1.0f;

	/// <summary>How many straight pieces each curve between two points is measured with before it is resampled.</summary>
	private const int CurveSubdivisions = 16;

	/// <summary>
	/// Samples a spline every <paramref name="spacingMeters"/> along its length, with each sample's frame and every
	/// channel. A curve goes through every point; channels are interpolated linearly between points. Points that are not
	/// finite are skipped, and points closer together than a millimetre are merged, as is a closed spline's last point
	/// when it repeats its first. The first and last samples are exactly at the ends, and a closed spline's last sample
	/// repeats its first. Fewer than two distinct points give no samples.
	/// </summary>
	/// <param name="channels">Channels with one value per point; a point a channel has no value for reads its default.</param>
	public static SplineSamples Sample(
		ReadOnlySpan<Vector3> points,
		bool closed,
		SplineInterpolation interpolation,
		ReadOnlySpan<SplineChannel> channels,
		float spacingMeters = DefaultSpacingMeters)
	{
		var spacing = float.IsFinite(spacingMeters) && spacingMeters > 0.01f ? spacingMeters : DefaultSpacingMeters;
		var distinct = RemoveDuplicates(points, closed);
		if (distinct.Count < 2)
		{
			return SplineSamples.Empty;
		}

		var channelCount = channels.Length;
		var channelNames = new string[channelCount];
		for (var channel = 0; channel < channelCount; channel++)
		{
			channelNames[channel] = channels[channel].Name;
		}

		// A dense polyline along the curve, with each vertex's channels and parameter, then resampled by arc length.
		var segmentCount = closed ? distinct.Count : distinct.Count - 1;
		var steps = interpolation == SplineInterpolation.Linear ? 1 : CurveSubdivisions;
		var vertexCount = (segmentCount * steps) + 1;
		var polyline = new Vector3[vertexCount];
		var polylineParameters = new float[vertexCount];
		var polylineChannels = new float[vertexCount * channelCount];
		polyline[0] = points[distinct[0]];
		for (var channel = 0; channel < channelCount; channel++)
		{
			polylineChannels[channel] = channels[channel].GetValue(distinct[0]);
		}

		var vertex = 1;
		for (var segment = 0; segment < segmentCount; segment++)
		{
			var start = distinct[segment];
			var end = distinct[(segment + 1) % distinct.Count];
			GetControlPoints(points, distinct, closed, segment, out var p0, out var p1, out var p2, out var p3);
			for (var step = 1; step <= steps; step++)
			{
				var t = step / (float)steps;
				polyline[vertex] = interpolation == SplineInterpolation.Linear
					? p2
					: EvaluateCentripetal(p0, p1, p2, p3, t);
				polylineParameters[vertex] = segment + t;
				for (var channel = 0; channel < channelCount; channel++)
				{
					var a = channels[channel].GetValue(start);
					var b = channels[channel].GetValue(end);
					polylineChannels[(vertex * channelCount) + channel] = a + ((b - a) * t);
				}

				vertex++;
			}
		}

		var lengths = new float[vertexCount];
		for (var i = 1; i < vertexCount; i++)
		{
			lengths[i] = lengths[i - 1] + Vector3.Distance(polyline[i - 1], polyline[i]);
		}

		var totalLength = lengths[^1];
		var sampleCount = Math.Max(2, (int)MathF.Ceiling(totalLength / spacing) + 1);
		var positions = new Vector3[sampleCount];
		var distances = new float[sampleCount];
		var parameters = new float[sampleCount];
		var sampleChannels = new float[channelCount][];
		for (var channel = 0; channel < channelCount; channel++)
		{
			sampleChannels[channel] = new float[sampleCount];
		}

		var cursor = 0;
		for (var i = 0; i < sampleCount; i++)
		{
			var distance = Math.Min(totalLength, totalLength * i / (sampleCount - 1));
			while (cursor < vertexCount - 2 && lengths[cursor + 1] < distance)
			{
				cursor++;
			}

			var pieceLength = lengths[cursor + 1] - lengths[cursor];
			var t = Math.Clamp(pieceLength > 1e-6f ? (distance - lengths[cursor]) / pieceLength : 0.0f, 0.0f, 1.0f);
			positions[i] = Vector3.Lerp(polyline[cursor], polyline[cursor + 1], t);
			parameters[i] = polylineParameters[cursor] + ((polylineParameters[cursor + 1] - polylineParameters[cursor]) * t);
			for (var channel = 0; channel < channelCount; channel++)
			{
				var a = polylineChannels[(cursor * channelCount) + channel];
				var b = polylineChannels[((cursor + 1) * channelCount) + channel];
				sampleChannels[channel][i] = a + ((b - a) * t);
			}

			distances[i] = distance;
		}

		BuildFrames(positions, closed, out var tangents, out var rights, out var ups);

		return new SplineSamples(closed, positions, tangents, rights, ups, distances, parameters, channelNames, sampleChannels);
	}

	/// <summary>
	/// The point <paramref name="t"/> from 0 to 1 along the curve between point <paramref name="segment"/> and the next
	/// one, without merging duplicates. For a closed spline the last segment runs back to the first point.
	/// </summary>
	public static Vector3 EvaluateSegment(
		ReadOnlySpan<Vector3> points,
		bool closed,
		SplineInterpolation interpolation,
		int segment,
		float t)
	{
		var count = points.Length;
		var segmentCount = closed ? count : count - 1;
		if (segmentCount < 1 || (uint)segment >= (uint)segmentCount)
		{
			throw new ArgumentOutOfRangeException(nameof(segment));
		}

		var p1 = points[segment];
		var p2 = points[(segment + 1) % count];
		if (interpolation == SplineInterpolation.Linear)
		{
			return Vector3.Lerp(p1, p2, t);
		}

		var p0 = segment > 0 || closed ? points[(segment - 1 + count) % count] : (2.0f * p1) - p2;
		var p3 = segment + 2 < count || closed ? points[(segment + 2) % count] : (2.0f * p2) - p1;

		return EvaluateCentripetal(p0, p1, p2, p3, t);
	}

	/// <summary>Twice the signed area: positive when the outline runs counter-clockwise with X right and Z up.</summary>
	public static float SignedAreaXZ2(IReadOnlyList<Vector2> polygon)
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

	/// <summary>Whether <paramref name="point"/> is inside an outline in the XZ plane, by the even-odd rule.</summary>
	public static bool ContainsXZ(IReadOnlyList<Vector2> polygon, Vector2 point)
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
	/// Triangulates a simple outline in the XZ plane by ear clipping, as indices into it, three per triangle. Every
	/// triangle winds clockwise in the XZ plane, which is counter-clockwise seen from above, so its front faces up.
	/// An outline that crosses itself triangulates only as far as clipping finds ears.
	/// </summary>
	public static List<int> TriangulateXZ(IReadOnlyList<Vector2> polygon)
	{
		var triangles = new List<int>();
		if (polygon.Count < 3)
		{
			return triangles;
		}

		var remaining = new List<int>(polygon.Count);
		var counterClockwise = SignedAreaXZ2(polygon) > 0.0f;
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

	/// <summary>
	/// The four points the curve between distinct points <paramref name="segment"/> and the next is built from. An
	/// open spline's ends are extended by mirroring, so the curve starts and ends heading straight at its neighbour.
	/// </summary>
	private static void GetControlPoints(
		ReadOnlySpan<Vector3> points,
		List<int> distinct,
		bool closed,
		int segment,
		out Vector3 p0,
		out Vector3 p1,
		out Vector3 p2,
		out Vector3 p3)
	{
		var count = distinct.Count;
		p1 = points[distinct[segment]];
		p2 = points[distinct[(segment + 1) % count]];
		if (closed)
		{
			p0 = points[distinct[(segment - 1 + count) % count]];
			p3 = points[distinct[(segment + 2) % count]];
			return;
		}

		p0 = segment > 0 ? points[distinct[segment - 1]] : (2.0f * points[distinct[0]]) - points[distinct[1]];
		p3 = segment + 2 < count
			? points[distinct[segment + 2]]
			: (2.0f * p2) - p1;
	}

	/// <summary>
	/// A unit tangent, a horizontal right and an up for each sample. Right stays horizontal, so a surface built across
	/// it hangs straight down a vertical stretch; such a stretch keeps the right of the last stretch that was not, and
	/// one at the start takes it from the first.
	/// </summary>
	private static void BuildFrames(
		Vector3[] positions,
		bool closed,
		out Vector3[] tangents,
		out Vector3[] rights,
		out Vector3[] ups)
	{
		var count = positions.Length;
		tangents = new Vector3[count];
		rights = new Vector3[count];
		ups = new Vector3[count];
		var lastRight = Vector3.UnitX;
		var hasRight = false;
		for (var i = 0; i < count; i++)
		{
			var previous = positions[Math.Max(0, i - 1)];
			var next = positions[Math.Min(count - 1, i + 1)];
			if (closed && count > 2)
			{
				// The last sample repeats the first, so the neighbours across the seam are one in from either end.
				previous = i == 0 ? positions[count - 2] : previous;
				next = i == count - 1 ? positions[1] : next;
			}

			var tangent = SafeNormalize(next - previous, Vector3.UnitZ);
			var horizontal = new Vector3(tangent.X, 0.0f, tangent.Z);
			if (horizontal.LengthSquared() > 1e-6f)
			{
				lastRight = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, horizontal));
				hasRight = true;
			}

			tangents[i] = tangent;
			rights[i] = lastRight;
		}

		if (hasRight)
		{
			FixStartingVerticalRights(tangents, rights);
		}

		for (var i = 0; i < count; i++)
		{
			ups[i] = SafeNormalize(Vector3.Cross(tangents[i], rights[i]), Vector3.UnitY);
		}
	}

	/// <summary>A curve that starts by running straight up or down takes its first horizontal right from further on.</summary>
	private static void FixStartingVerticalRights(Vector3[] tangents, Vector3[] rights)
	{
		var firstRight = Vector3.Zero;
		for (var i = 0; i < tangents.Length; i++)
		{
			var tangent = tangents[i];
			if ((tangent.X * tangent.X) + (tangent.Z * tangent.Z) > 1e-6f)
			{
				firstRight = rights[i];
				break;
			}

			if (i == tangents.Length - 1)
			{
				return;
			}
		}

		for (var i = 0; i < tangents.Length; i++)
		{
			var tangent = tangents[i];
			if ((tangent.X * tangent.X) + (tangent.Z * tangent.Z) > 1e-6f)
			{
				break;
			}

			rights[i] = firstRight;
		}
	}

	/// <summary>
	/// The indices of the points the curve is built through: finite, each more than a millimetre from the one before,
	/// and for a closed spline without a last point that repeats the first.
	/// </summary>
	private static List<int> RemoveDuplicates(ReadOnlySpan<Vector3> points, bool closed)
	{
		var distinct = new List<int>(points.Length);
		for (var i = 0; i < points.Length; i++)
		{
			var position = points[i];
			if (float.IsFinite(position.X) == false ||
			    float.IsFinite(position.Y) == false ||
			    float.IsFinite(position.Z) == false)
			{
				continue;
			}

			if (distinct.Count > 0 && Vector3.DistanceSquared(points[distinct[^1]], position) < 1e-6f)
			{
				continue;
			}

			distinct.Add(i);
		}

		if (closed &&
		    distinct.Count > 2 &&
		    Vector3.DistanceSquared(points[distinct[0]], points[distinct[^1]]) < 1e-6f)
		{
			distinct.RemoveAt(distinct.Count - 1);
		}

		return distinct;
	}

	/// <summary>
	/// The centripetal Catmull-Rom curve between <paramref name="p1"/> and <paramref name="p2"/>, which unlike the uniform
	/// one does not loop or overshoot where neighbouring points are unevenly spaced.
	/// </summary>
	private static Vector3 EvaluateCentripetal(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
	{
		var t0 = 0.0f;
		var t1 = t0 + KnotInterval(p0, p1);
		var t2 = t1 + KnotInterval(p1, p2);
		var t3 = t2 + KnotInterval(p2, p3);
		var u = t1 + ((t2 - t1) * t);

		var a1 = Blend(p0, p1, t0, t1, u);
		var a2 = Blend(p1, p2, t1, t2, u);
		var a3 = Blend(p2, p3, t2, t3, u);
		var b1 = Blend(a1, a2, t0, t2, u);
		var b2 = Blend(a2, a3, t1, t3, u);

		return Blend(b1, b2, t1, t2, u);
	}

	private static float KnotInterval(Vector3 a, Vector3 b)
	{
		return Math.Max(1e-4f, MathF.Sqrt(Vector3.Distance(a, b)));
	}

	private static Vector3 Blend(Vector3 a, Vector3 b, float ta, float tb, float u)
	{
		var span = tb - ta;
		if (span <= 1e-6f)
		{
			return a;
		}

		return (((tb - u) / span) * a) + (((u - ta) / span) * b);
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

	private static Vector3 SafeNormalize(Vector3 value, Vector3 fallback)
	{
		var lengthSquared = value.LengthSquared();

		return lengthSquared > 1e-12f ? value / MathF.Sqrt(lengthSquared) : fallback;
	}
}
