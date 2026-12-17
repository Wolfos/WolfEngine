using System.Numerics;

namespace WolfEngine;

/// <summary>
/// The water seen through a water map's <see cref="WaterMapShape.Look"/>: how it absorbs light and the colour it
/// scatters back, from the body's material. Under-water fog reads it for wherever the camera is.
/// </summary>
internal readonly record struct WaterLook(Vector3 AbsorptionPerMeter, Vector3 ScatterColor);

/// <summary>
/// The ocean a frame draws: its sea level and waves, the look under-water fog uses for it, and each wave's phase at the
/// world's water clock when the frame was gathered, from <see cref="WaterOceanWaves.GetPhases"/>.
/// </summary>
internal sealed record WaterFrameOcean(float SeaLevel, WaterOceanWaves Waves, int Look, float[] Phases);

/// <summary>
/// What a published frame carries of its worlds' water to the render thread: their water maps, which are built once
/// and only read afterwards, the looks their shapes index, and the ocean, if any. Null on a frame without water.
/// </summary>
internal sealed class WaterFrame
{
	public WaterFrame(IReadOnlyList<WaterMap> maps, IReadOnlyList<WaterLook> looks, WaterFrameOcean? ocean = null)
	{
		Maps = maps ?? throw new ArgumentNullException(nameof(maps));
		Looks = looks ?? throw new ArgumentNullException(nameof(looks));
		Ocean = ocean;
	}

	public IReadOnlyList<WaterMap> Maps { get; }

	/// <summary>The ocean of the first of the frame's worlds that has one; a frame draws at most one.</summary>
	public WaterFrameOcean? Ocean { get; }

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
