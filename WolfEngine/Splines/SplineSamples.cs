using System.Numerics;

namespace WolfEngine;

/// <summary>The nearest point of a sampled spline to a query point; see <see cref="SplineSamples.FindClosest"/>.</summary>
/// <param name="Position">The nearest point on the curve.</param>
/// <param name="Distance">How far along the curve it is from the first sample, in the samples' units.</param>
/// <param name="DistanceToCurve">How far the query point is from <paramref name="Position"/>.</param>
/// <param name="Tangent">The unit direction along the curve there.</param>
/// <param name="Right">The unit horizontal direction across the curve, to the right looking along it.</param>
/// <param name="Up">The unit direction completing the frame, up for a level curve.</param>
/// <param name="Sample">The sample the nearest stretch starts at; the stretch runs to the next one.</param>
public readonly record struct SplineClosestPoint(
	Vector3 Position,
	float Distance,
	float DistanceToCurve,
	Vector3 Tangent,
	Vector3 Right,
	Vector3 Up,
	int Sample);

/// <summary>
/// A spline sampled at an even spacing along its length, with a frame and every channel's value at each sample, built
/// by <see cref="SplineMath.Sample"/>. Immutable once built, so it can be shared and read from any thread.
/// </summary>
/// <remarks>
/// <para>
/// Each frame's <see cref="Rights"/> is horizontal, so a road or river built across it stays level side to side, even
/// where the curve runs straight up or down; there it keeps the direction from the nearest stretch that is not vertical.
/// </para>
/// <para>
/// A closed spline's last sample repeats its first, so stretch <c>i</c> always runs from sample <c>i</c> to
/// <c>i + 1</c>. <see cref="GetOutlineXZ"/> leaves the repeat out.
/// </para>
/// </remarks>
public sealed class SplineSamples
{
	private readonly Vector3[] _positions;
	private readonly Vector3[] _tangents;
	private readonly Vector3[] _rights;
	private readonly Vector3[] _ups;
	private readonly float[] _distances;
	private readonly float[] _parameters;
	private readonly float[][] _channels;
	private readonly string[] _channelNames;

	internal SplineSamples(
		bool closed,
		Vector3[] positions,
		Vector3[] tangents,
		Vector3[] rights,
		Vector3[] ups,
		float[] distances,
		float[] parameters,
		string[] channelNames,
		float[][] channels)
	{
		Closed = closed;
		_positions = positions;
		_tangents = tangents;
		_rights = rights;
		_ups = ups;
		_distances = distances;
		_parameters = parameters;
		_channelNames = channelNames;
		_channels = channels;
	}

	public static SplineSamples Empty { get; } = new(false, [], [], [], [], [], [], [], []);

	/// <summary>True when the samples go round an outline back to where they started.</summary>
	public bool Closed { get; }

	public int Count => _positions.Length;

	/// <summary>How many stretches join consecutive samples.</summary>
	public int SegmentCount => Math.Max(0, Count - 1);

	/// <summary>The curve's length, in the units of the points it was sampled from.</summary>
	public float Length => _distances.Length > 0 ? _distances[^1] : 0.0f;

	public ReadOnlySpan<Vector3> Positions => _positions;

	/// <summary>The unit direction along the curve at each sample.</summary>
	public ReadOnlySpan<Vector3> Tangents => _tangents;

	/// <summary>The unit horizontal direction across the curve at each sample, to the right looking along it.</summary>
	public ReadOnlySpan<Vector3> Rights => _rights;

	/// <summary>The unit direction completing each frame: <c>Tangent × Right</c>, up for a level curve.</summary>
	public ReadOnlySpan<Vector3> Ups => _ups;

	/// <summary>How far along the curve each sample is from the first.</summary>
	public ReadOnlySpan<float> Distances => _distances;

	/// <summary>
	/// Where each sample is between the spline's points: the index of the point the stretch starts at, plus how far
	/// from 0 to 1 it is towards the next. Points the sampler merged as duplicates are not counted.
	/// </summary>
	public ReadOnlySpan<float> Parameters => _parameters;

	public IReadOnlyList<string> ChannelNames => _channelNames;

	/// <summary>The signature of the spline these samples were built from; see <see cref="Spline.ComputeSignature"/>.</summary>
	internal int Signature { get; set; }

	/// <summary>The transform these samples were built for, by <see cref="Spline.GetWorldSamples"/>.</summary>
	internal Matrix4x4 LocalToWorld { get; set; }

	public int FindChannel(string name)
	{
		for (var i = 0; i < _channelNames.Length; i++)
		{
			if (string.Equals(_channelNames[i], name, StringComparison.Ordinal))
			{
				return i;
			}
		}

		return -1;
	}

