using System.Numerics;

namespace WolfEngine;

/// <summary>One sample along a river's centreline, at an even spacing from its source.</summary>
/// <param name="Position">The centre of the surface.</param>
/// <param name="Tangent">The unit direction downstream, along the surface, so it points down a waterfall.</param>
/// <param name="Right">The unit horizontal direction across the flow, to the right looking downstream.</param>
/// <param name="Distance">Metres along the centreline from the first sample.</param>
internal readonly record struct WaterPathSample(
	Vector3 Position,
	Vector3 Tangent,
	Vector3 Right,
	float Width,
	float FlowSpeed,
	float Foam,
	float Distance);

/// <summary>
/// Samples a river's spline into an evenly spaced centreline with its water channels, through
/// <see cref="SplineMath.Sample"/>. The render meshes and the water map are both built from these samples, so what is
/// drawn and what the water map says always describe the same surface.
/// </summary>
internal static class WaterRiverPath
{
	public const float DefaultSpacingMeters = SplineMath.DefaultSpacingMeters;

	/// <summary>
	/// The centreline along <paramref name="spline"/>, read as a path from its first point to its last whether or not
	/// it is closed, sampled every <paramref name="spacingMeters"/>. Width, flow speed and foam come from the spline's
	/// water channels, interpolated linearly between points; a missing channel reads its default. Points closer together
	/// than a millimetre are merged.
	/// </summary>
	public static WaterPathSample[] Sample(in Spline spline, float spacingMeters = DefaultSpacingMeters)
	{
		var points = spline.Points ?? [];
		SplineChannel[] channels =
		[
			GetChannel(spline, WaterBody.WidthChannel, WaterBody.DefaultWidth),
			GetChannel(spline, WaterBody.FlowSpeedChannel, WaterBody.DefaultFlowSpeed),
			GetChannel(spline, WaterBody.FoamChannel, WaterBody.DefaultFoam)
		];

		var sampled = SplineMath.Sample(points, closed: false, spline.Interpolation, channels, spacingMeters);
		var widths = sampled.GetChannel(0);
		var flowSpeeds = sampled.GetChannel(1);
		var foams = sampled.GetChannel(2);
		var samples = new WaterPathSample[sampled.Count];
		for (var i = 0; i < samples.Length; i++)
		{
			samples[i] = new WaterPathSample(
				sampled.Positions[i],
				sampled.Tangents[i],
				sampled.Rights[i],
				Math.Max(0.01f, widths[i]),
				Math.Max(0.0f, flowSpeeds[i]),
				Math.Clamp(foams[i], 0.0f, 1.0f),
				sampled.Distances[i]);
		}

		return samples;
	}

	/// <summary>The centreline through <paramref name="points"/>, as a river's spline through them would give.</summary>
	public static WaterPathSample[] Sample(ReadOnlySpan<WaterBodyPoint> points, float spacingMeters = DefaultSpacingMeters)
	{
		return Sample(WaterBody.CreateSpline(WaterBodyKind.River, points), spacingMeters);
	}

	private static SplineChannel GetChannel(in Spline spline, string name, float defaultValue)
	{
		var index = spline.FindChannel(name);
		if (index >= 0)
		{
			return spline.Channels[index];
		}

		return new SplineChannel { Name = name, DefaultValue = defaultValue };
	}
}
