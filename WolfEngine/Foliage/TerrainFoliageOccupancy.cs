using System.Numerics;
using System.Runtime.CompilerServices;

namespace WolfEngine;

/// <summary>
/// The ground a terrain's placed foliage stands on, rasterised per cell into bit masks, so detail generation grows no
/// grass through rocks and trunks. Each placed instance covers a circle of its type's
/// <see cref="FoliageType.FootprintRadius"/> times its width scale. A footprint near a cell or tile edge is rasterised
/// into every cell it reaches, on whichever tile, so a cell's mask holds its neighbours' instances too. Derived data:
/// built from the terrain's foliage and never stored. See docs/foliage.md.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Words"/> is what the GPU reads, one <c>uint</c> buffer: first a table with one entry per cell of every
/// tile in the terrain's tile rectangle, row by row of tiles, then within a tile row by row of cells, holding zero for a
/// cell without a mask or the mask's number plus one; then the masks, <see cref="WordsPerMask"/> words each, one bit per
/// texel, row by row. <c>foliage_detail_generate.compute.slang</c>'s <c>IsDetailCandidateOccupied</c> reads it exactly as
/// <see cref="IsOccupied"/> does.
/// </para>
/// <para>
/// Every cell of a tile's grid is <see cref="CellSizeMeters"/> wide, including the last when the tile is not a
/// multiple of it; the part of such a cell past the tile edge is never read, as positions there belong to the
/// neighbouring tile.
/// </para>
/// </remarks>
internal sealed class TerrainFoliageOccupancy
{
	/// <summary>Texel size masks aim for: fine enough for a trunk, coarse enough to stay small.</summary>
	public const float TargetTexelSizeMeters = 0.5f;

	/// <summary>Most texels along a mask's side, which caps a mask at 8 KB for very large cells.</summary>
	public const int MaxMaskResolution = 256;

	/// <summary>Most table entries, beyond which a terrain gets no masks rather than a table of hundreds of megabytes.</summary>
	public const long MaxTableLength = 1 << 24;

	private TerrainFoliageOccupancy(
		TerrainTileLayout layout,
		TerrainTileCoordinate tableMin,
		int tableTilesX,
		int tableTilesY,
		int cellsPerTileX,
		int cellsPerTileZ,
		float cellSizeMeters,
		int maskResolution,
		int tableLength,
		uint[] words,
		int maskCount)
	{
		Layout = layout;
		TableMin = tableMin;
		TableTilesX = tableTilesX;
		TableTilesY = tableTilesY;
		CellsPerTileX = cellsPerTileX;
		CellsPerTileZ = cellsPerTileZ;
		CellSizeMeters = cellSizeMeters;
		MaskResolution = maskResolution;
		TableLength = tableLength;
		Words = words;
		MaskCount = maskCount;
	}

	public TerrainTileLayout Layout { get; }

	/// <summary>The tile with the smallest coordinates of the table's tile rectangle.</summary>
	public TerrainTileCoordinate TableMin { get; }

	public int TableTilesX { get; }

	public int TableTilesY { get; }

	/// <summary>Cells along a tile's X, the last narrower when the tile is not a multiple of the cell size.</summary>
	public int CellsPerTileX { get; }

	public int CellsPerTileZ { get; }

	public float CellSizeMeters { get; }

	/// <summary>Texels along each side of a cell's mask.</summary>
	public int MaskResolution { get; }

	public float TexelSizeMeters => CellSizeMeters / MaskResolution;

	public int WordsPerMask => GetWordsPerMask(MaskResolution);

	/// <summary>Entries in the cell table at the start of <see cref="Words"/>; the masks follow it.</summary>
	public int TableLength { get; }

	/// <summary>The table, then the masks; see the remarks.</summary>
	public uint[] Words { get; }

	/// <summary>Cells with a mask: those any footprint reaches.</summary>
	public int MaskCount { get; }

