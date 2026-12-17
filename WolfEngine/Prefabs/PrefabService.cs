using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Spawns prefab instances into a world. The first spawn of a prefab loads it and builds its template; later spawns
/// only create entities and copy component values. The engine registers an implementation, and a gameplay module can
/// register its own in its place, such as one that pools instances.
/// </summary>
/// <remarks>
/// Spawning inside a <see cref="World.View{T}"/> loop is safe: entities and components added during the loop are not
/// visited by it. Code that already holds the loaded <see cref="Prefab"/> can call <see cref="Prefab.Instantiate(World)"/>
/// on it and skip the asset lookup.
/// </remarks>
public interface IPrefabService
{
	/// <summary>Spawns an instance of <paramref name="prefab"/> at the pose its root was authored with.</summary>
	/// <returns>The instance's root entity.</returns>
	/// <exception cref="ArgumentException"><paramref name="prefab"/> is empty.</exception>
	/// <exception cref="InvalidOperationException">The prefab asset could not be loaded.</exception>
	Entity Instantiate(World world, AssetRef<Prefab> prefab);

	/// <summary>
	/// Spawns an instance of <paramref name="prefab"/> with its root at <paramref name="position"/> and
	/// <paramref name="rotation"/>, keeping the root's authored scale. With a <paramref name="parent"/>, the pose is
	/// relative to that parent.
	/// </summary>
	/// <returns>The instance's root entity.</returns>
	/// <exception cref="ArgumentException">
	/// <paramref name="prefab"/> is empty, or <paramref name="parent"/> is set but not alive in <paramref name="world"/>.
	/// </exception>
	/// <exception cref="InvalidOperationException">The prefab asset could not be loaded.</exception>
	Entity Instantiate(World world, AssetRef<Prefab> prefab, Vector3 position, Quaternion rotation, Entity parent = default);
}

/// <summary>The engine's <see cref="IPrefabService"/>, which loads prefabs through the asset database.</summary>
internal sealed class PrefabService : IPrefabService
{
	public Entity Instantiate(World world, AssetRef<Prefab> prefab)
	{
		return Resolve(prefab).Instantiate(world);
	}

	public Entity Instantiate(World world, AssetRef<Prefab> prefab, Vector3 position, Quaternion rotation, Entity parent = default)
	{
		return Resolve(prefab).Instantiate(world, position, rotation, parent);
	}

	private static Prefab Resolve(AssetRef<Prefab> prefab)
	{
		if (prefab.IsValid == false)
		{
			throw new ArgumentException("The prefab reference is empty.", nameof(prefab));
		}

		return prefab.Asset
		       ?? throw new InvalidOperationException($"Prefab asset '{prefab.NodeId}' could not be resolved.");
	}
}
