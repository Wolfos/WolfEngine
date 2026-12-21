using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>The shape a <see cref="WaterBody"/> describes. See docs/water.md.</summary>
public enum WaterBodyKind
{
	/// <summary>
	/// A surface along its spline, the centreline. Each point sets the surface height there, and the spline's water
	/// channels the width, flow speed and foam, so a river slopes downhill, and a steep stretch with high flow and foam is
	/// a waterfall.
	/// </summary>
	River,

	/// <summary>A flat surface inside its spline, the outline, at the height of the entity's origin.</summary>
	Lake,

	/// <summary>
	/// The sea: an endless surface at the height of the entity's origin, its sea level, moved by the waves of
	/// <see cref="WaterBody.Ocean"/>. It needs no spline. A world has at most one; further oceans are ignored.
	/// </summary>
	Ocean
}

/// <summary>
/// The waves of an ocean <see cref="WaterBody"/>: a fixed set of Gerstner waves built from these settings, so the CPU
/// computes exactly what is drawn. See docs/water.md.
/// </summary>
public struct WaterOceanSettings
{
	public WaterOceanSettings()
	{
	}

	/// <summary>
	/// The most the waves together raise the surface above sea level, and lower it below, in metres: half the
	/// crest-to-trough height of the largest swell. Zero is a calm sea.
	/// </summary>
	[Unit("m")]
	public float WaveHeight = 0.5f;

	/// <summary>The length of the longest wave, crest to crest, in metres. The others are shorter.</summary>
	[Unit("m")]
	public float Wavelength = 24.0f;

	/// <summary>Which way the waves travel, in degrees: 0 toward +Z and 90 toward +X.</summary>
	[Unit("°")]
	public float DirectionDegrees;

	/// <summary>How far the waves' directions fan out either side of <see cref="DirectionDegrees"/>, in degrees.</summary>
	[Unit("°")]
	public float DirectionSpreadDegrees = 35.0f;

	/// <summary>
	/// How sharp the crests are, from 0 for round swells to 1 for crests as sharp as each wave's height allows. Steep
	/// seas are held below the point where crests would fold over.
	/// </summary>
	public float Choppiness = 0.7f;

	/// <summary>
	/// The variance of the surface height these settings give, in square metres: half the sum of the squared amplitudes of
	/// the waves built from them. Lets a tool match a wave height to a sea state given as an energy spectrum.
	/// </summary>
	public readonly double GetSurfaceHeightVariance()
	{
		var variance = 0.0;
		foreach (var wave in WaterOceanWaves.Build(this).Waves)
		{
			variance += (double)wave.Amplitude * wave.Amplitude;
		}

		return variance * 0.5;
	}
}

/// <summary>
/// One point of a river or lake with its water channels, from which the engine's importers build a
/// <see cref="WaterBody"/>'s spline. Bodies keep their points on the <see cref="Spline"/>, not in this form.
/// </summary>
public struct WaterBodyPoint
{
	public WaterBodyPoint()
	{
	}

	/// <summary>
	/// For a river, the centre of the surface. For a lake, a corner of the outline; only X and Z are read.
	/// </summary>
	public Vector3 Position;

	/// <summary>River only: the surface's width across the flow, in metres.</summary>
	public float Width = WaterBody.DefaultWidth;

	/// <summary>River only: how fast the surface moves downstream, in metres per second.</summary>
	public float FlowSpeed = WaterBody.DefaultFlowSpeed;

	/// <summary>
	/// River only: extra foam from 0 to 1, for rapids. Steep stretches foam regardless, so waterfalls need none.
	/// </summary>
	public float Foam;
}

/// <summary>
/// A river, lake or ocean. A river's or lake's shape is the <see cref="Spline"/> on the same entity: a river's
/// centreline, with <see cref="WidthChannel"/>, <see cref="FlowSpeedChannel"/> and <see cref="FoamChannel"/> per point,
/// or a lake's outline. Its render meshes and its part of the water map are built from the spline when it changes, not
/// each frame, and the water map is what underwater rendering and <see cref="IWaterQueries"/> ask where the surface is. An
/// ocean needs no spline and is drawn as a grid that follows the camera. See docs/water.md.
/// </summary>
public struct WaterBody : IEntityComponent
{
	/// <summary>The spline channel holding a river's width across the flow at each point, in metres.</summary>
	public const string WidthChannel = "Width";

