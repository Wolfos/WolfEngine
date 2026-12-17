using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>How a <see cref="Spline"/> joins its points.</summary>
public enum SplineInterpolation
{
	/// <summary>
	/// A centripetal Catmull-Rom curve through every point. It bends smoothly through sparse points, follows dense ones
	/// exactly, and unlike the uniform curve does not loop or overshoot where neighbouring points are unevenly spaced.
	/// </summary>
	CatmullRom,

	/// <summary>Straight lines from point to point, such as a polygon outline.</summary>
	Linear
}

/// <summary>A named per-point channel a component on a spline's entity needs, and the value new points get.</summary>
public readonly record struct SplineChannelDeclaration(string Name, float DefaultValue);

/// <summary>One named float per point of a <see cref="Spline"/>, such as a river's width.</summary>
public struct SplineChannel
{
	public SplineChannel()
	{
	}

	public string Name = string.Empty;

	/// <summary>The value of a point that has none, such as one a channel was added after.</summary>
	public float DefaultValue;

	/// <summary>One value per point, in the order of <see cref="Spline.Points"/>.</summary>
	public float[] Values = [];

	public readonly float GetValue(int point)
	{
		return Values is not null && (uint)point < (uint)Values.Length ? Values[point] : DefaultValue;
	}
}

/// <summary>
/// The shape of a path or an outline: points in the entity's local space, joined by <see cref="Interpolation"/>, with
/// named per-point float <see cref="Channels"/>. A spline is shape only. What it means comes from other components on
/// the same entity that read it, such as a <see cref="WaterBody"/>; each declares the channels it needs with
/// <see cref="Require"/>. See docs/splines.md.
/// </summary>
/// <remarks>
/// <para>
/// Every edit method replaces the arrays it changes rather than writing into them, so a copy of the component taken
/// before the edit, such as the one undo keeps, still holds the spline as it was. Inserting a point interpolates every
/// channel at it and deleting one removes it from every channel, so channels always have one value per point.
/// </para>
/// <para>
/// <see cref="GetWorldSamples"/> keeps the sampled curve in world space and rebuilds it only when the points, channels
/// or transform changed, so runtime queries such as closest point and point-in-outline are cheap to repeat.
/// </para>
/// </remarks>
public struct Spline : IEntityComponent
{
	/// <summary>The fewest points a spline needs to have a shape: two for a path, three for an outline.</summary>
	public const int MinOpenPoints = 2;

	public const int MinClosedPoints = 3;

	public Spline()
	{
	}

	/// <summary>True for an outline, whose last point joins back to its first; false for a path.</summary>
	public bool Closed;

	public SplineInterpolation Interpolation = SplineInterpolation.CatmullRom;

	/// <summary>The points, in the entity's local space.</summary>
	public Vector3[] Points = [];

	public SplineChannel[] Channels = [];

	/// <summary>The world-space samples last built by <see cref="GetWorldSamples"/>. Runtime state, never saved.</summary>
	[NotSerialized]
	[JsonIgnore]
	private SplineSamples? _worldSamples;

	[JsonIgnore]
	public readonly int PointCount => Points?.Length ?? 0;

	/// <summary>True when there are enough points for a path, or for an outline when <see cref="Closed"/>.</summary>
	[JsonIgnore]
	public readonly bool HasShape => PointCount >= (Closed ? MinClosedPoints : MinOpenPoints);

	/// <summary>
	/// Adds a spline to <paramref name="entity"/> if it has none, and any of <paramref name="channels"/> it lacks, each
	/// with its default value at every point. A component that reads a spline calls this when it is added.
	/// </summary>
	public static void Require(World world, Entity entity, ReadOnlySpan<SplineChannelDeclaration> channels)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (world.HasComponent<Spline>(entity) == false)
		{
			var spline = new Spline();
			spline.EnsureChannels(channels);
			world.AddComponent(entity, spline);
			return;
		}

