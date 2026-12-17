using System.Numerics;
using System.Text;

namespace WolfEngine.AssetPipeline;

/// <summary>
/// Reads and writes a terrain tile's placed foliage: <c>&lt;name&gt;.tiles/&lt;coordinate&gt;.foliage</c>, next to the
/// tile's <c>.terraintile</c>. The terrain header holds the foliage types and cell size the tiles share. A tile without
/// placed foliage has no file. See docs/foliage.md for the format.
/// </summary>
internal static class TerrainFoliageSerializer
{
	/// <summary>The extension of a tile's foliage file inside the terrain's tile folder.</summary>
	public const string FileExtension = ".foliage";

	/// <summary>The foliage file version this code writes.</summary>
	public const int CurrentVersion = 1;

	private static ReadOnlySpan<byte> Magic => "WETF"u8;

	/// <summary>The foliage file of one tile.</summary>
	public static string GetFoliagePath(string terrainPath, TerrainTileCoordinate coordinate)
	{
		return Path.Combine(TerrainAssetSerializer.GetTilesDirectory(terrainPath), coordinate.FileStem + FileExtension);
	}

	/// <summary>
	/// Writes one tile's foliage file from the terrain's current foliage, or deletes it when the tile has none.
	/// </summary>
	public static void WriteTile(string terrainPath, TerrainFoliageData foliage, TerrainTileCoordinate coordinate)
	{
		ArgumentNullException.ThrowIfNull(foliage);

		IReadOnlyList<TerrainFoliageCell> cells = foliage.TryGetTile(coordinate, out var tile) ? tile.Cells : [];
		WriteTile(terrainPath, coordinate, foliage.CellSizeMeters, cells);
	}

	/// <summary>Writes one tile's foliage file, or deletes it when there are no cells.</summary>
	public static void WriteTile(string terrainPath, TerrainTileCoordinate coordinate, float cellSizeMeters, IReadOnlyList<TerrainFoliageCell> cells)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(terrainPath);
		ArgumentNullException.ThrowIfNull(cells);