	/// <summary>The spline channel holding how fast a river moves downstream at each point, in metres per second.</summary>
	public const string FlowSpeedChannel = "FlowSpeed";

	/// <summary>The spline channel holding a river's extra foam at each point, from 0 to 1, for rapids.</summary>
	public const string FoamChannel = "Foam";

	public const float DefaultWidth = 4.0f;
	public const float DefaultFlowSpeed = 1.0f;
	public const float DefaultFoam = 0.0f;

	/// <summary>The channels a water body adds to its spline.</summary>
	public static readonly SplineChannelDeclaration[] SplineChannels =
	[
		new(WidthChannel, DefaultWidth),
		new(FlowSpeedChannel, DefaultFlowSpeed),
		new(FoamChannel, DefaultFoam)
	];

	public WaterBody()
	{
	}

	public bool Enabled = true;
	public WaterBodyKind Kind = WaterBodyKind.River;

	/// <summary>A Water material. Other material types are not drawn as water.</summary>
	public AssetRef<Material> Material;

	/// <summary>Ocean only: its waves.</summary>
	public WaterOceanSettings Ocean = new();

	/// <summary>
	/// Gives a body added in the editor the defaults above, which the editor's zeroed struct lacks, and a spline with the
	/// water channels.
	/// </summary>
	public void ApplyDefaultValues(World world, Entity entity)
	{
		this = new WaterBody();
		Spline.Require(world, entity, SplineChannels);
	}

	/// <summary>
	/// True when the body is enabled and has a shape: an ocean always, a river with a path of two points or more, and a
	/// lake with an outline of three or more. A river reads its spline as a path and a lake as an outline, whether or
	/// not the spline is marked closed.
	/// </summary>
	internal readonly bool IsValidWith(in Spline spline)
	{
		if (Enabled == false)
		{
			return false;
		}

		if (Kind == WaterBodyKind.Ocean)
		{
			return true;
		}

		return spline.PointCount >= (Kind == WaterBodyKind.Lake ? Spline.MinClosedPoints : Spline.MinOpenPoints);
	}

	/// <summary>
	/// The body's spline, or an empty one when its entity has none, as an ocean needs none. A copy: edit the
	/// component in the world to change it.
	/// </summary>
	internal static Spline GetSpline(World world, Entity entity)
	{
		ArgumentNullException.ThrowIfNull(world);

		return world.HasComponent<Spline>(entity) ? world.GetComponent<Spline>(entity) : new Spline();
	}

	/// <summary>
	/// A spline for a body of <paramref name="kind"/> through <paramref name="points"/>, with the water channels. A
	/// lake's is closed and straight from corner to corner, so its outline is exactly the points.
	/// </summary>
	public static Spline CreateSpline(WaterBodyKind kind, ReadOnlySpan<WaterBodyPoint> points)
	{
		var positions = new Vector3[points.Length];
		var widths = new float[points.Length];
		var flowSpeeds = new float[points.Length];
		var foams = new float[points.Length];
		for (var i = 0; i < points.Length; i++)
		{
			positions[i] = points[i].Position;
			widths[i] = points[i].Width;
			flowSpeeds[i] = points[i].FlowSpeed;
			foams[i] = points[i].Foam;
		}

		var lake = kind == WaterBodyKind.Lake;

		return new Spline
		{
			Closed = lake,
			Interpolation = lake ? SplineInterpolation.Linear : SplineInterpolation.CatmullRom,
			Points = positions,
			Channels =
			[
				new SplineChannel { Name = WidthChannel, DefaultValue = DefaultWidth, Values = widths },
				new SplineChannel { Name = FlowSpeedChannel, DefaultValue = DefaultFlowSpeed, Values = flowSpeeds },
				new SplineChannel { Name = FoamChannel, DefaultValue = DefaultFoam, Values = foams }
			]
		};
	}

	/// <summary>
	/// A lake's outline in the entity's local space: its points when the spline is straight from point to point, or the
	/// sampled curve otherwise. Only X and Z are read.
	/// </summary>
	internal static Vector3[] GetLakeOutline(in Spline spline)
	{
		if (spline.Interpolation == SplineInterpolation.Linear)
		{
			return spline.Points ?? [];
		}

		var samples = SplineMath.Sample(spline.Points ?? [], closed: true, spline.Interpolation, []);
		var count = Math.Max(0, samples.Count - 1);

		return samples.Positions[..count].ToArray();
	}
}
