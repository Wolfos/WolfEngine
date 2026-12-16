using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// The engine's <see cref="IWaterQueries"/>: answers from the per-world water state <see cref="WaterQuery"/> keeps, the
/// same state the renderer draws from and <see cref="WaterSystem"/> advances.
/// </summary>
internal sealed class WaterQueries : IWaterQueries
{
	public bool TrySample(World world, Vector3 position, out WaterSample sample)
	{
		return WaterQuery.TrySample(world, position, out sample);
	}

	public bool TrySample(World world, Vector3 position, double timeSeconds, out WaterSample sample)
	{
		return WaterQuery.TrySample(world, position, timeSeconds, out sample);
	}

	public WaterSurface GetSurface(World world)
	{
		return WaterQuery.GetSurface(world);
	}

	public double GetTimeSeconds(World world)
	{
		return WaterQuery.GetTimeSeconds(world);
	}

	public void SetTimeSeconds(World world, double timeSeconds, bool hold = false)
	{
		WaterQuery.SetTimeSeconds(world, timeSeconds, hold);
	}
}
