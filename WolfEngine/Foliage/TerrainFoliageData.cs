using System.Numerics;
using WolfEngine.AssetPipeline;

namespace WolfEngine;

/// <summary>
/// A cell of a terrain's placed foliage: cell (<see cref="X"/>, <see cref="Z"/>) of <see cref="Tile"/>. Each tile's
/// cell grid starts at the tile's corner with the smallest coordinates, so no cell straddles a tile edge.
/// </summary>
internal readonly record struct TerrainFoliageCellKey(TerrainTileCoordinate Tile, int X, int Z)
{
	public override string ToString() => $"{Tile} cell ({X}, {Z})";
}

/// <summary>
/// The stable id of a placed foliage instance: the tile and cell that store it and its index in that cell. Saving and
/// loading keep every instance's id; an edit of a cell can renumber that cell's instances only.
/// </summary>
internal readonly record struct FoliageInstanceId(TerrainTileCoordinate Tile, int CellX, int CellZ, int Index)
{
	public TerrainFoliageCellKey Cell => new(Tile, CellX, CellZ);

	public override string ToString() => $"{Tile} cell ({CellX}, {CellZ}) #{Index}";
}

/// <summary>
/// A terrain's placed foliage: the foliage types its instances name by index, and per tile the instances whose root
/// lies in that tile, in cells. Held by <see cref="TerrainAsset.Foliage"/>; on disk the type list is in the
/// <c>.terrain</c> header and each tile's cells are in <c>&lt;name&gt;.tiles/&lt;coordinate&gt;.foliage</c>, so painting
/// foliage on a tile touches neither its heights nor another tile's foliage. See docs/foliage.md.
/// </summary>
/// <remarks>
/// <para>
/// Instance positions and rotations are in the terrain entity's local space, as heights are, not relative to their
/// tile. An instance belongs to the tile that contains its root position (<see cref="ResolveTile"/>); one on the edge
/// between two tiles belongs to the tile with the larger coordinate, as <see cref="TerrainTileLayout.GetTileAt"/> has
/// it.
/// </para>
/// <para>
/// Cells are immutable once made: an edit replaces a cell, so a reference to the old one is a snapshot of it for
/// undo. Call <see cref="MarkChanged"/> after a batch of cell edits so runtimes rebuild; the bulk methods mark it
/// themselves.
/// </para>
/// </remarks>
public sealed class TerrainFoliageData
{
	public const float DefaultCellSizeMeters = 64.0f;

	private readonly TerrainAsset _terrain;
	private readonly List<AssetRef<FoliageType>> _types = new();
	private readonly Dictionary<TerrainTileCoordinate, TerrainTileFoliage> _tiles = new();
	private TerrainTileFoliage[] _orderedTiles = [];
	private float _cellSizeMeters = DefaultCellSizeMeters;

	internal TerrainFoliageData(TerrainAsset terrain)
	{
		_terrain = terrain ?? throw new ArgumentNullException(nameof(terrain));
	}

	/// <summary>The terrain asset this foliage belongs to, whose tiles it is stored per.</summary>
	public TerrainAsset Terrain => _terrain;

	/// <summary>The foliage types instances name by index. Shared by every tile.</summary>
	public IReadOnlyList<AssetRef<FoliageType>> Types => _types;

	/// <summary>
	/// Width and depth of a cell, in the terrain's local metres. Can only change while the terrain has no placed
	/// instances, since every instance's cell depends on it.
	/// </summary>
	public float CellSizeMeters
	{
		get => _cellSizeMeters;
		set
		{
			if (float.IsFinite(value) == false || value < 0.01f)
			{
				throw new ArgumentOutOfRangeException(nameof(value), value, "A foliage cell must be at least 1 cm wide.");
			}

			if (value == _cellSizeMeters)
			{
				return;
			}

			if (InstanceCount > 0)
			{
				throw new InvalidOperationException("The foliage cell size can only change while the terrain has no placed foliage.");
			}

			_cellSizeMeters = value;
			MarkChanged();
		}
	}

	/// <summary>The tiles that have placed foliage, row by row: ordered by Y, then X.</summary>
	internal IReadOnlyList<TerrainTileFoliage> Tiles => _orderedTiles;

