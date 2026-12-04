using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>The shape a <see cref="WaterBody"/> describes. See docs/water.md.</summary>
public enum WaterBodyKind
{
	/// <summary>
	/// A surface along a centreline. Each point sets the width, surface height, flow speed and foam there, so a river
	/// slopes downhill, and a steep stretch with high flow and foam is a waterfall.
	/// </summary>
	River,

	/// <summary>A flat surface inside an outline, at the height of the entity's origin. Points are the outline.</summary>
	Lake,

	/// <summary>
	/// The sea: an endless surface at the height of the entity's origin, its sea level, moved by the waves of
	/// <see cref="WaterBody.Ocean"/>. Points are not read. A world has at most one; further oceans are ignored.
	/// </summary>
	Ocean
}

/// <summary>
/// The waves of an ocean <see cref="WaterBody"/>: a fixed set of Gerstner waves built from these settings, so the CPU
/// computes exactly what is drawn. See <see cref="WaterOceanWaves"/> and docs/water.md.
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
	public float WaveHeight = 0.5f;

	/// <summary>The length of the longest wave, crest to crest, in metres. The others are shorter.</summary>
	public float Wavelength = 24.0f;

	/// <summary>Which way the waves travel, in degrees: 0 toward +Z and 90 toward +X.</summary>
	public float DirectionDegrees;

	/// <summary>How far the waves' directions fan out either side of <see cref="DirectionDegrees"/>, in degrees.</summary>
	public float DirectionSpreadDegrees = 35.0f;

	/// <summary>
	/// How sharp the crests are, from 0 for round swells to 1 for crests as sharp as each wave's height allows. Steep
	/// seas are held below the point where crests would fold over.
	/// </summary>
	public float Choppiness = 0.7f;
}

/// <summary>One point of a <see cref="WaterBody"/>, in the entity's local space.</summary>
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
	public float Width = 4.0f;

	/// <summary>River only: how fast the surface moves downstream, in metres per second.</summary>
	public float FlowSpeed = 1.0f;

	/// <summary>
	/// River only: extra foam from 0 to 1, for rapids. Steep stretches foam regardless, so waterfalls need none.
	/// </summary>
	public float Foam;
}

/// <summary>
/// A river, lake or ocean. A river's or lake's render meshes and its part of the water map are built from these points
/// when they change, not each frame, and the water map is what underwater rendering and <see cref="WaterQuery"/> ask
/// where the surface is. An ocean is drawn as a grid that follows the camera. See docs/water.md.
/// </summary>
public struct WaterBody : IEntityComponent
{
	public WaterBody()
	{
	}

	public bool Enabled = true;
	public WaterBodyKind Kind = WaterBodyKind.River;

	/// <summary>A Water material. Other material types are not drawn as water.</summary>
	public AssetRef<Material> Material;

	/// <summary>
	/// A river's centreline from upstream to downstream, or a lake's outline in either winding. An ocean has none.
	/// </summary>
	public WaterBodyPoint[] Points = [];

	/// <summary>Ocean only: its waves.</summary>
	public WaterOceanSettings Ocean = new();

	public readonly bool IsValid
	{
		get
		{
			if (Enabled == false)
			{
				return false;
			}

			if (Kind == WaterBodyKind.Ocean)
			{
				return true;
			}

			return Points is not null &&
				Points.Length >= (Kind == WaterBodyKind.Lake ? 3 : 2);
		}
	}
}
