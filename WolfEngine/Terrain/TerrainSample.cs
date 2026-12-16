using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>The ground at one point, as <see cref="ITerrainQueries"/> finds it.</summary>
/// <param name="Terrain">The terrain entity whose surface this is.</param>
/// <param name="Point">The point on the surface, in world space.</param>
/// <param name="Normal">The unit surface normal there, in world space.</param>
public readonly record struct TerrainSample(
	Entity Terrain,
	Vector3 Point,
	Vector3 Normal)
{
	/// <summary>The world height of the surface: <see cref="Point"/>'s Y.</summary>
	public float Height => Point.Y;
}