	/// <summary>Changes whenever instances or types change, so runtime copies know to rebuild. Not saved.</summary>
	public int Revision { get; private set; }

	/// <summary>Changes whenever the type list or the cell size changes, which the terrain header stores. Not saved.</summary>
	public int HeaderRevision { get; private set; }

	/// <summary>
	/// Set when <see cref="TerrainFoliageMigration"/> filled this from an old foliage asset and the editor has not saved
	/// it yet. Not saved.
	/// </summary>
	internal bool HasUnsavedMigration { get; set; }

	/// <summary>True when the terrain has neither foliage types nor placed instances.</summary>
	public bool IsEmpty => _types.Count == 0 && _tiles.Count == 0;

	public int InstanceCount
	{
		get
		{
			var count = 0;
			for (var i = 0; i < _orderedTiles.Length; i++)
			{
				count += _orderedTiles[i].InstanceCount;
			}

			return count;
		}
	}

	public void MarkChanged()
	{
		Revision++;
	}

	internal bool TryGetTile(TerrainTileCoordinate coordinate, out TerrainTileFoliage tile)
	{
		return _tiles.TryGetValue(coordinate, out tile!);
	}

	/// <summary>The index of a type in <see cref="Types"/>, or -1.</summary>
	public int IndexOfType(Guid typeId)
	{
		for (var i = 0; i < _types.Count; i++)
		{
			if (_types[i].NodeId == typeId)
			{
				return i;
			}
		}

		return -1;
	}

	/// <summary>Adds a type to the list, or finds it if it is already there.</summary>
	/// <returns>The type's index, which instances of it use.</returns>
	public int AddType(AssetRef<FoliageType> type)
	{
		if (type.IsValid == false)
		{
			throw new ArgumentException("A foliage type must name an asset.", nameof(type));
		}

		var existing = IndexOfType(type.NodeId);
		if (existing >= 0)
		{
			return existing;
		}

		if (_types.Count > FoliageInstancePacking.MaxTypeIndex)
		{
			throw new InvalidOperationException($"A terrain can use at most {FoliageInstancePacking.MaxTypeIndex + 1} foliage types.");
		}

		_types.Add(type);
		HeaderRevision++;
		MarkChanged();

		return _types.Count - 1;
	}

	/// <summary>
	/// Replaces the type list, keeping every instance's index, as undo and loading do. Every instance must still name a
	/// type in the new list.
	/// </summary>
	public void SetTypes(IReadOnlyList<AssetRef<FoliageType>> types)
	{
		ArgumentNullException.ThrowIfNull(types);

		if (types.Count > FoliageInstancePacking.MaxTypeIndex + 1)
		{
			throw new ArgumentException($"A terrain can use at most {FoliageInstancePacking.MaxTypeIndex + 1} foliage types.", nameof(types));
		}

		if (types.Count < _types.Count &&
		    HighestTypeIndex() >= types.Count)
		{
			throw new InvalidOperationException("Placed foliage names a type the new type list does not have; remove the type with RemoveType instead.");
		}

		_types.Clear();
		_types.AddRange(types);
		HeaderRevision++;
		MarkChanged();
	}

	/// <summary>
	/// Removes a type and every instance of it, and renumbers the types after it, which rewrites every tile that has
	/// foliage of a later type. Removing a type is rare, so this is not incremental.
	/// </summary>
	/// <returns>The tiles whose cells changed, row by row.</returns>
	public IReadOnlyList<TerrainTileCoordinate> RemoveType(int typeIndex)
	{
		if ((uint)typeIndex >= (uint)_types.Count)
		{
			throw new ArgumentOutOfRangeException(nameof(typeIndex), typeIndex, "No foliage type has this index.");
		}

		var touched = new List<TerrainTileCoordinate>();
		var instances = new List<FoliageInstance>();
		for (var tileIndex = 0; tileIndex < _orderedTiles.Length; tileIndex++)
		{
			var tile = _orderedTiles[tileIndex];
			var tileChanged = false;
			foreach (var cell in tile.Cells.ToArray())
			{
				instances.Clear();
				var cellChanged = false;
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var instance = cell.GetInstance(i);
					if (instance.TypeIndex == typeIndex)
					{
						cellChanged = true;
						continue;
					}

					if (instance.TypeIndex > typeIndex)
					{
						instance = instance with { TypeIndex = instance.TypeIndex - 1 };
						cellChanged = true;
					}

					instances.Add(instance);
				}

				if (cellChanged)
				{
					tile.SetCell(cell.X, cell.Z, instances.Count == 0 ? null : TerrainFoliageCell.Create(cell.X, cell.Z, instances));
					tileChanged = true;
				}
			}

			if (tileChanged)
			{
				touched.Add(tile.Coordinate);
			}
		}

