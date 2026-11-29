using System.Numerics;

namespace WolfEngine;

/// <summary>
/// The water seen through a water map's <see cref="WaterMapShape.Look"/>: how it absorbs light and the colour it
/// scatters back, from the body's material. Under-water fog reads it for wherever the camera is.
/// </summary>
public readonly record struct WaterLook(Vector3 AbsorptionPerMeter, Vector3 ScatterColor);

/// <summary>
/// What a published frame carries of its worlds' water to the render thread: their water maps, which are built once
/// and only read afterwards, and the looks their shapes index. Null on a frame without water.
/// </summary>
public sealed class WaterFrame
{
	public WaterFrame(IReadOnlyList<WaterMap> maps, IReadOnlyList<WaterLook> looks)
	{
		Maps = maps ?? throw new ArgumentNullException(nameof(maps));
		Looks = looks ?? throw new ArgumentNullException(nameof(looks));
	}

	public IReadOnlyList<WaterMap> Maps { get; }

	/// <summary>Indexed by <see cref="WaterMapShape.Look"/>; at most <see cref="WaterRuntimeCache.MaxLooks"/>.</summary>
	public IReadOnlyList<WaterLook> Looks { get; }

	/// <summary>True when the maps hold the same water as <paramref name="other"/>'s, compared by reference.</summary>
	public bool HasSameMaps(IReadOnlyList<WaterMap>? other)
	{
		if (other is null || other.Count != Maps.Count)
		{
			return false;
		}

		for (var i = 0; i < Maps.Count; i++)
		{
			if (ReferenceEquals(Maps[i], other[i]) == false)
			{
				return false;
			}
		}

		return true;
	}
}
