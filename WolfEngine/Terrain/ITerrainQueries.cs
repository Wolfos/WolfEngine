using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Asks a world where its ground is: the terrain surface's height and normal at a point, for placing units, grounding
/// destinations and building navigation grids. Take it as a constructor parameter in a gameplay system or service; the
/// engine registers it, and a gameplay module can register its own to replace it.
/// </summary>
/// <remarks>
/// <para>
/// Queries are world-wide: they answer for every enabled entity with a <see cref="TerrainComponent"/> whose heights are
/// loaded, so gameplay need not know which terrain is under a point. Each terrain is sampled straight along its own up
/// axis through the queried position, so how far above or below the ground the position is does not matter. Where
/// terrains overlap, such as a detailed foreground terrain over a low-resolution background one, the highest surface
/// is the ground, as it is for physics. A hole in a terrain has no surface; a query there answers from another terrain
/// below or above it, or not at all.
/// </para>
/// <para>
/// A world's terrains are checked once per frame, on the first query of the frame: which terrains there are, where
/// they stand, and whether their heights or holes changed. Every other query only samples, so a query is cheap enough
/// to call many times a frame, and a terrain added, moved or edited after the frame's first query is seen from the
/// next frame. Game thread only. See docs/terrain.md.
/// </para>
/// </remarks>
public interface ITerrainQueries
{
	/// <summary>
	/// The terrain surface under or over <paramref name="position"/>: its point, normal and terrain entity. False where
	/// no terrain covers the position, over a hole, and in a world without terrain.
	/// </summary>
	bool TrySample(World world, Vector3 position, out TerrainSample sample);

	/// <summary>
	/// The world height of the terrain surface under or over <paramref name="position"/>, or false where
	/// <see cref="TrySample"/> finds none.
	/// </summary>
	bool TrySampleHeight(World world, Vector3 position, out float height);

	/// <summary>
	/// A number that changes whenever the world's terrain could answer differently: a terrain's heights, holes, height
	/// scale or placement changed, or a terrain was added, removed, enabled, disabled or finished loading. Keep it with
	/// anything built from samples, such as a navigation grid, and build again when it differs. It says nothing about
	/// which area changed, and means nothing across worlds.
	/// </summary>
	int GetVersion(World world);
}