	/// <summary>
	/// Rasterises a terrain's placed foliage footprints. Instances of tiles the terrain no longer has are left out, as
	/// they are not drawn.
	/// </summary>
	/// <returns>Null when no placed instance has a footprint, so detail generation tests nothing.</returns>
	public static TerrainFoliageOccupancy? Build(TerrainAsset terrain, TerrainTileLayout layout)
	{
		ArgumentNullException.ThrowIfNull(terrain);

		var foliage = terrain.Foliage;
		var radii = new float[foliage.Types.Count];
		var anyFootprint = false;
		for (var i = 0; i < radii.Length; i++)
		{
			var radius = foliage.Types[i].Asset?.FootprintRadius ?? 0.0f;
			radii[i] = float.IsFinite(radius) ? MathF.Max(radius, 0.0f) : 0.0f;
			anyFootprint |= radii[i] > 0.0f;
		}

		if (anyFootprint == false ||
		    foliage.Tiles.Count == 0 ||
		    terrain.TryGetTileBounds(out var tableMin, out var tableMax) == false)
		{
			return null;
		}

		var cellSize = foliage.CellSizeMeters;
		var tileSize = layout.TileSizeMeters;
		var cellsPerTileX = Math.Max((int)MathF.Ceiling(tileSize.X / cellSize - 1e-4f), 1);
		var cellsPerTileZ = Math.Max((int)MathF.Ceiling(tileSize.Y / cellSize - 1e-4f), 1);
		var tableTilesX = tableMax.X - tableMin.X + 1;
		var tableTilesY = tableMax.Y - tableMin.Y + 1;
		var tableLength = (long)tableTilesX * tableTilesY * cellsPerTileX * cellsPerTileZ;
		if (tableLength > MaxTableLength)
		{
			return null;
		}

		var resolution = Math.Clamp((int)MathF.Ceiling(cellSize / TargetTexelSizeMeters), 1, MaxMaskResolution);
		var builder = new Builder(
			terrain,
			layout,
			tableMin,
			tableTilesX,
			tableTilesY,
			cellsPerTileX,
			cellsPerTileZ,
			cellSize,
			resolution);
		foreach (var tile in foliage.Tiles)
		{
			if (terrain.ContainsTile(tile.Coordinate) == false)
			{
				continue;
			}

			foreach (var cell in tile.Cells)
			{
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var instance = cell.GetInstance(i);
					if ((uint)instance.TypeIndex >= (uint)radii.Length)
					{
						continue;
					}

					var radius = radii[instance.TypeIndex] * MathF.Abs(instance.WidthScale);
					if (radius > 0.0f &&
					    float.IsFinite(radius))
					{
						builder.Rasterise(new Vector2(instance.Position.X, instance.Position.Z), radius);
					}
				}
			}
		}

