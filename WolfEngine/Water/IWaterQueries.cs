using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Asks a world where its water is: surface height, current and normal at a point, for swimming, floating props and
/// anything pushed by a river. Take it as a constructor parameter in a gameplay system or service; the engine registers
/// it, and a gameplay module can register its own to replace it.
/// </summary>
/// <remarks>
/// Answers come from the world's <see cref="WaterBody"/> components, whether or not they are drawn, and the ocean's
/// waves at the world's water clock, which the engine advances by each frame's game time. A query is cheap enough to
/// call many times a frame: a few map lookups, plus a short wave search when there is an ocean. The world's water is
/// checked against its bodies once per frame, so a body added, moved or changed is seen from the next frame. Game
/// thread only; take <see cref="GetSurface"/> to read from other threads. See docs/water.md.
/// </remarks>
public interface IWaterQueries
{
	/// <summary>The water above or below <paramref name="position"/> now, or false where there is none.</summary>
	bool TrySample(World world, Vector3 position, out WaterSample sample);

	/// <summary>
	/// The water above or below <paramref name="position"/> at <paramref name="timeSeconds"/> on the world's water
	/// clock, or false where there is none.
	/// </summary>
	bool TrySample(World world, Vector3 position, double timeSeconds, out WaterSample sample);

	/// <summary>
	/// The world's water as it stands, to sample many points or to read from another thread. It does not follow later
	/// changes to the world's water bodies; take it again for those.
	/// </summary>
	WaterSurface GetSurface(World world);

	/// <summary>
	/// The world's water clock, in seconds: game time since the world started, which stops while the world is paused.
	/// The ocean's waves are drawn at this time.
	/// </summary>
	double GetTimeSeconds(World world);

	/// <summary>
	/// Sets the world's water clock, such as when loading a saved game. With <paramref name="hold"/>, the clock stays
	/// there until set again without it, so the waves stand still, such as for captures and tests.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException"><paramref name="timeSeconds"/> is not finite.</exception>
	void SetTimeSeconds(World world, double timeSeconds, bool hold = false);
}
