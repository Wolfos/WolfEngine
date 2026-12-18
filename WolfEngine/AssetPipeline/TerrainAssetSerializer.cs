using System.Globalization;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WolfEngine.Rendering;

namespace WolfEngine.AssetPipeline;

/// <summary>
/// Reads and writes a terrain's source files: the <c>.terrain</c> header and one <c>.terraintile</c> file per tile in
/// the terrain's tile folder. Also reads the one-heightmap format terrains were saved in before tiles, as a single
/// tile at <see cref="TerrainTileCoordinate.Origin"/>. See docs/terrain.md for the formats.
/// </summary>
public static class TerrainAssetSerializer
{
	/// <summary>The <c>Format</c> value of a terrain header.</summary>
	public const string HeaderFormat = "WolfEngine.Terrain";

	/// <summary>The header version this code writes. Version 1 is the one-heightmap binary format.</summary>
	public const int CurrentVersion = 2;

	/// <summary>The tile file version this code writes. Version 2 added the hole mask; version 1 files have no holes.</summary>
	public const int CurrentTileVersion = 2;

	private static ReadOnlySpan<byte> LegacyMagic => "WETR"u8;
	private static ReadOnlySpan<byte> TileMagic => "WETT"u8;

	/// <summary>The folder a terrain's tiles are in: its file name without extension, plus <see cref="TerrainAsset.TilesFolderSuffix"/>.</summary>
	public static string GetTilesDirectory(string terrainPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(terrainPath);

		var directory = Path.GetDirectoryName(terrainPath) ?? string.Empty;

		return Path.Combine(directory, Path.GetFileNameWithoutExtension(terrainPath) + TerrainAsset.TilesFolderSuffix);
	}

	/// <summary>The height and layer file of one tile.</summary>
	public static string GetTilePath(string terrainPath, TerrainTileCoordinate coordinate)
	{
		return Path.Combine(GetTilesDirectory(terrainPath), coordinate.FileStem + TerrainAsset.TileFileExtension);
	}

	/// <summary>Whether a terrain file is in the one-heightmap format saved before tiles.</summary>
	public static bool IsLegacyFormat(string terrainPath)
	{
		using var stream = File.OpenRead(terrainPath);
		Span<byte> magic = stackalloc byte[4];

		return stream.Read(magic) == magic.Length && magic.SequenceEqual(LegacyMagic);
	}

	/// <summary>
	/// Writes the header and every tile, and deletes tile files of tiles the terrain no longer has. A terrain in the
	/// one-heightmap format is converted: its file becomes the header and its heightmap the origin tile.
	/// </summary>
	public static void Write(string path, TerrainAsset terrainAsset)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentNullException.ThrowIfNull(terrainAsset);

		for (var i = 0; i < terrainAsset.Tiles.Count; i++)
		{
			WriteTile(path, terrainAsset.Tiles[i]);
		}

