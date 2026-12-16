using System.Numerics;

namespace WolfEngine;

/// <summary>The water at one point, as <see cref="IWaterQueries"/> and <see cref="WaterSurface"/> find it.</summary>
/// <param name="Height">World height of the surface above or below the point.</param>
/// <param name="Normal">The unit surface normal: up on a lake, tilted down a river's slope, and over a wave.</param>
/// <param name="Flow">
/// How fast the surface moves, in metres per second: a river's current, horizontal. Zero on lakes and the ocean,
/// whose waves move the surface but carry nothing along.
/// </param>
/// <param name="Foam">Foam from a river's points, 0 to 1.</param>
/// <param name="Depth">
/// How far the queried point is below the surface, in metres; negative above it. Not how deep the water is.
/// </param>
/// <param name="IsOcean">True when the surface is the ocean's rather than a river's or lake's.</param>
public readonly record struct WaterSample(
	float Height,
	Vector3 Normal,
	Vector3 Flow,
	float Foam,
	float Depth,
	bool IsOcean)
{
	/// <summary>True when the queried point is under the surface.</summary>
	public bool IsSubmerged => Depth > 0.0f;
}

/// <summary>An ocean as a world's water holds it: its sea level and waves, and which look under-water fog uses for it.</summary>
internal sealed record WaterOcean(float SeaLevel, WaterOceanWaves Waves, int Look = 0);

/// <summary>
/// A world's water surface for gameplay: the rivers and lakes of a <see cref="WaterMap"/> and an optional ocean, asked
/// for height, flow and normal at a point. Immutable, so it can be read from any thread while the game thread builds the
/// next one. <see cref="IWaterQueries.GetSurface"/> returns a world's. See docs/water.md.
/// </summary>
/// <remarks>
/// Where an ocean and a river or lake overlap, the higher surface wins, as in the water map. Rivers and lakes are read
/// from the map's half-metre texels the way the renderer reads them, so heights match what is drawn to within the
/// mesh's tessellation. The ocean is its exact wave sum; the drawn grid flattens short waves far from the camera.
/// </remarks>
public sealed class WaterSurface
{
	/// <summary>How far either side of a point a river's slope is measured for its normal.</summary>
	private const float NormalStepMeters = WaterMap.TexelSizeMeters;

	internal WaterSurface(WaterMap map, WaterOcean? ocean)
	{
		Map = map ?? throw new ArgumentNullException(nameof(map));
		Ocean = ocean;
	}

	public static WaterSurface Empty { get; } = new(WaterMap.Empty, null);

	internal WaterMap Map { get; }

	internal WaterOcean? Ocean { get; }

	public bool IsEmpty => Map.IsEmpty && Ocean is null;

	/// <summary>
	/// The water above or below <paramref name="position"/> at <paramref name="timeSeconds"/> on the world's water clock,
	/// or false where there is none. Deterministic: the same surface, point and time always give the same answer.
	/// </summary>
	public bool TrySample(Vector3 position, double timeSeconds, out WaterSample sample)
	{
		var position2 = new Vector2(position.X, position.Z);
		var hasMap = Map.TrySample(position.X, position.Z, out var mapSurface);
		if (Ocean is not null)
		{
			var oceanSurface = Ocean.Waves.Sample(position2, timeSeconds);
			var oceanHeight = Ocean.SeaLevel + oceanSurface.Height;
			if (hasMap == false || oceanHeight > mapSurface.Height)
			{
				sample = new WaterSample(
					oceanHeight,
					oceanSurface.Normal,
					Vector3.Zero,
					0.0f,
					oceanHeight - position.Y,
					IsOcean: true);
				return true;
			}
		}

		if (hasMap == false)
		{
			sample = default;
			return false;
		}

		sample = new WaterSample(
			mapSurface.Height,
			GetMapNormal(position.X, position.Z, mapSurface.Height),
			new Vector3(mapSurface.Flow.X, 0.0f, mapSurface.Flow.Y),
			mapSurface.Foam,
			mapSurface.Height - position.Y,
			IsOcean: false);
		return true;
	}

	/// <summary>The map surface's normal from its slope, measured across the point where both sides hold water.</summary>
	private Vector3 GetMapNormal(float x, float z, float height)
	{
		var slopeX = GetSlope(x, z, height, NormalStepMeters, 0.0f);
		var slopeZ = GetSlope(x, z, height, 0.0f, NormalStepMeters);

		return Vector3.Normalize(new Vector3(-slopeX, 1.0f, -slopeZ));
	}

	private float GetSlope(float x, float z, float height, float stepX, float stepZ)
	{
		var hasBefore = Map.TrySample(x - stepX, z - stepZ, out var before);
		var hasAfter = Map.TrySample(x + stepX, z + stepZ, out var after);
		var step = stepX + stepZ;
		if (hasBefore && hasAfter)
		{
			return (after.Height - before.Height) / (2.0f * step);
		}

		if (hasAfter)
		{
			return (after.Height - height) / step;
		}

		if (hasBefore)
		{
			return (height - before.Height) / step;
		}

		return 0.0f;
	}
}
