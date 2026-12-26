using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>Which terrain the scene view's terrain tools work on.</summary>
internal static class TerrainToolTarget
{
	/// <summary>
	/// The first selected terrain, or the scene's first terrain when none is selected. The selection is left alone, so
	/// other entities can be inspected while a terrain tool is active. False when the scene has no terrain.
	/// </summary>
	public static bool TryResolve(World world, IReadOnlyList<Entity> selectedEntities, out Entity terrainEntity)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(selectedEntities);

		for (var i = 0; i < selectedEntities.Count; i++)
		{
			var selected = selectedEntities[i];
			if (world.IsAlive(selected) &&
			    world.HasComponent<TerrainComponent>(selected) &&
			    world.HasComponent<WorldTransform>(selected))
			{
				terrainEntity = selected;
				return true;
			}
		}

		// The lowest index rather than the first in the view, whose order changes as components are removed.
		terrainEntity = default;
		var found = false;
		foreach (var entry in world.View<TerrainComponent>())
		{
			if (world.HasComponent<WorldTransform>(entry.Entity) == false ||
			    (found && entry.Entity.Index >= terrainEntity.Index))
			{
				continue;
			}

			terrainEntity = entry.Entity;
			found = true;
		}

		return found;
	}
}
