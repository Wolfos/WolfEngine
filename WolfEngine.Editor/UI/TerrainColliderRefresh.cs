using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Brings terrain colliders up to date after an edit outside Play mode. Physics queries only re-check bodies whose
/// entities moved, and the authoring scene is never stepped, so without this a query keeps hitting a terrain's old
/// surface: the brush and the tile tool pick through the heights the terrain had when the scene loaded, and a tile
/// added since has no collider at all.
/// </summary>
internal static class TerrainColliderRefresh
{
	/// <summary>Marks every terrain in the world that draws the given terrain asset, so the next query rebuilds its collider.</summary>
	public static void MarkTerrainAssetChanged(World world, Guid terrainAssetId)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (terrainAssetId == Guid.Empty)
		{
			return;
		}

		var entities = new List<Entity>();
		foreach (var entry in world.View<TerrainComponent>())
		{
			if (entry.First.TerrainAsset.NodeId == terrainAssetId)
			{
				entities.Add(entry.Entity);
			}
		}

		for (var i = 0; i < entities.Count; i++)
		{
			world.MarkWorldTransformChanged(entities[i]);
		}
	}

	/// <summary>Marks the terrains drawing any of the assets the snapshots belong to.</summary>
	public static void MarkTerrainAssetsChanged(World world, IReadOnlyList<TerrainTileSnapshot> snapshots)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(snapshots);

		var assetIds = new HashSet<Guid>();
		for (var i = 0; i < snapshots.Count; i++)
		{
			if (assetIds.Add(snapshots[i].AssetId))
			{
				MarkTerrainAssetChanged(world, snapshots[i].AssetId);
			}
		}
	}
}