		RemoveEmptyTiles();
		_types.RemoveAt(typeIndex);
		HeaderRevision++;
		MarkChanged();

		return touched;
	}

	/// <summary>
	/// The tile an instance at a local XZ position belongs to: the tile containing it, on an edge the one with the larger
	/// coordinate, or the first of the others touching the edge when that one does not exist. A position outside every
	/// tile, such as foliage placed past the edge before tiles existed, belongs to the nearest tile.
	/// </summary>
	/// <exception cref="InvalidOperationException">The terrain has no tiles.</exception>
	public TerrainTileCoordinate ResolveTile(TerrainTileLayout layout, Vector2 localPosition)
	{
		Span<TerrainTileCoordinate> candidates = stackalloc TerrainTileCoordinate[4];
		var count = layout.GetTileCandidatesAt(localPosition, candidates);
		for (var i = 0; i < count; i++)
		{
			if (_terrain.ContainsTile(candidates[i]))
			{
				return candidates[i];
			}
		}

		var tiles = _terrain.Tiles;
		if (tiles.Count == 0)
		{
			throw new InvalidOperationException($"Terrain '{_terrain.Name}' has no tiles to place foliage on.");
		}

		var nearest = tiles[0].Coordinate;
		var nearestDistance = float.MaxValue;
		for (var i = 0; i < tiles.Count; i++)
		{
			var coordinate = tiles[i].Coordinate;
			var minCorner = layout.GetTileMinCorner(coordinate);
			var nearestPoint = Vector2.Clamp(localPosition, minCorner, minCorner + layout.TileSizeMeters);
			var distance = Vector2.DistanceSquared(localPosition, nearestPoint);
			if (distance < nearestDistance)
			{
				nearest = coordinate;
				nearestDistance = distance;
			}
		}

		return nearest;
	}

	/// <summary>The tile and cell an instance at a local XZ position is stored in.</summary>
	internal TerrainFoliageCellKey ResolveCell(TerrainTileLayout layout, Vector2 localPosition)
	{
		var tile = ResolveTile(layout, localPosition);
		var (x, z) = GetCellCoordinates(layout, tile, localPosition);

		return new TerrainFoliageCellKey(tile, x, z);
	}

	/// <summary>
	/// The cell of a tile's grid that a local XZ position falls in. Positions outside the tile give cells outside its
	/// grid, which is how foliage past the terrain's edge is stored.
	/// </summary>
	public (int X, int Z) GetCellCoordinates(TerrainTileLayout layout, TerrainTileCoordinate tile, Vector2 localPosition)
	{
		var offset = localPosition - layout.GetTileMinCorner(tile);

		return (GetGridCoordinate(offset.X, _cellSizeMeters), GetGridCoordinate(offset.Y, _cellSizeMeters));
	}

	internal TerrainFoliageCell? GetCell(TerrainFoliageCellKey key)
	{
		return _tiles.TryGetValue(key.Tile, out var tile) ? tile.GetCell(key.X, key.Z) : null;
	}

	/// <summary>The instance an id names.</summary>
	/// <exception cref="KeyNotFoundException">No instance has this id.</exception>
	internal FoliageInstance GetInstance(FoliageInstanceId id)
	{
		if (TryGetInstance(id, out var instance) == false)
		{
			throw new KeyNotFoundException($"No placed foliage instance has id {id}.");
		}

		return instance;
	}

	internal bool TryGetInstance(FoliageInstanceId id, out FoliageInstance instance)
	{
		if (GetCell(id.Cell) is not { } cell ||
		    (uint)id.Index >= (uint)cell.InstanceCount)
		{
			instance = default;
			return false;
		}

		instance = cell.GetInstance(id.Index);

		return true;
	}

	/// <summary>
	/// Every populated cell, across tiles, whose instances could lie within a local XZ rectangle: the cells each tile's
	/// grid places over the rectangle. Instances in them may still be outside it.
	/// </summary>
	internal IEnumerable<(TerrainFoliageCellKey Key, TerrainFoliageCell Cell)> GetCellsInRegion(
		TerrainTileLayout layout,
		Vector2 regionMin,
		Vector2 regionMax)
	{
		var cells = new List<(TerrainFoliageCellKey Key, TerrainFoliageCell Cell)>();
		CollectCellsInRegion(layout, regionMin, regionMax, cells);
		return cells;
	}

	/// <summary>
	/// Adds the cells in a region to <paramref name="destination"/>, for callers that ask every frame and keep a list
	/// to fill rather than allocate one.
	/// </summary>
	internal void CollectCellsInRegion(
		TerrainTileLayout layout,
		Vector2 regionMin,
		Vector2 regionMax,
		List<(TerrainFoliageCellKey Key, TerrainFoliageCell Cell)> destination)
	{
		ArgumentNullException.ThrowIfNull(destination);
		for (var tileIndex = 0; tileIndex < _orderedTiles.Length; tileIndex++)
		{
			var tile = _orderedTiles[tileIndex];
			var (minX, minZ) = GetCellCoordinates(layout, tile.Coordinate, regionMin);
			var (maxX, maxZ) = GetCellCoordinates(layout, tile.Coordinate, regionMax);
			tile.CollectCellsInRange(minX, minZ, maxX, maxZ, destination);
		}
	}

	/// <summary>
	/// Replaces or removes one cell. Every instance must lie in the cell, as <see cref="ResolveCell"/> places it, and name
	/// a listed type. Call <see cref="MarkChanged"/> after the batch of edits.
	/// </summary>
	internal void ReplaceCell(TerrainFoliageCellKey key, IReadOnlyList<FoliageInstance> instances)
	{
		ArgumentNullException.ThrowIfNull(instances);
		foreach (var instance in instances)
		{
			ValidateTypeIndex(instance.TypeIndex);
		}

		RestoreCell(key, instances.Count == 0 ? null : TerrainFoliageCell.Create(key.X, key.Z, instances));
	}

	/// <summary>
	/// Puts a cell back as a snapshot holds it, or removes it for null, as undo does. Call <see cref="MarkChanged"/> after
	/// the batch of edits.
	/// </summary>
	internal void RestoreCell(TerrainFoliageCellKey key, TerrainFoliageCell? cell)
	{
		if (cell is not null &&
		    (cell.X != key.X || cell.Z != key.Z))
		{
			throw new ArgumentException($"Cell ({cell.X}, {cell.Z}) cannot be stored as {key}.", nameof(cell));
		}

		if (_tiles.TryGetValue(key.Tile, out var tile) == false)
		{
			if (cell is null)
			{
				return;
			}

			tile = new TerrainTileFoliage(key.Tile);
			_tiles.Add(key.Tile, tile);
			RebuildOrder();
		}

		tile.SetCell(key.X, key.Z, cell);
		if (tile.Cells.Count == 0)
		{
			_tiles.Remove(key.Tile);
			RebuildOrder();
		}
	}

	/// <summary>
	/// Adds instances, each to the tile and cell its position belongs in. Instances already placed stay where they are
	/// and keep their ids; the new ones take the next indices of their cells.
	/// </summary>
	/// <returns>The tiles that changed, row by row.</returns>
	public IReadOnlyList<TerrainTileCoordinate> AddInstances(TerrainTileLayout layout, IReadOnlyList<FoliageInstance> instances)
	{
		ArgumentNullException.ThrowIfNull(instances);

		var byCell = GroupByCell(layout, instances);
		var touched = new SortedSet<TerrainTileCoordinate>(Comparer<TerrainTileCoordinate>.Create(TerrainTileCoordinate.CompareRowMajor));
		foreach (var (key, added) in byCell)
		{
			if (GetCell(key) is { } existing)
			{
				var combined = new List<FoliageInstance>(existing.InstanceCount + added.Count);
				for (var i = 0; i < existing.InstanceCount; i++)
				{
					combined.Add(existing.GetInstance(i));
				}

				combined.AddRange(added);
				RestoreCell(key, TerrainFoliageCell.Create(key.X, key.Z, combined));
			}
			else
			{
				RestoreCell(key, TerrainFoliageCell.Create(key.X, key.Z, added));
			}

			touched.Add(key.Tile);
		}

		if (byCell.Count > 0)
		{
			MarkChanged();
		}

		return touched.ToArray();
	}

	/// <summary>
	/// Adds instances placed in world space, such as an importer's trees, to a terrain whose entity has
	/// <paramref name="terrainLocalToWorld"/>: each is moved into the terrain's local space, where instances are stored,
	/// and then added as <see cref="AddInstances"/> adds it, to the tile and cell its position belongs in. Rotation and
	/// scale are taken out of the terrain's transform too; foliage assumes a terrain scaled the same on every axis.
	/// </summary>
	/// <returns>The tiles that changed, row by row.</returns>
	/// <exception cref="ArgumentException">The transform cannot be inverted.</exception>
	public IReadOnlyList<TerrainTileCoordinate> AddWorldInstances(
		TerrainTileLayout layout,
		in Matrix4x4 terrainLocalToWorld,
		IReadOnlyList<FoliageInstance> worldInstances)
	{
		ArgumentNullException.ThrowIfNull(worldInstances);

		if (Matrix4x4.Invert(terrainLocalToWorld, out var worldToLocal) == false ||
		    Matrix4x4.Decompose(terrainLocalToWorld, out var scale, out var rotation, out _) == false ||
		    scale.X == 0.0f ||
		    scale.Y == 0.0f)
		{
			throw new ArgumentException("The terrain's transform cannot be inverted.", nameof(terrainLocalToWorld));
		}

		var toLocalRotation = Quaternion.Inverse(rotation);
		var local = new FoliageInstance[worldInstances.Count];
		for (var i = 0; i < worldInstances.Count; i++)
		{
			var instance = worldInstances[i];
			local[i] = instance with
			{
				Position = Vector3.Transform(instance.Position, worldToLocal),
				Rotation = Quaternion.Normalize(Quaternion.Concatenate(instance.Rotation, toLocalRotation)),
				HeightScale = instance.HeightScale / scale.Y,
				WidthScale = instance.WidthScale / scale.X
			};
		}

		return AddInstances(layout, local);
	}

	/// <summary>Replaces every placed instance of the terrain, keeping the type list.</summary>
	/// <returns>The tiles that had or now have foliage, row by row.</returns>
	public IReadOnlyList<TerrainTileCoordinate> SetInstances(TerrainTileLayout layout, IReadOnlyList<FoliageInstance> instances)
	{
		ArgumentNullException.ThrowIfNull(instances);

		var byCell = GroupByCell(layout, instances);
		var touched = new SortedSet<TerrainTileCoordinate>(
			_tiles.Keys,
			Comparer<TerrainTileCoordinate>.Create(TerrainTileCoordinate.CompareRowMajor));
		_tiles.Clear();
		foreach (var (key, cellInstances) in byCell)
		{
			RestoreCell(key, TerrainFoliageCell.Create(key.X, key.Z, cellInstances));
			touched.Add(key.Tile);
		}

		RebuildOrder();
		MarkChanged();

		return touched.ToArray();
	}

	/// <summary>A copy of one tile's foliage for undo: its cells, which are immutable, or a record that it has none.</summary>
	internal TerrainTileFoliageSnapshot CaptureTile(TerrainTileCoordinate coordinate)
	{
		return _tiles.TryGetValue(coordinate, out var tile)
			? new TerrainTileFoliageSnapshot(coordinate, tile.Cells.ToArray())
			: new TerrainTileFoliageSnapshot(coordinate, []);
	}

	/// <summary>Puts a tile's foliage back as a snapshot holds it, replacing all of its cells.</summary>
	internal void ApplyTile(TerrainTileFoliageSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		foreach (var cell in snapshot.Cells)
		{
			for (var i = 0; i < cell.InstanceCount; i++)
			{
				ValidateTypeIndex(cell.GetInstance(i).TypeIndex);
			}
		}

		_tiles.Remove(snapshot.Coordinate);
		if (snapshot.Cells.Count > 0)
		{
			var tile = new TerrainTileFoliage(snapshot.Coordinate);
			foreach (var cell in snapshot.Cells)
			{
				tile.SetCell(cell.X, cell.Z, cell);
			}

			_tiles.Add(snapshot.Coordinate, tile);
		}

		RebuildOrder();
		MarkChanged();
	}

	/// <summary>Removes every placed instance of one tile, as deleting the tile does.</summary>
	/// <returns>The tile's foliage as it was, to put back on undo.</returns>
	internal TerrainTileFoliageSnapshot RemoveTile(TerrainTileCoordinate coordinate)
	{
		var snapshot = CaptureTile(coordinate);
		if (_tiles.Remove(coordinate))
		{
			RebuildOrder();
			MarkChanged();
		}

		return snapshot;
	}

	/// <summary>Adds a tile a reader built. Its instances must name types the list has.</summary>
	internal void AddLoadedTile(TerrainTileFoliage tile)
	{
		ArgumentNullException.ThrowIfNull(tile);

		if (tile.Cells.Count == 0)
		{
			return;
		}

		_tiles[tile.Coordinate] = tile;
		RebuildOrder();
		MarkChanged();
	}

	/// <summary>Sets the cell size and type list a reader found, without the checks an edit needs.</summary>
	internal void LoadHeader(float cellSizeMeters, IReadOnlyList<AssetRef<FoliageType>> types)
	{
		_cellSizeMeters = float.IsFinite(cellSizeMeters) && cellSizeMeters >= 0.01f ? cellSizeMeters : DefaultCellSizeMeters;
		_types.Clear();
		_types.AddRange(types);
		HeaderRevision++;
		MarkChanged();
	}

	private Dictionary<TerrainFoliageCellKey, List<FoliageInstance>> GroupByCell(
		TerrainTileLayout layout,
		IReadOnlyList<FoliageInstance> instances)
	{
		var byCell = new Dictionary<TerrainFoliageCellKey, List<FoliageInstance>>();
		for (var i = 0; i < instances.Count; i++)
		{
			var instance = instances[i];
			ValidateTypeIndex(instance.TypeIndex);
			if (float.IsFinite(instance.Position.X) == false ||
			    float.IsFinite(instance.Position.Y) == false ||
			    float.IsFinite(instance.Position.Z) == false)
			{
				throw new ArgumentException($"Foliage instance {i} has a position that is not finite.", nameof(instances));
			}

			var key = ResolveCell(layout, new Vector2(instance.Position.X, instance.Position.Z));
			if (byCell.TryGetValue(key, out var cellInstances) == false)
			{
				cellInstances = new List<FoliageInstance>();
				byCell.Add(key, cellInstances);
			}

			cellInstances.Add(instance);
		}

		return byCell;
	}

	private int HighestTypeIndex()
	{
		var highest = -1;
		for (var tileIndex = 0; tileIndex < _orderedTiles.Length; tileIndex++)
		{
			foreach (var cell in _orderedTiles[tileIndex].Cells)
			{
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					highest = Math.Max(highest, cell.GetInstance(i).TypeIndex);
				}
			}
		}

		return highest;
	}

	private void ValidateTypeIndex(int typeIndex)
	{
		if ((uint)typeIndex >= (uint)_types.Count)
		{
			throw new ArgumentOutOfRangeException(nameof(typeIndex), typeIndex, "A foliage instance names a type the terrain does not list.");
		}
	}

	private void RemoveEmptyTiles()
	{
		foreach (var tile in _orderedTiles)
		{
			if (tile.Cells.Count == 0)
			{
				_tiles.Remove(tile.Coordinate);
			}
		}

		RebuildOrder();
	}

	private void RebuildOrder()
	{
		var ordered = _tiles.Values.ToArray();
		Array.Sort(ordered, (left, right) => TerrainTileCoordinate.CompareRowMajor(left.Coordinate, right.Coordinate));
		_orderedTiles = ordered;
	}

	private static int GetGridCoordinate(float offset, float cellSize) =>
		(int)Math.Clamp(Math.Floor((double)offset / cellSize), int.MinValue, int.MaxValue);
}