		return builder.Finish((int)tableLength);
	}

	/// <summary>Whether a local XZ position on the terrain is under a placed instance's footprint.</summary>
	public bool IsOccupied(Vector2 localPosition)
	{
		var tile = Layout.GetTileAt(localPosition);
		var tableX = tile.X - TableMin.X;
		var tableY = tile.Y - TableMin.Y;
		if (tableX < 0 ||
		    tableY < 0 ||
		    tableX >= TableTilesX ||
		    tableY >= TableTilesY)
		{
			return false;
		}

		var inTile = localPosition - Layout.GetTileMinCorner(tile);
		var cellX = Math.Clamp((int)MathF.Floor(inTile.X / CellSizeMeters), 0, CellsPerTileX - 1);
		var cellZ = Math.Clamp((int)MathF.Floor(inTile.Y / CellSizeMeters), 0, CellsPerTileZ - 1);
		var entry = Words[GetTableIndex(tableX, tableY, cellX, cellZ)];
		if (entry == 0u)
		{
			return false;
		}

		var inCell = inTile - new Vector2(cellX, cellZ) * CellSizeMeters;
		var texelX = Math.Clamp((int)MathF.Floor(inCell.X / TexelSizeMeters), 0, MaskResolution - 1);
		var texelZ = Math.Clamp((int)MathF.Floor(inCell.Y / TexelSizeMeters), 0, MaskResolution - 1);
		var bit = (texelZ * MaskResolution) + texelX;
		var word = Words[TableLength + ((int)(entry - 1u) * WordsPerMask) + (bit >> 5)];

		return ((word >> (bit & 31)) & 1u) != 0u;
	}

	private int GetTableIndex(int tableX, int tableY, int cellX, int cellZ)
	{
		var tileIndex = (tableY * TableTilesX) + tableX;

		return (((tileIndex * CellsPerTileZ) + cellZ) * CellsPerTileX) + cellX;
	}

	private static int GetWordsPerMask(int resolution) => ((resolution * resolution) + 31) / 32;

	/// <summary>Collects masks while footprints are rasterised, then packs them with the table.</summary>
	private sealed class Builder(
		TerrainAsset terrain,
		TerrainTileLayout layout,
		TerrainTileCoordinate tableMin,
		int tableTilesX,
		int tableTilesY,
		int cellsPerTileX,
		int cellsPerTileZ,
		float cellSize,
		int resolution)
	{
		private readonly Dictionary<int, uint[]> _masks = new();
		private readonly float _texelSize = cellSize / resolution;
		private readonly int _wordsPerMask = GetWordsPerMask(resolution);

		/// <summary>Marks every texel whose centre lies within the circle, in every cell of every tile it reaches.</summary>
		public void Rasterise(Vector2 center, float radius)
		{
			var boxMin = center - new Vector2(radius);
			var boxMax = center + new Vector2(radius);
			var firstTile = layout.GetTileAt(boxMin);
			var lastTile = layout.GetTileAt(boxMax);
			var radiusSquared = radius * radius;
			var firstTileX = Math.Max(firstTile.X, tableMin.X);
			var firstTileY = Math.Max(firstTile.Y, tableMin.Y);
			var lastTileX = Math.Min(lastTile.X, tableMin.X + tableTilesX - 1);
			var lastTileY = Math.Min(lastTile.Y, tableMin.Y + tableTilesY - 1);
			for (var tileY = firstTileY; tileY <= lastTileY; tileY++)
			{
				for (var tileX = firstTileX; tileX <= lastTileX; tileX++)
				{
					var tile = new TerrainTileCoordinate(tileX, tileY);
					if (terrain.ContainsTile(tile) == false)
					{
						continue;
					}

					var tileCorner = layout.GetTileMinCorner(tile);
					var firstCellX = Math.Max((int)MathF.Floor((boxMin.X - tileCorner.X) / cellSize), 0);
					var firstCellZ = Math.Max((int)MathF.Floor((boxMin.Y - tileCorner.Y) / cellSize), 0);
					var lastCellX = Math.Min((int)MathF.Floor((boxMax.X - tileCorner.X) / cellSize), cellsPerTileX - 1);
					var lastCellZ = Math.Min((int)MathF.Floor((boxMax.Y - tileCorner.Y) / cellSize), cellsPerTileZ - 1);
					for (var cellZ = firstCellZ; cellZ <= lastCellZ; cellZ++)
					{
						for (var cellX = firstCellX; cellX <= lastCellX; cellX++)
						{
							var cellCorner = tileCorner + new Vector2(cellX, cellZ) * cellSize;
							RasteriseCell(
								tileX - tableMin.X,
								tileY - tableMin.Y,
								cellX,
								cellZ,
								cellCorner,
								center,
								boxMin,
								boxMax,
								radiusSquared);
						}
					}
				}
			}
		}

		public TerrainFoliageOccupancy? Finish(int tableLength)
		{
			if (_masks.Count == 0)
			{
				return null;
			}

			var words = new uint[tableLength + (_masks.Count * _wordsPerMask)];
			var maskNumber = 0;
			foreach (var tableIndex in _masks.Keys.Order())
			{
				words[tableIndex] = (uint)(maskNumber + 1);
				_masks[tableIndex].CopyTo(words, tableLength + (maskNumber * _wordsPerMask));
				maskNumber++;
			}

			return new TerrainFoliageOccupancy(
				layout,
				tableMin,
				tableTilesX,
				tableTilesY,
				cellsPerTileX,
				cellsPerTileZ,
				cellSize,
				resolution,
				tableLength,
				words,
				_masks.Count);
		}

		private void RasteriseCell(
			int tableX,
			int tableY,
			int cellX,
			int cellZ,
			Vector2 cellCorner,
			Vector2 center,
			Vector2 boxMin,
			Vector2 boxMax,
			float radiusSquared)
		{
			var firstX = Math.Max((int)MathF.Floor((boxMin.X - cellCorner.X) / _texelSize), 0);
			var firstZ = Math.Max((int)MathF.Floor((boxMin.Y - cellCorner.Y) / _texelSize), 0);
			var lastX = Math.Min((int)MathF.Floor((boxMax.X - cellCorner.X) / _texelSize), resolution - 1);
			var lastZ = Math.Min((int)MathF.Floor((boxMax.Y - cellCorner.Y) / _texelSize), resolution - 1);
			uint[]? mask = null;
			for (var texelZ = firstZ; texelZ <= lastZ; texelZ++)
			{
				for (var texelX = firstX; texelX <= lastX; texelX++)
				{
					var texelCenter = cellCorner + new Vector2(texelX + 0.5f, texelZ + 0.5f) * _texelSize;
					if (Vector2.DistanceSquared(texelCenter, center) > radiusSquared)
					{
						continue;
					}

					mask ??= GetMask(tableX, tableY, cellX, cellZ);
					var bit = (texelZ * resolution) + texelX;
					mask[bit >> 5] |= 1u << (bit & 31);
				}
			}
		}

		private uint[] GetMask(int tableX, int tableY, int cellX, int cellZ)
		{
			var tileIndex = (tableY * tableTilesX) + tableX;
			var tableIndex = (((tileIndex * cellsPerTileZ) + cellZ) * cellsPerTileX) + cellX;
			if (_masks.TryGetValue(tableIndex, out var mask) == false)
			{
				mask = new uint[_wordsPerMask];
				_masks.Add(tableIndex, mask);
			}

			return mask;
		}
	}
}

