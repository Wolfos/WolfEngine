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
	Lake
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
/// A river or lake. Its render meshes and its part of the water map are built from these points when they change, not
/// each frame, and the water map is what underwater rendering asks where the surface is. See docs/water.md.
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

	/// <summary>A river's centreline from upstream to downstream, or a lake's outline in either winding.</summary>
	public WaterBodyPoint[] Points = [];

	public readonly bool IsValid => Enabled &&
		Points is not null &&
		Points.Length >= (Kind == WaterBodyKind.Lake ? 3 : 2);
}
