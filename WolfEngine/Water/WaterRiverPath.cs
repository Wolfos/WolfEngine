using System.Numerics;

namespace WolfEngine;

/// <summary>One sample along a river's centreline, at an even spacing from its source.</summary>
/// <param name="Position">The centre of the surface.</param>
/// <param name="Tangent">The unit direction downstream, along the surface, so it points down a waterfall.</param>
/// <param name="Right">The unit horizontal direction across the flow, to the right looking downstream.</param>
/// <param name="Distance">Metres along the centreline from the first sample.</param>
public readonly record struct WaterPathSample(
	Vector3 Position,
	Vector3 Tangent,
	Vector3 Right,
	float Width,
	float FlowSpeed,
	float Foam,
	float Distance);

/// <summary>
/// Samples a river's points into an evenly spaced centreline. The render meshes and the water map are both built from
/// these samples, so what is drawn and what the water map says always describe the same surface.
/// </summary>
public static class WaterRiverPath
{
	public const float DefaultSpacingMeters = 1.0f;

	/// <summary>How many straight pieces each curve between two points is measured with before it is resampled.</summary>
	private const int CurveSubdivisions = 16;

	/// <summary>
	/// The centreline through <paramref name="points"/>, a centripetal Catmull-Rom curve through every point so a
	/// sparse authored river bends smoothly, sampled every <paramref name="spacingMeters"/>. Width, flow speed and foam
	/// are interpolated linearly between points. Points closer together than a millimetre are merged.
	/// </summary>
	public static WaterPathSample[] Sample(ReadOnlySpan<WaterBodyPoint> points, float spacingMeters = DefaultSpacingMeters)
	{
		var spacing = float.IsFinite(spacingMeters) && spacingMeters > 0.01f ? spacingMeters : DefaultSpacingMeters;
		var distinct = RemoveDuplicates(points);
		if (distinct.Count < 2)
		{
			return [];
		}

		// A dense polyline along the curve, with each vertex's attributes, then resampled by arc length.
		var polyline = new List<WaterBodyPoint>(distinct.Count * CurveSubdivisions);
		polyline.Add(distinct[0]);
		for (var segment = 0; segment < distinct.Count - 1; segment++)
		{
			var p0 = segment > 0 ? distinct[segment - 1].Position : (2.0f * distinct[0].Position) - distinct[1].Position;
			var p1 = distinct[segment].Position;
			var p2 = distinct[segment + 1].Position;
			var p3 = segment + 2 < distinct.Count
				? distinct[segment + 2].Position
				: (2.0f * p2) - p1;

			for (var step = 1; step <= CurveSubdivisions; step++)
			{
				var t = step / (float)CurveSubdivisions;
				var point = Lerp(distinct[segment], distinct[segment + 1], t);
				point.Position = EvaluateCentripetal(p0, p1, p2, p3, t);
				polyline.Add(point);
			}
		}

		var lengths = new float[polyline.Count];
		for (var i = 1; i < polyline.Count; i++)
		{
			lengths[i] = lengths[i - 1] + Vector3.Distance(polyline[i - 1].Position, polyline[i].Position);
		}

		var totalLength = lengths[^1];
		var sampleCount = Math.Max(2, (int)MathF.Ceiling(totalLength / spacing) + 1);
		var positions = new WaterBodyPoint[sampleCount];
		var distances = new float[sampleCount];
		var cursor = 0;
		for (var i = 0; i < sampleCount; i++)
		{
			var distance = Math.Min(totalLength, totalLength * i / (sampleCount - 1));
			while (cursor < polyline.Count - 2 && lengths[cursor + 1] < distance)
			{
				cursor++;
			}

			var pieceLength = lengths[cursor + 1] - lengths[cursor];
			var t = pieceLength > 1e-6f ? (distance - lengths[cursor]) / pieceLength : 0.0f;
			positions[i] = Lerp(polyline[cursor], polyline[cursor + 1], Math.Clamp(t, 0.0f, 1.0f));
			distances[i] = distance;
		}

		return BuildFrames(positions, distances);
	}

	private static WaterPathSample[] BuildFrames(WaterBodyPoint[] points, float[] distances)
	{
		var samples = new WaterPathSample[points.Length];
		var lastRight = Vector3.UnitX;
		var hasRight = false;
		for (var i = 0; i < points.Length; i++)
		{
			var previous = points[Math.Max(0, i - 1)].Position;
			var next = points[Math.Min(points.Length - 1, i + 1)].Position;
			var tangent = SafeNormalize(next - previous, Vector3.UnitZ);

			// Across the flow stays horizontal, so a waterfall's surface hangs straight down between its banks.
			var horizontal = new Vector3(tangent.X, 0.0f, tangent.Z);
			if (horizontal.LengthSquared() > 1e-6f)
			{
				lastRight = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, horizontal));
				hasRight = true;
			}

			samples[i] = new WaterPathSample(
				points[i].Position,
				tangent,
				lastRight,
				Math.Max(0.01f, points[i].Width),
				Math.Max(0.0f, points[i].FlowSpeed),
				Math.Clamp(points[i].Foam, 0.0f, 1.0f),
				distances[i]);
		}

		if (hasRight == false)
		{
			return samples;
		}

		// A river that starts by falling straight down takes its first horizontal direction from further on.
		var firstRight = Vector3.Zero;
		for (var i = 0; i < samples.Length; i++)
		{
			var tangent = samples[i].Tangent;
			if ((tangent.X * tangent.X) + (tangent.Z * tangent.Z) > 1e-6f)
			{
				firstRight = samples[i].Right;
				break;
			}

			if (i == samples.Length - 1)
			{
				return samples;
			}
		}

		for (var i = 0; i < samples.Length; i++)
		{
			var tangent = samples[i].Tangent;
			if ((tangent.X * tangent.X) + (tangent.Z * tangent.Z) > 1e-6f)
			{
				break;
			}

			samples[i] = samples[i] with { Right = firstRight };
		}

		return samples;
	}

	private static List<WaterBodyPoint> RemoveDuplicates(ReadOnlySpan<WaterBodyPoint> points)
	{
		var distinct = new List<WaterBodyPoint>(points.Length);
		for (var i = 0; i < points.Length; i++)
		{
			var position = points[i].Position;
			if (float.IsFinite(position.X) == false ||
			    float.IsFinite(position.Y) == false ||
			    float.IsFinite(position.Z) == false)
			{
				continue;
			}

			if (distinct.Count > 0 && Vector3.DistanceSquared(distinct[^1].Position, position) < 1e-6f)
			{
				continue;
			}

			distinct.Add(points[i]);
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

	private static WaterBodyPoint Lerp(WaterBodyPoint a, WaterBodyPoint b, float t)
	{
		return new WaterBodyPoint
		{
			Position = Vector3.Lerp(a.Position, b.Position, t),
			Width = a.Width + ((b.Width - a.Width) * t),
			FlowSpeed = a.FlowSpeed + ((b.FlowSpeed - a.FlowSpeed) * t),
			Foam = a.Foam + ((b.Foam - a.Foam) * t)
		};
	}

	private static Vector3 SafeNormalize(Vector3 value, Vector3 fallback)
	{
		var lengthSquared = value.LengthSquared();

		return lengthSquared > 1e-12f ? value / MathF.Sqrt(lengthSquared) : fallback;
	}
}