/// <summary>
/// Keeps one <see cref="TerrainFoliageOccupancy"/> per terrain asset, rebuilt when its foliage, its tiles, its tile
/// size or a type's footprint changes. Main thread only.
/// </summary>
internal sealed class TerrainFoliageOccupancyCache
{
	private readonly ConditionalWeakTable<TerrainAsset, Entry> _entries = new();

	/// <returns>Null when no placed instance of the terrain has a footprint.</returns>
	public TerrainFoliageOccupancy? Resolve(TerrainAsset terrain, TerrainTileLayout layout)
	{
		ArgumentNullException.ThrowIfNull(terrain);

		var foliage = terrain.Foliage;
		if (foliage.Tiles.Count == 0)
		{
			return null;
		}

		var signature = new object?[foliage.Types.Count + 3];
		signature[0] = foliage.Revision;
		signature[1] = terrain.Revision;
		signature[2] = layout.TileSizeMeters;
		for (var i = 0; i < foliage.Types.Count; i++)
		{
			signature[3 + i] = foliage.Types[i].Asset?.FootprintRadius;
		}

		if (_entries.TryGetValue(terrain, out var entry) &&
		    entry.Signature.AsSpan().SequenceEqual(signature))
		{
			return entry.Occupancy;
		}

		var occupancy = TerrainFoliageOccupancy.Build(terrain, layout);
		_entries.AddOrUpdate(terrain, new Entry(occupancy, signature));

		return occupancy;
	}

	private sealed record Entry(TerrainFoliageOccupancy? Occupancy, object?[] Signature);
}