/// <summary>
/// The placed foliage of one terrain tile: the populated cells of its grid, ordered by Z, then X. On disk it is the
/// terrain's <c>&lt;name&gt;.tiles/&lt;coordinate&gt;.foliage</c> file. Edited through <see cref="TerrainFoliageData"/>.
/// </summary>
internal sealed class TerrainTileFoliage
{
	private readonly List<TerrainFoliageCell> _cells = new();

	internal TerrainTileFoliage(TerrainTileCoordinate coordinate)
	{
		Coordinate = coordinate;
	}

	public TerrainTileCoordinate Coordinate { get; }

	/// <summary>The populated cells, ordered by Z, then X.</summary>
	public IReadOnlyList<TerrainFoliageCell> Cells => _cells;

	public int InstanceCount
	{
		get
		{
			var count = 0;
			for (var i = 0; i < _cells.Count; i++)
			{
				count += _cells[i].InstanceCount;
			}

			return count;
		}
	}

	internal TerrainFoliageCell? GetCell(int x, int z)
	{
		var index = FindCellIndex(x, z);

		return index >= 0 ? _cells[index] : null;
	}

	/// <summary>The populated cells with X from <paramref name="minX"/> to <paramref name="maxX"/> and Z likewise.</summary>
	public IEnumerable<TerrainFoliageCell> GetCellsInRange(int minX, int minZ, int maxX, int maxZ)
	{
		var cells = new List<(TerrainFoliageCellKey Key, TerrainFoliageCell Cell)>();
		CollectCellsInRange(minX, minZ, maxX, maxZ, cells);
		return cells.Select(entry => entry.Cell);
	}