		world.GetComponent<Spline>(entity).EnsureChannels(channels);
	}

	/// <summary>The index of the channel called <paramref name="name"/>, or -1 when there is none.</summary>
	public readonly int FindChannel(string name)
	{
		var channels = Channels ?? [];
		for (var i = 0; i < channels.Length; i++)
		{
			if (string.Equals(channels[i].Name, name, StringComparison.Ordinal))
			{
				return i;
			}
		}

		return -1;
	}

	/// <summary>A point's value in the named channel, or <paramref name="fallback"/> when there is no such channel.</summary>
	public readonly float GetChannelValue(string name, int point, float fallback)
	{
		var channel = FindChannel(name);

		return channel < 0 ? fallback : Channels[channel].GetValue(point);
	}

	/// <summary>
	/// Every value of the named channel, one per point, or null when there is no such channel. Points the channel has
	/// no value for read its default.
	/// </summary>
	public readonly float[]? GetChannelValues(string name)
	{
		var channel = FindChannel(name);
		if (channel < 0)
		{
			return null;
		}

		return GetChannelValues(channel);
	}

	public readonly float[] GetChannelValues(int channel)
	{
		var values = new float[PointCount];
		for (var i = 0; i < values.Length; i++)
		{
			values[i] = Channels[channel].GetValue(i);
		}

		return values;
	}

	/// <summary>
	/// Adds the declared channels the spline lacks, with their default value at every point, and gives every channel
	/// exactly one value per point.
	/// </summary>
	public void EnsureChannels(ReadOnlySpan<SplineChannelDeclaration> declarations)
	{
		var channels = new List<SplineChannel>(Channels ?? []);
		for (var i = 0; i < declarations.Length; i++)
		{
			if (FindChannel(declarations[i].Name) >= 0)
			{
				continue;
			}

			channels.Add(new SplineChannel
			{
				Name = declarations[i].Name,
				DefaultValue = declarations[i].DefaultValue
			});
		}

		var resized = new SplineChannel[channels.Count];
		for (var i = 0; i < channels.Count; i++)
		{
			var channel = channels[i];
			if (channel.Values is null || channel.Values.Length != PointCount)
			{
				var values = new float[PointCount];
				for (var point = 0; point < values.Length; point++)
				{
					values[point] = channel.GetValue(point);
				}

				channel.Values = values;
			}

			resized[i] = channel;
		}

		Channels = resized;
	}

	/// <summary>Moves one point, in local space.</summary>
	public void SetPoint(int index, Vector3 position)
	{
		ValidatePointIndex(index);

		var points = (Vector3[])Points.Clone();
		points[index] = position;
		Points = points;
	}

	/// <summary>Sets one point's value in one channel.</summary>
	public void SetChannelValue(int channel, int point, float value)
	{
		ValidatePointIndex(point);
		if ((uint)channel >= (uint)(Channels?.Length ?? 0))
		{
			throw new ArgumentOutOfRangeException(nameof(channel));
		}

		var channels = (SplineChannel[])Channels!.Clone();
		var values = GetChannelValues(channel);
		values[point] = value;
		channels[channel].Values = values;
		Channels = channels;
	}

	/// <summary>
	/// Inserts a point on the curve between point <paramref name="segment"/> and the next one, at
	/// <paramref name="t"/> from 0 to 1 along that stretch, with every channel interpolated there. For a closed spline
	/// the last segment runs from the last point back to the first, and the point is added at the end.
	/// </summary>
	/// <returns>The index of the new point.</returns>
	public int InsertPointOnSegment(int segment, float t)
	{
		var segmentCount = Closed ? PointCount : PointCount - 1;
		if (segmentCount < 1 || (uint)segment >= (uint)segmentCount)
		{
			throw new ArgumentOutOfRangeException(nameof(segment));
		}

		var clamped = Math.Clamp(t, 0.0f, 1.0f);
		var position = SplineMath.EvaluateSegment(Points, Closed, Interpolation, segment, clamped);

		return InsertPoint(segment + 1, position, segment, (segment + 1) % PointCount, clamped);
	}

	/// <summary>
	/// Inserts a point at <paramref name="index"/>, before the point there, or at the end when it is the point count.
	/// Channels are interpolated between the neighbours by where <paramref name="position"/> falls between them; a new
	/// first or last point repeats its neighbour's values.
	/// </summary>
	/// <returns>The index of the new point.</returns>
	public int InsertPoint(int index, Vector3 position)
	{
		if ((uint)index > (uint)PointCount)
		{
			throw new ArgumentOutOfRangeException(nameof(index));
		}

		var count = PointCount;
		if (count == 0)
		{
			return InsertPoint(index, position, -1, -1, 0.0f);
		}

		if (index == 0 && Closed == false)
		{
			return InsertPoint(index, position, 0, 0, 0.0f);
		}

		if (index == count && Closed == false)
		{
			return InsertPoint(index, position, count - 1, count - 1, 0.0f);
		}

		var before = (index - 1 + count) % count;
		var after = index % count;
		var chord = Points[after] - Points[before];
		var lengthSquared = chord.LengthSquared();
		var t = lengthSquared > 1e-12f ? Math.Clamp(Vector3.Dot(position - Points[before], chord) / lengthSquared, 0.0f, 1.0f) : 0.5f;

		return InsertPoint(index, position, before, after, t);
	}

	/// <summary>Deletes a point and its value in every channel.</summary>
	public void RemovePoint(int index)
	{
		ValidatePointIndex(index);

		var points = new Vector3[PointCount - 1];
		Array.Copy(Points, 0, points, 0, index);
		Array.Copy(Points, index + 1, points, index, points.Length - index);

		var channels = new SplineChannel[Channels?.Length ?? 0];
		for (var channel = 0; channel < channels.Length; channel++)
		{
			var values = GetChannelValues(channel);
			var remaining = new float[points.Length];
			Array.Copy(values, 0, remaining, 0, index);
			Array.Copy(values, index + 1, remaining, index, remaining.Length - index);
			channels[channel] = Channels![channel];
			channels[channel].Values = remaining;
		}

		Points = points;
		Channels = channels;
	}

	/// <summary>
	/// The curve in the entity's local space, sampled every <paramref name="spacingMeters"/> with its frames and every
	/// channel. Not cached; see <see cref="GetWorldSamples"/>.
	/// </summary>
	public readonly SplineSamples Sample(float spacingMeters = SplineMath.DefaultSpacingMeters)
	{
		return SplineMath.Sample(Points ?? [], Closed, Interpolation, Channels ?? [], spacingMeters);
	}

	/// <summary>
	/// The curve in world space, sampled every metre with its frames and every channel, for runtime queries such as
	/// <see cref="SplineSamples.FindClosest"/> and <see cref="SplineSamples.ContainsXZ"/>. The points are transformed
	/// before sampling, so spacing and distances are in world metres. The result is kept on the component and rebuilt
	/// only when the points, channels, interpolation or <paramref name="localToWorld"/> changed. Call it on the
	/// component in the world, by reference, so the cache is kept.
	/// </summary>
	public SplineSamples GetWorldSamples(in Matrix4x4 localToWorld)
	{
		var signature = ComputeSignature();
		if (_worldSamples is not null &&
		    _worldSamples.Signature == signature &&
		    _worldSamples.LocalToWorld == localToWorld)
		{
			return _worldSamples;
		}

		var points = Points ?? [];
		var worldPoints = new Vector3[points.Length];
		for (var i = 0; i < points.Length; i++)
		{
			worldPoints[i] = Vector3.Transform(points[i], localToWorld);
		}

		var samples = SplineMath.Sample(worldPoints, Closed, Interpolation, Channels ?? [], SplineMath.DefaultSpacingMeters);
		samples.Signature = signature;
		samples.LocalToWorld = localToWorld;
		_worldSamples = samples;

		return samples;
	}

	/// <summary>A hash of everything that shapes the curve: points, channels, interpolation and whether it is closed.</summary>
	internal readonly int ComputeSignature()
	{
		var hash = new HashCode();
		hash.Add(Closed);
		hash.Add(Interpolation);
		var points = Points ?? [];
		hash.Add(points.Length);
		for (var i = 0; i < points.Length; i++)
		{
			hash.Add(points[i]);
		}

		var channels = Channels ?? [];
		hash.Add(channels.Length);
		for (var channel = 0; channel < channels.Length; channel++)
		{
			hash.Add(channels[channel].Name);
			hash.Add(channels[channel].DefaultValue);
			var values = channels[channel].Values ?? [];
			hash.Add(values.Length);
			for (var i = 0; i < values.Length; i++)
			{
				hash.Add(values[i]);
			}
		}

		return hash.ToHashCode();
	}

	private int InsertPoint(int index, Vector3 position, int before, int after, float t)
	{
		var points = new Vector3[PointCount + 1];
		Array.Copy(Points ?? [], 0, points, 0, index);
		points[index] = position;
		Array.Copy(Points ?? [], index, points, index + 1, PointCount - index);

		var channels = new SplineChannel[Channels?.Length ?? 0];
		for (var channel = 0; channel < channels.Length; channel++)
		{
			var values = GetChannelValues(channel);
			var inserted = new float[points.Length];
			Array.Copy(values, 0, inserted, 0, index);
			Array.Copy(values, index, inserted, index + 1, values.Length - index);
			if (before < 0)
			{
				inserted[index] = Channels![channel].DefaultValue;
			}
			else
			{
				inserted[index] = values[before] + ((values[after] - values[before]) * t);
			}

			channels[channel] = Channels![channel];
			channels[channel].Values = inserted;
		}

		Points = points;
		Channels = channels;

		return index;
	}

	private readonly void ValidatePointIndex(int index)
	{
		if ((uint)index >= (uint)PointCount)
		{
			throw new ArgumentOutOfRangeException(nameof(index));
		}
	}
}