		DeleteStaleTiles(path, terrainAsset);
		TerrainFoliageSerializer.WriteAll(path, terrainAsset);
		WriteHeader(path, terrainAsset);
	}

	/// <summary>Writes only the header: the shared settings and the tile list.</summary>
	public static void WriteHeader(string path, TerrainAsset terrainAsset)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentNullException.ThrowIfNull(terrainAsset);

		var directory = Path.GetDirectoryName(path);
		if (string.IsNullOrWhiteSpace(directory) == false)
		{
			Directory.CreateDirectory(directory);
		}

		using var buffer = new MemoryStream();
		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
		{
			writer.WriteStartObject();
			writer.WriteString("Format", HeaderFormat);
			writer.WriteNumber("Version", CurrentVersion);
			WriteVector(writer, "TileSizeMeters", terrainAsset.TileSizeMeters.X, terrainAsset.TileSizeMeters.Y);
			writer.WriteNumber("HeightScaleMeters", terrainAsset.HeightScaleMeters);
			WriteResolution(writer, "HeightmapResolution", terrainAsset.HeightmapWidth, terrainAsset.HeightmapHeight);
			WriteResolution(writer, "LayerMapResolution", terrainAsset.LayerMapWidth, terrainAsset.LayerMapHeight);
			if (terrainAsset.LayerSet.IsValid)
			{
				writer.WriteString("LayerSet", terrainAsset.LayerSet.NodeId.ToString("D"));
			}
			else
			{
				writer.WriteNull("LayerSet");
			}

			writer.WriteStartArray("Tiles");
			for (var i = 0; i < terrainAsset.Tiles.Count; i++)
			{
				writer.WriteStringValue(terrainAsset.Tiles[i].Coordinate.FileStem);
			}

			writer.WriteEndArray();
			WriteFoliage(writer, terrainAsset.Foliage);
			writer.WriteEndObject();
		}

		buffer.WriteByte((byte)'\n');
		WriteAtomically(path, buffer.ToArray());
	}

	/// <summary>Writes one tile's file. The header's tile list is not changed.</summary>
	public static void WriteTile(string terrainPath, TerrainTile tile)
	{
		ArgumentNullException.ThrowIfNull(tile);

		var tilePath = GetTilePath(terrainPath, tile.Coordinate);
		Directory.CreateDirectory(Path.GetDirectoryName(tilePath)!);
		using var buffer = new MemoryStream();
		WriteTile(
			buffer,
			tile.Coordinate,
			tile.Heightmap.MipLevels[0],
			tile.LayerIndexMap.MipLevels[0],
			tile.LayerWeightMap.MipLevels[0],
			tile.HoleMask?.MipLevels[0]);
		WriteAtomically(tilePath, buffer.ToArray());
	}

	/// <summary>Writes a tile from a snapshot, or deletes its file when the snapshot records the tile as absent.</summary>
	internal static void WriteTile(string terrainPath, in TerrainTileSnapshot snapshot)
	{
		var tilePath = GetTilePath(terrainPath, snapshot.Coordinate);
		if (snapshot.Exists == false)
		{
			if (File.Exists(tilePath))
			{
				File.Delete(tilePath);
			}

			return;
		}

		Directory.CreateDirectory(Path.GetDirectoryName(tilePath)!);
		using var buffer = new MemoryStream();
		WriteTile(
			buffer,
			snapshot.Coordinate,
			snapshot.Heightmap!.MipLevels[0],
			snapshot.LayerIndexMap!.MipLevels[0],
			snapshot.LayerWeightMap!.MipLevels[0],
			snapshot.HoleMask?.MipLevels[0]);
		WriteAtomically(tilePath, buffer.ToArray());
	}

	/// <summary>Reads a terrain from its header and tile files, or from a file in the one-heightmap format.</summary>
	public static TerrainAsset Read(string path, string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		var bytes = File.ReadAllBytes(path);
		if (bytes.AsSpan().StartsWith(LegacyMagic))
		{
			using var legacyStream = new MemoryStream(bytes, false);

			return ReadLegacy(legacyStream, name);
		}

		var header = ReadHeader(bytes, path);
		var terrain = new TerrainAsset(
			name,
			header.HeightmapWidth,
			header.HeightmapHeight,
			header.LayerMapWidth,
			header.LayerMapHeight);
		if (header.TileSizeMeters.X > 0.0f &&
		    header.TileSizeMeters.Y > 0.0f)
		{
			terrain.TileSizeMeters = header.TileSizeMeters;
		}

		if (header.HeightScaleMeters > 0.0f)
		{
			terrain.HeightScaleMeters = header.HeightScaleMeters;
		}

		if (header.LayerSetId != Guid.Empty)
		{
			terrain.LayerSet = new AssetRef<TerrainLayerSet> { NodeId = header.LayerSetId };
		}

		terrain.Foliage.LoadHeader(
			header.FoliageCellSizeMeters,
			header.FoliageTypeIds.Select(id => new AssetRef<FoliageType> { NodeId = id }).ToArray());
		var tilePaths = new string[header.Tiles.Count];
		for (var i = 0; i < header.Tiles.Count; i++)
		{
			var coordinate = header.Tiles[i];
			tilePaths[i] = GetTilePath(path, coordinate);
			if (File.Exists(tilePaths[i]) == false)
			{
				throw new FileNotFoundException($"Terrain '{name}' lists tile {coordinate}, but its file is missing.", tilePaths[i]);
			}
		}

		// Tiles are read and their layer mips generated in parallel, since that is most of a large terrain's load and
		// tiles do not depend on each other. They are added in the file's order, and the first tile in that order to
		// fail reports its own exception, as a sequential read would.
		var tiles = new TerrainTile?[header.Tiles.Count];
		var failures = new ExceptionDispatchInfo?[header.Tiles.Count];
		Parallel.For(0, header.Tiles.Count, i =>
		{
			try
			{
				var coordinate = header.Tiles[i];
				using var tileStream = File.OpenRead(tilePaths[i]);
				var maps = ReadTile(tileStream, coordinate, tilePaths[i]);
				tiles[i] = TerrainTile.Create(name, coordinate, maps.Heights, maps.LayerIndices, maps.LayerWeights, maps.Holes);
			}
			catch (Exception exception)
			{
				failures[i] = ExceptionDispatchInfo.Capture(exception);
			}
		});

		for (var i = 0; i < tiles.Length; i++)
		{
			failures[i]?.Throw();
			terrain.AddLoadedTile(tiles[i]!);
		}

		TerrainFoliageSerializer.ReadAll(path, terrain);

		return terrain;
	}

	/// <summary>The shared settings and tile list of a terrain file, without reading its tiles.</summary>
	internal static TerrainHeader ReadHeader(string path)
	{
		var bytes = File.ReadAllBytes(path);
		if (bytes.AsSpan().StartsWith(LegacyMagic))
		{
			using var legacyStream = new MemoryStream(bytes, false);
			var legacy = ReadLegacy(legacyStream, Path.GetFileNameWithoutExtension(path));

			return new TerrainHeader(
				1,
				Vector2.Zero,
				0.0f,
				legacy.HeightmapWidth,
				legacy.HeightmapHeight,
				legacy.LayerMapWidth,
				legacy.LayerMapHeight,
				Guid.Empty,
				[TerrainTileCoordinate.Origin]);
		}

		return ReadHeader(bytes, path);
	}

	/// <summary>
	/// A hash that changes when the header or any tile or tile foliage file does: the header's bytes, plus each file's
	/// name, size and last write time. Hashing every tile's contents would read hundreds of megabytes on each refresh.
	/// </summary>
	public static string ComputeInputsHash(string path)
	{
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		hash.AppendData(File.ReadAllBytes(path));
		var tilesDirectory = GetTilesDirectory(path);
		if (Directory.Exists(tilesDirectory))
		{
			var tileFiles = Directory.GetFiles(tilesDirectory, "*" + TerrainAsset.TileFileExtension)
				.Concat(Directory.GetFiles(tilesDirectory, "*" + TerrainFoliageSerializer.FileExtension))
				.ToArray();
			Array.Sort(tileFiles, StringComparer.Ordinal);
			for (var i = 0; i < tileFiles.Length; i++)
			{
				var info = new FileInfo(tileFiles[i]);
				hash.AppendData(Encoding.UTF8.GetBytes(
					string.Create(CultureInfo.InvariantCulture, $"{info.Name}|{info.Length}|{info.LastWriteTimeUtc.Ticks}\n")));
			}
		}

		return Convert.ToHexString(hash.GetHashAndReset());
	}

	/// <summary>
	/// Writes a tile file: its coordinate, its top-mip heights, its top-mip layer maps and its hole mask, packed as
	/// <see cref="TerrainHoleMask"/> describes, or none.
	/// </summary>
	public static void WriteTile(
		Stream stream,
		TerrainTileCoordinate coordinate,
		TextureMipData heights,
		TextureMipData layerIndices,
		TextureMipData layerWeights,
		TextureMipData? holes = null)
	{
		ArgumentNullException.ThrowIfNull(stream);

		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(TileMagic);
		writer.Write(CurrentTileVersion);
		writer.Write(coordinate.X);
		writer.Write(coordinate.Y);
		writer.Write(heights.Width);
		writer.Write(heights.Height);
		writer.Write(heights.Data, 0, heights.Width * heights.Height * 2);
		writer.Write(layerIndices.Width);
		writer.Write(layerIndices.Height);
		writer.Write(layerIndices.Data, 0, layerIndices.Width * layerIndices.Height * 4);
		writer.Write(layerWeights.Data, 0, layerWeights.Width * layerWeights.Height * 4);
		if (holes is { } mask &&
		    TerrainHoleMask.HasAnyHole(mask))
		{
			writer.Write(mask.Width);
			writer.Write(mask.Height);
			writer.Write(mask.Data, 0, mask.Width * mask.Height * 2);
		}
		else
		{
			writer.Write(0);
			writer.Write(0);
		}
	}

	/// <summary>
	/// Reads a tile file's top mips and hole mask, checking it belongs at <paramref name="expectedCoordinate"/>. A tile
	/// without holes, and every version 1 file, reads with a null hole mask.
	/// </summary>
	internal static TerrainTileMaps ReadTile(
		Stream stream,
		TerrainTileCoordinate expectedCoordinate,
		string description)
	{
		ArgumentNullException.ThrowIfNull(stream);

		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		var magic = reader.ReadBytes(TileMagic.Length);
		if (magic.AsSpan().SequenceEqual(TileMagic) == false)
		{
			throw new InvalidDataException($"Terrain tile '{description}' has an invalid header.");
		}

		var version = reader.ReadInt32();
		if (version < 1 ||
		    version > CurrentTileVersion)
		{
			throw new InvalidDataException($"Terrain tile '{description}' has unsupported version {version}. Expected 1 to {CurrentTileVersion}.");
		}

		var coordinate = new TerrainTileCoordinate(reader.ReadInt32(), reader.ReadInt32());
		if (coordinate != expectedCoordinate)
		{
			throw new InvalidDataException($"Terrain tile '{description}' holds tile {coordinate}, not {expectedCoordinate}.");
		}

		var heightWidth = reader.ReadInt32();
		var heightHeight = reader.ReadInt32();
		var heights = ReadExactly(reader, heightWidth * heightHeight * 2, description);
		var layerWidth = reader.ReadInt32();
		var layerHeight = reader.ReadInt32();
		var indices = ReadExactly(reader, layerWidth * layerHeight * 4, description);
		var weights = ReadExactly(reader, layerWidth * layerHeight * 4, description);
		TextureMipData? holes = null;
		if (version >= 2)
		{
			var holeWidth = reader.ReadInt32();
			var holeHeight = reader.ReadInt32();
			if (holeWidth > 0 &&
			    holeHeight > 0)
			{
				holes = new TextureMipData(holeWidth, holeHeight, ReadExactly(reader, holeWidth * holeHeight * 2, description));
			}
		}

		return new TerrainTileMaps(
			new TextureMipData(heightWidth, heightHeight, heights),
			new TextureMipData(layerWidth, layerHeight, indices),
			new TextureMipData(layerWidth, layerHeight, weights),
			holes);
	}

	private static TerrainHeader ReadHeader(byte[] bytes, string description)
	{
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(bytes);
		}
		catch (JsonException exception)
		{
			throw new InvalidDataException($"Terrain '{description}' is neither a terrain header nor a one-heightmap terrain.", exception);
		}

		using (document)
		{
			var root = document.RootElement;
			if (root.TryGetProperty("Format", out var format) == false ||
			    format.GetString() != HeaderFormat)
			{
				throw new InvalidDataException($"Terrain '{description}' is not a {HeaderFormat} header.");
			}

			var version = root.GetProperty("Version").GetInt32();
			if (version != CurrentVersion)
			{
				throw new InvalidDataException($"Terrain '{description}' has unsupported header version {version}. Expected {CurrentVersion}.");
			}

			var tileSize = ReadVector(root, "TileSizeMeters");
			var heightScale = root.TryGetProperty("HeightScaleMeters", out var heightScaleElement)
				? heightScaleElement.GetSingle()
				: 0.0f;
			var heightmapResolution = ReadResolution(root, "HeightmapResolution");
			var layerMapResolution = ReadResolution(root, "LayerMapResolution");
			var layerSetId = Guid.Empty;
			if (root.TryGetProperty("LayerSet", out var layerSet) &&
			    layerSet.ValueKind == JsonValueKind.String)
			{
				layerSetId = Guid.Parse(layerSet.GetString()!);
			}

			var tiles = new List<TerrainTileCoordinate>();
			foreach (var element in root.GetProperty("Tiles").EnumerateArray())
			{
				var text = element.GetString();
				if (TerrainTileCoordinate.TryParse(text, out var coordinate) == false)
				{
					throw new InvalidDataException($"Terrain '{description}' lists tile '{text}', which is not a tile coordinate.");
				}

				tiles.Add(coordinate);
			}

			var (foliageCellSize, foliageTypes) = ReadFoliage(root, description);

			return new TerrainHeader(
				version,
				tileSize,
				heightScale,
				heightmapResolution.X,
				heightmapResolution.Y,
				layerMapResolution.X,
				layerMapResolution.Y,
				layerSetId,
				tiles)
			{
				FoliageCellSizeMeters = foliageCellSize,
				FoliageTypeIds = foliageTypes
			};
		}
	}

	private static TerrainAsset ReadLegacy(Stream stream, string name)
	{
		using var reader = new BinaryReader(stream);
		var magic = reader.ReadBytes(LegacyMagic.Length);
		if (magic.AsSpan().SequenceEqual(LegacyMagic) == false)
		{
			throw new InvalidDataException("Terrain asset has an invalid header.");
		}

		var version = reader.ReadInt32();
		if (version != 1)
		{
			throw new InvalidDataException($"Unsupported one-heightmap terrain version {version}. Expected 1.");
		}

		var heightmap = ReadLegacyTexture(reader, $"{name}:height");
		var layerIndexMap = ReadLegacyTexture(reader, $"{name}:layer_indices");
		var layerWeightMap = ReadLegacyTexture(reader, $"{name}:layer_weights");

		return TerrainAsset.CreateSingleTile(name, heightmap, layerIndexMap, layerWeightMap);
	}

	private static Texture ReadLegacyTexture(BinaryReader reader, string name)
	{
		var width = reader.ReadInt32();
		var height = reader.ReadInt32();
		var isSrgb = reader.ReadByte() != 0;
		var format = (TextureFormat)reader.ReadInt32();
		var mipCount = reader.ReadInt32();
		var mips = new TextureMipData[mipCount];
		for (var i = 0; i < mipCount; i++)
		{
			var mipWidth = reader.ReadInt32();
			var mipHeight = reader.ReadInt32();
			var length = reader.ReadInt32();
			mips[i] = new TextureMipData(mipWidth, mipHeight, reader.ReadBytes(length));
		}

		return new Texture(name, width, height, isSrgb, format, mips);
	}

	private static void DeleteStaleTiles(string path, TerrainAsset terrainAsset)
	{
		var tilesDirectory = GetTilesDirectory(path);
		if (Directory.Exists(tilesDirectory) == false)
		{
			return;
		}

		foreach (var tilePath in Directory.GetFiles(tilesDirectory, "*" + TerrainAsset.TileFileExtension))
		{
			if (TerrainTileCoordinate.TryParse(Path.GetFileNameWithoutExtension(tilePath), out var coordinate) &&
			    terrainAsset.ContainsTile(coordinate))
			{
				continue;
			}

			File.Delete(tilePath);
		}
	}

	private static byte[] ReadExactly(BinaryReader reader, int length, string description)
	{
		var bytes = reader.ReadBytes(length);
		if (bytes.Length != length)
		{
			throw new InvalidDataException($"Terrain tile '{description}' is truncated.");
		}

		return bytes;
	}

	private static void WriteAtomically(string path, byte[] bytes)
	{
		var tempPath = path + ".tmp";
		File.WriteAllBytes(tempPath, bytes);
		File.Move(tempPath, path, true);
	}

	/// <summary>
	/// Writes the foliage the tiles share: the cell size and the type list their instances index. Left out for a terrain
	/// without foliage, so terrains that never had any keep their header unchanged.
	/// </summary>
	private static void WriteFoliage(Utf8JsonWriter writer, TerrainFoliageData foliage)
	{
		if (foliage.Types.Count == 0 &&
		    foliage.CellSizeMeters == TerrainFoliageData.DefaultCellSizeMeters)
		{
			return;
		}

		writer.WriteStartObject("Foliage");
		writer.WriteNumber("CellSizeMeters", foliage.CellSizeMeters);
		writer.WriteStartArray("Types");
		for (var i = 0; i < foliage.Types.Count; i++)
		{
			writer.WriteStringValue(foliage.Types[i].NodeId.ToString("D"));
		}

		writer.WriteEndArray();
		writer.WriteEndObject();
	}

	private static (float CellSizeMeters, IReadOnlyList<Guid> Types) ReadFoliage(JsonElement root, string description)
	{
		if (root.TryGetProperty("Foliage", out var foliage) == false ||
		    foliage.ValueKind != JsonValueKind.Object)
		{
			return (TerrainFoliageData.DefaultCellSizeMeters, []);
		}

		var cellSize = foliage.TryGetProperty("CellSizeMeters", out var cellSizeElement)
			? cellSizeElement.GetSingle()
			: TerrainFoliageData.DefaultCellSizeMeters;
		var types = new List<Guid>();
		if (foliage.TryGetProperty("Types", out var typesElement))
		{
			foreach (var element in typesElement.EnumerateArray())
			{
				var text = element.GetString();
				if (Guid.TryParse(text, out var id) == false)
				{
					throw new InvalidDataException($"Terrain '{description}' lists foliage type '{text}', which is not an asset id.");
				}

				types.Add(id);
			}
		}

		return (cellSize, types);
	}

	private static void WriteVector(Utf8JsonWriter writer, string name, float x, float y)
	{
		writer.WriteStartObject(name);
		writer.WriteNumber("X", x);
		writer.WriteNumber("Y", y);
		writer.WriteEndObject();
	}

	private static void WriteResolution(Utf8JsonWriter writer, string name, int x, int y)
	{
		writer.WriteStartObject(name);
		writer.WriteNumber("X", x);
		writer.WriteNumber("Y", y);
		writer.WriteEndObject();
	}

	private static Vector2 ReadVector(JsonElement root, string name)
	{
		if (root.TryGetProperty(name, out var element) == false ||
		    element.ValueKind != JsonValueKind.Object)
		{
			return Vector2.Zero;
		}

		return new Vector2(element.GetProperty("X").GetSingle(), element.GetProperty("Y").GetSingle());
	}

	private static (int X, int Y) ReadResolution(JsonElement root, string name)
	{
		var element = root.GetProperty(name);

		return (element.GetProperty("X").GetInt32(), element.GetProperty("Y").GetInt32());
	}
}

/// <summary>One tile file's top mips, and its packed hole mask or null when it has no holes.</summary>
internal readonly record struct TerrainTileMaps(
	TextureMipData Heights,
	TextureMipData LayerIndices,
	TextureMipData LayerWeights,
	TextureMipData? Holes);

/// <summary>A terrain file's shared settings and tile list. Zero sizes and an empty layer set id mean unset.</summary>
internal sealed record TerrainHeader(
	int Version,
	Vector2 TileSizeMeters,
	float HeightScaleMeters,
	int HeightmapWidth,
	int HeightmapHeight,
	int LayerMapWidth,
	int LayerMapHeight,
	Guid LayerSetId,
	IReadOnlyList<TerrainTileCoordinate> Tiles)
{
	/// <summary>The cell size of the tiles' placed foliage. See <see cref="TerrainFoliageData.CellSizeMeters"/>.</summary>
	public float FoliageCellSizeMeters { get; init; } = TerrainFoliageData.DefaultCellSizeMeters;

	/// <summary>The foliage types the tiles' placed instances index, as asset ids.</summary>
	public IReadOnlyList<Guid> FoliageTypeIds { get; init; } = [];
}