	/// <summary>Adds this tile's cells in a range of cell coordinates to <paramref name="destination"/>, in order.</summary>
	internal void CollectCellsInRange(
		int minX,
		int minZ,
		int maxX,
		int maxZ,
		List<(TerrainFoliageCellKey Key, TerrainFoliageCell Cell)> destination)
	{
		var index = GetCellLowerBound(minX, minZ);
		while (index < _cells.Count)
		{
			var cell = _cells[index];
			if (cell.Z > maxZ) return;

			if (cell.X < minX)
			{
				index = GetCellLowerBound(minX, cell.Z);
				continue;
			}

			if (cell.X > maxX)
			{
				if (cell.Z == maxZ) return;

				index = GetCellLowerBound(minX, cell.Z + 1);
				continue;
			}

			destination.Add((new TerrainFoliageCellKey(Coordinate, cell.X, cell.Z), cell));
			index++;
		}
	}

	/// <summary>Adds a cell a reader built, in file order, which is the sorted order.</summary>
	internal void AddLoadedCell(TerrainFoliageCell cell)
	{
		SetCell(cell.X, cell.Z, cell);
	}

	internal void SetCell(int x, int z, TerrainFoliageCell? cell)
	{
		var index = FindCellIndex(x, z);
		if (index >= 0)
		{
			if (cell is null)
			{
				_cells.RemoveAt(index);
			}
			else
			{
				_cells[index] = cell;
			}
		}
		else if (cell is not null)
		{
			_cells.Insert(~index, cell);
		}
	}

	private int GetCellLowerBound(int x, int z)
	{
		var index = FindCellIndex(x, z);

		return index >= 0 ? index : ~index;
	}

	private int FindCellIndex(int x, int z)
	{
		var low = 0;
		var high = _cells.Count - 1;
		while (low <= high)
		{
			var middle = low + (high - low) / 2;
			var cell = _cells[middle];
			var order = cell.Z != z ? cell.Z.CompareTo(z) : cell.X.CompareTo(x);
			if (order == 0) return middle;

			if (order < 0)
			{
				low = middle + 1;
			}
			else
			{
				high = middle - 1;
			}
		}

		return ~low;
	}
}

/// <summary>
/// One tile's placed foliage as it was: its cells, which are immutable, so holding them is a copy. No cells means the
/// tile had no foliage.
/// </summary>
internal sealed record TerrainTileFoliageSnapshot(TerrainTileCoordinate Coordinate, IReadOnlyList<TerrainFoliageCell> Cells)
{
	public int InstanceCount => Cells.Sum(cell => cell.InstanceCount);
}