		var path = GetFoliagePath(terrainPath, coordinate);
		if (cells.Count == 0)
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}

			return;
		}

		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		using var buffer = new MemoryStream();
		Write(buffer, coordinate, cellSizeMeters, cells);
		var tempPath = path + ".tmp";
		File.WriteAllBytes(tempPath, buffer.ToArray());
		File.Move(tempPath, path, true);
	}

	/// <summary>Writes every tile's foliage file and deletes foliage files of tiles that have no foliage.</summary>
	public static void WriteAll(string terrainPath, TerrainAsset terrain)
	{
		ArgumentNullException.ThrowIfNull(terrain);

		var foliage = terrain.Foliage;
		for (var i = 0; i < foliage.Tiles.Count; i++)
		{
			WriteTile(terrainPath, foliage, foliage.Tiles[i].Coordinate);
		}

		var tilesDirectory = TerrainAssetSerializer.GetTilesDirectory(terrainPath);
		if (Directory.Exists(tilesDirectory) == false)
		{
			return;
		}

		foreach (var path in Directory.GetFiles(tilesDirectory, "*" + FileExtension))
		{
			if (TerrainTileCoordinate.TryParse(Path.GetFileNameWithoutExtension(path), out var coordinate) &&
			    foliage.TryGetTile(coordinate, out _))
			{
				continue;
			}

			File.Delete(path);
		}
	}

	/// <summary>
	/// Reads the foliage file of every tile the terrain has into <see cref="TerrainAsset.Foliage"/>. Call after the
	/// header's type list is loaded. Foliage files of tiles the terrain does not list are ignored.
	/// </summary>
	public static void ReadAll(string terrainPath, TerrainAsset terrain)
	{
		ArgumentNullException.ThrowIfNull(terrain);

		for (var i = 0; i < terrain.Tiles.Count; i++)
		{
			var coordinate = terrain.Tiles[i].Coordinate;
			var path = GetFoliagePath(terrainPath, coordinate);
			if (File.Exists(path) == false)
			{
				continue;
			}

			using var stream = File.OpenRead(path);
			var tile = Read(stream, coordinate, terrain.Foliage.CellSizeMeters, path);
			terrain.Foliage.AddLoadedTile(tile);
		}
	}

	/// <summary>
	/// Writes a tile's foliage: its coordinate, the cell size its cells were made with, then each cell's coordinates,
	/// quantisation bounds and packed instances, then the detail paint section, which is empty until override paint is
	/// built.
	/// </summary>
	public static void Write(Stream stream, TerrainTileCoordinate coordinate, float cellSizeMeters, IReadOnlyList<TerrainFoliageCell> cells)
	{
		ArgumentNullException.ThrowIfNull(stream);
		ArgumentNullException.ThrowIfNull(cells);

		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(CurrentVersion);
		writer.Write(coordinate.X);
		writer.Write(coordinate.Y);
		writer.Write(cellSizeMeters);
		writer.Write(cells.Count);
		for (var i = 0; i < cells.Count; i++)
		{
			var cell = cells[i];
			writer.Write(cell.X);
			writer.Write(cell.Z);
			WriteVector(writer, cell.BoundsMin);
			WriteVector(writer, cell.BoundsMax);
			writer.Write(cell.InstanceCount);
			writer.Write(cell.Instances, 0, cell.InstanceCount * FoliageInstancePacking.SizeInBytes);
		}

		// Detail override paint: a count of painted cells, none until the brush exists.
		writer.Write(0);
	}

	/// <summary>Reads a tile's foliage, checking it belongs at <paramref name="expectedCoordinate"/> and uses the terrain's cell size.</summary>
	public static TerrainTileFoliage Read(Stream stream, TerrainTileCoordinate expectedCoordinate, float expectedCellSizeMeters, string description)
	{
		ArgumentNullException.ThrowIfNull(stream);

		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		var magic = reader.ReadBytes(Magic.Length);
		if (magic.AsSpan().SequenceEqual(Magic) == false)
		{
			throw new InvalidDataException($"Terrain foliage '{description}' has an invalid header.");
		}

		var version = reader.ReadInt32();
		if (version != CurrentVersion)
		{
			throw new InvalidDataException($"Terrain foliage '{description}' has unsupported version {version}. Expected {CurrentVersion}.");
		}

		var coordinate = new TerrainTileCoordinate(reader.ReadInt32(), reader.ReadInt32());
		if (coordinate != expectedCoordinate)
		{
			throw new InvalidDataException($"Terrain foliage '{description}' holds tile {coordinate}, not {expectedCoordinate}.");
		}

		var cellSize = reader.ReadSingle();
		if (cellSize != expectedCellSizeMeters)
		{
			throw new InvalidDataException(
				$"Terrain foliage '{description}' uses {cellSize} m cells; the terrain's are {expectedCellSizeMeters} m.");
		}

		var tile = new TerrainTileFoliage(coordinate);
		var cellCount = reader.ReadInt32();
		if (cellCount < 0)
		{
			throw new InvalidDataException($"Terrain foliage '{description}' has a negative cell count.");
		}

		for (var i = 0; i < cellCount; i++)
		{
			var x = reader.ReadInt32();
			var z = reader.ReadInt32();
			var boundsMin = ReadVector(reader);
			var boundsMax = ReadVector(reader);
			var instanceCount = reader.ReadInt32();
			var length = (long)instanceCount * FoliageInstancePacking.SizeInBytes;
			if (instanceCount <= 0 || length > stream.Length - stream.Position)
			{
				throw new InvalidDataException($"Terrain foliage '{description}' has a cell with an invalid instance count.");
			}

			var instances = reader.ReadBytes((int)length);
			tile.AddLoadedCell(new TerrainFoliageCell
			{
				X = x,
				Z = z,
				BoundsMin = boundsMin,
				BoundsMax = boundsMax,
				Instances = instances
			});
		}

		var paintedCellCount = reader.ReadInt32();
		if (paintedCellCount != 0)
		{
			throw new InvalidDataException($"Terrain foliage '{description}' holds detail paint, which this version cannot read.");
		}

		return tile;
	}

	/// <summary>Appends a tile's cells to a cooked terrain; <see cref="ReadCookedTile"/> reads them back.</summary>
	internal static void WriteCookedTile(BinaryWriter writer, TerrainTileFoliage tile)
	{
		writer.Write(tile.Coordinate.X);
		writer.Write(tile.Coordinate.Y);
		writer.Write(tile.Cells.Count);
		for (var i = 0; i < tile.Cells.Count; i++)
		{
			var cell = tile.Cells[i];
			writer.Write(cell.X);
			writer.Write(cell.Z);
			WriteVector(writer, cell.BoundsMin);
			WriteVector(writer, cell.BoundsMax);
			writer.Write(cell.InstanceCount);
			writer.Write(cell.Instances, 0, cell.InstanceCount * FoliageInstancePacking.SizeInBytes);
		}
	}

	internal static TerrainTileFoliage ReadCookedTile(BinaryReader reader)
	{
		var tile = new TerrainTileFoliage(new TerrainTileCoordinate(reader.ReadInt32(), reader.ReadInt32()));
		var cellCount = reader.ReadInt32();
		for (var i = 0; i < cellCount; i++)
		{
			var x = reader.ReadInt32();
			var z = reader.ReadInt32();
			var boundsMin = ReadVector(reader);
			var boundsMax = ReadVector(reader);
			var instanceCount = reader.ReadInt32();
			tile.AddLoadedCell(new TerrainFoliageCell
			{
				X = x,
				Z = z,
				BoundsMin = boundsMin,
				BoundsMax = boundsMax,
				Instances = reader.ReadBytes(instanceCount * FoliageInstancePacking.SizeInBytes)
			});
		}

		return tile;
	}

	private static void WriteVector(BinaryWriter writer, Vector3 value)
	{
		writer.Write(value.X);
		writer.Write(value.Y);
		writer.Write(value.Z);
	}

	private static Vector3 ReadVector(BinaryReader reader)
	{
		return new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
	}
}