	/// <summary>Every sample's value of one channel.</summary>
	public ReadOnlySpan<float> GetChannel(int channel)
	{
		return _channels[channel];
	}

	/// <summary>A channel's value <paramref name="distance"/> along the curve, interpolated between samples.</summary>
	public float SampleChannel(int channel, float distance)
	{
		if (Count == 0)
		{
			return 0.0f;
		}

		var index = FindSegment(distance, out var t);
		var values = _channels[channel];

		return index + 1 < values.Length ? values[index] + ((values[index + 1] - values[index]) * t) : values[index];
	}

	/// <summary>The point <paramref name="distance"/> along the curve, clamped to its ends.</summary>
	public Vector3 GetPosition(float distance)
	{
		if (Count == 0)
		{
			return Vector3.Zero;
		}

		var index = FindSegment(distance, out var t);

		return index + 1 < Count ? Vector3.Lerp(_positions[index], _positions[index + 1], t) : _positions[index];
	}

	/// <summary>
	/// The point of the curve nearest <paramref name="point"/>, with how far along the curve it is and the frame there,
	/// or false for a curve with no samples. Checks every stretch between samples, so its cost grows with the length.
	/// </summary>
	public bool FindClosest(Vector3 point, out SplineClosestPoint closest)
	{
		closest = default;
		if (Count == 0)
		{
			return false;
		}

		if (Count == 1)
		{
			closest = new SplineClosestPoint(
				_positions[0],
				0.0f,
				Vector3.Distance(point, _positions[0]),
				_tangents[0],
				_rights[0],
				_ups[0],
				0);
			return true;
		}

		var bestSegment = 0;
		var bestT = 0.0f;
		var bestDistanceSquared = float.MaxValue;
		for (var i = 0; i < Count - 1; i++)
		{
			var a = _positions[i];
			var piece = _positions[i + 1] - a;
			var lengthSquared = piece.LengthSquared();
			var t = lengthSquared > 1e-12f ? Math.Clamp(Vector3.Dot(point - a, piece) / lengthSquared, 0.0f, 1.0f) : 0.0f;
			var distanceSquared = Vector3.DistanceSquared(point, a + (piece * t));
			if (distanceSquared < bestDistanceSquared)
			{
				bestDistanceSquared = distanceSquared;
				bestSegment = i;
				bestT = t;
			}
		}

		var position = Vector3.Lerp(_positions[bestSegment], _positions[bestSegment + 1], bestT);
		closest = new SplineClosestPoint(
			position,
			_distances[bestSegment] + ((_distances[bestSegment + 1] - _distances[bestSegment]) * bestT),
			MathF.Sqrt(bestDistanceSquared),
			Blend(_tangents[bestSegment], _tangents[bestSegment + 1], bestT),
			Blend(_rights[bestSegment], _rights[bestSegment + 1], bestT),
			Blend(_ups[bestSegment], _ups[bestSegment + 1], bestT),
			bestSegment);

		return true;
	}

	/// <summary>
	/// Whether <paramref name="point"/> is inside a closed curve seen from above, by the even-odd rule; only X and Z
	/// are read. Always false for an open curve.
	/// </summary>
	public bool ContainsXZ(Vector3 point)
	{
		if (Closed == false || Count < 4)
		{
			return false;
		}

		return SplineMath.ContainsXZ(GetOutlineXZ(), new Vector2(point.X, point.Z));
	}

	/// <summary>The samples in the XZ plane, with Z as Y, without a closed curve's repeated last sample.</summary>
	public Vector2[] GetOutlineXZ()
	{
		var count = Closed && Count > 1 ? Count - 1 : Count;
		var outline = new Vector2[count];
		for (var i = 0; i < count; i++)
		{
			outline[i] = new Vector2(_positions[i].X, _positions[i].Z);
		}

		return outline;
	}

	/// <summary>The sample a distance along the curve falls after, and how far from 0 to 1 it is towards the next.</summary>
	private int FindSegment(float distance, out float t)
	{
		t = 0.0f;
		if (Count < 2 || distance <= 0.0f)
		{
			return 0;
		}

		if (distance >= Length)
		{
			return Count - 1;
		}

		var index = Array.BinarySearch(_distances, distance);
		if (index >= 0)
		{
			return index;
		}

		var after = ~index;
		var before = after - 1;
		var span = _distances[after] - _distances[before];
		t = span > 1e-12f ? (distance - _distances[before]) / span : 0.0f;

		return before;
	}

	private static Vector3 Blend(Vector3 a, Vector3 b, float t)
	{
		var blended = Vector3.Lerp(a, b, t);
		var lengthSquared = blended.LengthSquared();

		return lengthSquared > 1e-12f ? blended / MathF.Sqrt(lengthSquared) : a;
	}
}
