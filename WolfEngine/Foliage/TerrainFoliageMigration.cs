using System.Numerics;

namespace WolfEngine;

/// <summary>
/// Moves foliage from the <see cref="TerrainFoliage"/> data asset a terrain component referenced before foliage moved
/// onto terrain tiles into the terrain asset's <see cref="TerrainAsset.Foliage"/>. See docs/foliage.md.
/// </summary>
/// <remarks>
/// <para>
/// Migration happens in memory, the first time a terrain is drawn or edited, and only while the terrain asset has no
/// foliage of its own, so it runs once per terrain asset and a terrain that already has foliage ignores a stale
/// reference. The editor then saves the result as the header's type list and a <c>.foliage</c> file per tile, and
/// clears the reference.
/// </para>
/// <para>
/// The type list is kept as it was, so instances keep their type indices. A legacy cell whose instances all fall in one
/// cell of a tile's grid, and share it with no other legacy cell, moves with its packed bytes unchanged, so instances are
/// bit-identical; that is every cell when the tile's half-size is a multiple of the cell size, as it is for the default
/// 512 m terrain and 64 m cells. Other instances are packed again across their new cell's bounds, which moves them by
/// less than a millimetre.
/// </para>
/// </remarks>
internal static class TerrainFoliageMigration
{
	/// <summary>
	/// Migrates the component's legacy foliage into its terrain asset when the asset has no foliage yet. Leaves the
	/// component's reference alone; the editor clears it when it saves the migration.
	/// </summary>
	/// <returns>True when foliage moved.</returns>
	public static bool TryMigrate(in TerrainComponent terrain)
	{
		if (terrain.Foliage.IsValid == false ||
		    terrain.TerrainAsset.Asset is not { } terrainAsset ||
		    terrainAsset.Foliage.IsEmpty == false ||
		    terrainAsset.TileCount == 0 ||
		    terrain.Foliage.Asset is not { } legacy ||
		    terrain.TryResolveTileLayout(out var layout) == false)
		{
			return false;
		}

		return Migrate(terrainAsset, legacy, layout);
	}

	/// <summary>Moves a legacy foliage asset's types and instances into a terrain asset that has no foliage.</summary>
	/// <returns>True when foliage moved; false when the terrain already has foliage or the legacy asset is empty.</returns>
	public static bool Migrate(TerrainAsset terrain, TerrainFoliage legacy, TerrainTileLayout layout)
	{
		ArgumentNullException.ThrowIfNull(terrain);
		ArgumentNullException.ThrowIfNull(legacy);

		var foliage = terrain.Foliage;
		if (foliage.IsEmpty == false ||
		    (legacy.Types.Count == 0 && legacy.InstanceCount == 0))
		{
			return false;
		}

		foliage.CellSizeMeters = legacy.ResolvedCellSizeMeters;
		foliage.SetTypes(legacy.Types);

		var targets = new Dictionary<TerrainFoliageCellKey, List<TerrainFoliageCell>>();
		var repacked = new List<FoliageInstance>();
		foreach (var cell in legacy.Cells)
		{
			if (cell.InstanceCount == 0)
			{
				continue;
			}

			if (TryGetSingleTarget(foliage, layout, cell, out var key) == false)
			{
				AddInstances(repacked, cell);
				continue;
			}

			if (targets.TryGetValue(key, out var cells) == false)
			{
				cells = new List<TerrainFoliageCell>();
				targets.Add(key, cells);
			}

			cells.Add(cell);
		}

		foreach (var (key, cells) in targets)
		{
			if (cells.Count > 1)
			{
				foreach (var cell in cells)
				{
					AddInstances(repacked, cell);
				}

				continue;
			}

			var source = cells[0];
			foliage.RestoreCell(key, new TerrainFoliageCell
			{
				X = key.X,
				Z = key.Z,
				BoundsMin = source.BoundsMin,
				BoundsMax = source.BoundsMax,
				Instances = source.Instances
			});
		}

		foliage.MarkChanged();
		if (repacked.Count > 0)
		{
			foliage.AddInstances(layout, repacked);
		}

		foliage.HasUnsavedMigration = true;

		return true;
	}

	private static void AddInstances(List<FoliageInstance> destination, TerrainFoliageCell cell)
	{
		for (var i = 0; i < cell.InstanceCount; i++)
		{
			destination.Add(cell.GetInstance(i));
		}
	}

	/// <summary>The one new cell every instance of a legacy cell falls in, if there is one.</summary>
	private static bool TryGetSingleTarget(
		TerrainFoliageData foliage,
		TerrainTileLayout layout,
		TerrainFoliageCell cell,
		out TerrainFoliageCellKey key)
	{
		key = default;
		for (var i = 0; i < cell.InstanceCount; i++)
		{
			var position = cell.GetInstance(i).Position;
			var instanceKey = foliage.ResolveCell(layout, new Vector2(position.X, position.Z));
			if (i == 0)
			{
				key = instanceKey;
				continue;
			}

			if (instanceKey != key)
			{
				return false;
			}
		}

		return true;
	}
}
