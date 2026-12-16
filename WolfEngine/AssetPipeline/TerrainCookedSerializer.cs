using System.Numerics;
using System.Text;
using WolfEngine.Rendering;

namespace WolfEngine.AssetPipeline;

/// <summary>
/// The format a built game loads terrains from: the shared settings, a table of tiles with each tile's byte range,
/// then one block per tile holding its height levels, its layer maps' full mip chains and its hole mask, if it has one. Mips are generated here, at
/// cook time; source tile files hold only top mips.
/// </summary>
/// <remarks>
/// A tile's block can be read on its own from the table's offset, which is what tile streaming will do. Height levels
/// are vertex-centred: level k keeps every 2^k-th sample, so a tile of 1025 samples has levels of 1025, 513, 257 and
/// so on, and the samples of an edge shared with a neighbour stay identical at every level.
/// </remarks>
internal static class TerrainCookedSerializer
{
	/// <summary>Version 2 added the placed foliage section, version 3 each tile's hole mask.</summary>
	public const int CurrentVersion = 3;

	/// <summary>Height levels stop once a tile is this many samples across, or no longer halves exactly.</summary>
	public const int MinimumHeightLevelSamples = 17;

	private static ReadOnlySpan<byte> Magic => "WETC"u8;

	/// <summary>Cooks a terrain for a game build.</summary>
	public static byte[] Cook(TerrainAsset terrain)
	{
		ArgumentNullException.ThrowIfNull(terrain);

		var blocks = new byte[terrain.TileCount][];
		for (var i = 0; i < terrain.TileCount; i++)
		{
			blocks[i] = CookTile(terrain.Tiles[i]);
		}

		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(Magic);
			writer.Write(CurrentVersion);
			writer.Write(terrain.TileSizeMeters.X);
			writer.Write(terrain.TileSizeMeters.Y);
			writer.Write(terrain.HeightScaleMeters);
			writer.Write(terrain.LayerSet.NodeId.ToByteArray());
			writer.Write(terrain.HeightmapWidth);
			writer.Write(terrain.HeightmapHeight);
			writer.Write(terrain.LayerMapWidth);
			writer.Write(terrain.LayerMapHeight);
			WriteFoliage(writer, terrain.Foliage);
			writer.Write(terrain.TileCount);
			var tableSize = terrain.TileCount * (sizeof(int) * 2 + sizeof(long) + sizeof(int));
			var offset = stream.Position + tableSize;
			for (var i = 0; i < terrain.TileCount; i++)
			{
				var coordinate = terrain.Tiles[i].Coordinate;
				writer.Write(coordinate.X);
				writer.Write(coordinate.Y);
				writer.Write(offset);
				writer.Write(blocks[i].Length);
				offset += blocks[i].Length;
			}

			for (var i = 0; i < blocks.Length; i++)
			{
				writer.Write(blocks[i]);
			}
		}

		return stream.ToArray();
	}

	/// <summary>Reads a cooked terrain with every tile resident at its top level.</summary>
	public static TerrainAsset Read(Stream stream, string name)
	{
		ArgumentNullException.ThrowIfNull(stream);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		var magic = reader.ReadBytes(Magic.Length);
		if (magic.AsSpan().SequenceEqual(Magic) == false)
		{
			throw new InvalidDataException($"Cooked terrain '{name}' has an invalid header.");
		}

		var version = reader.ReadInt32();
		if (version != CurrentVersion)
		{
			throw new InvalidDataException($"Cooked terrain '{name}' has version {version}; this build reads {CurrentVersion}. Rebuild the game content.");
		}

		var tileSize = new Vector2(reader.ReadSingle(), reader.ReadSingle());
		var heightScale = reader.ReadSingle();
		var layerSetId = new Guid(reader.ReadBytes(16));
		var terrain = new TerrainAsset(name, reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
		if (tileSize.X > 0.0f &&
		    tileSize.Y > 0.0f)
		{
			terrain.TileSizeMeters = tileSize;
		}

		if (heightScale > 0.0f)
		{
			terrain.HeightScaleMeters = heightScale;
		}

		if (layerSetId != Guid.Empty)
		{
			terrain.LayerSet = new AssetRef<TerrainLayerSet> { NodeId = layerSetId };
		}

		var foliageTiles = ReadFoliage(reader, terrain.Foliage);
		var tileCount = reader.ReadInt32();
		var table = new (TerrainTileCoordinate Coordinate, long Offset, int Length)[tileCount];
		for (var i = 0; i < tileCount; i++)
		{
			table[i] = (new TerrainTileCoordinate(reader.ReadInt32(), reader.ReadInt32()), reader.ReadInt64(), reader.ReadInt32());
		}

		for (var i = 0; i < tileCount; i++)
		{
			stream.Position = table[i].Offset;
			terrain.AddLoadedTile(ReadTile(reader, name, table[i].Coordinate));
		}

		for (var i = 0; i < foliageTiles.Count; i++)
		{
			terrain.Foliage.AddLoadedTile(foliageTiles[i]);
		}

		return terrain;
	}

	/// <summary>
	/// The placed foliage: the cell size, the type list, then each tile's cells. It is small next to the maps, so it is
	/// read whole with the header rather than per tile.
	/// </summary>
	private static void WriteFoliage(BinaryWriter writer, TerrainFoliageData foliage)
	{
		writer.Write(foliage.CellSizeMeters);
		writer.Write(foliage.Types.Count);
		for (var i = 0; i < foliage.Types.Count; i++)
		{
			writer.Write(foliage.Types[i].NodeId.ToByteArray());
		}

		writer.Write(foliage.Tiles.Count);
		for (var i = 0; i < foliage.Tiles.Count; i++)
		{
			TerrainFoliageSerializer.WriteCookedTile(writer, foliage.Tiles[i]);
		}
	}

	private static IReadOnlyList<TerrainTileFoliage> ReadFoliage(BinaryReader reader, TerrainFoliageData foliage)
	{
		var cellSize = reader.ReadSingle();
		var typeCount = reader.ReadInt32();
		var types = new AssetRef<FoliageType>[typeCount];
		for (var i = 0; i < typeCount; i++)
		{
			types[i] = new AssetRef<FoliageType> { NodeId = new Guid(reader.ReadBytes(16)) };
		}

		foliage.LoadHeader(cellSize, types);
		var tileCount = reader.ReadInt32();
		var tiles = new TerrainTileFoliage[tileCount];
		for (var i = 0; i < tileCount; i++)
		{
			tiles[i] = TerrainFoliageSerializer.ReadCookedTile(reader);
		}

		return tiles;
	}

	/// <summary>
	/// The vertex-centred levels of a heightmap, top level first: each keeps every other sample of the one before, so
	/// the corner and edge samples are kept at every level.
	/// </summary>
	public static IReadOnlyList<TextureMipData> BuildHeightLevels(TextureMipData top)
	{
		var levels = new List<TextureMipData> { top };
		var current = top;
		while ((current.Width - 1) % 2 == 0 &&
		       (current.Height - 1) % 2 == 0 &&
		       current.Width > MinimumHeightLevelSamples &&
		       current.Height > MinimumHeightLevelSamples)
		{
			var width = (current.Width - 1) / 2 + 1;
			var height = (current.Height - 1) / 2 + 1;
			var data = new byte[width * height * 2];
			for (var y = 0; y < height; y++)
			{
				for (var x = 0; x < width; x++)
				{
					var source = ((y * 2 * current.Width) + x * 2) * 2;
					var destination = ((y * width) + x) * 2;
					data[destination] = current.Data[source];
					data[destination + 1] = current.Data[source + 1];
				}
			}

			current = new TextureMipData(width, height, data);
			levels.Add(current);
		}

		return levels;
	}

	private static byte[] CookTile(TerrainTile tile)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		var heightLevels = BuildHeightLevels(tile.Heightmap.MipLevels[0]);
		writer.Write(heightLevels.Count);
		for (var i = 0; i < heightLevels.Count; i++)
		{
			WriteMip(writer, heightLevels[i]);
		}

		var layerMips = TerrainLayerMapUtility.GenerateLayerMipChain(tile.LayerIndexMap.MipLevels[0], tile.LayerWeightMap.MipLevels[0]);
		writer.Write(layerMips.Indices.Length);
		for (var i = 0; i < layerMips.Indices.Length; i++)
		{
			WriteMip(writer, layerMips.Indices[i]);
			WriteMip(writer, layerMips.Weights[i]);
		}

		writer.Write(tile.HoleMask is not null);
		if (tile.HoleMask is not null)
		{
			WriteMip(writer, tile.HoleMask.MipLevels[0]);
		}

		writer.Flush();

		return stream.ToArray();
	}

	private static TerrainTile ReadTile(BinaryReader reader, string name, TerrainTileCoordinate coordinate)
	{
		var heightLevelCount = reader.ReadInt32();
		var topHeights = ReadMip(reader);
		for (var i = 1; i < heightLevelCount; i++)
		{
			// Lower height levels are for streaming; every tile is resident at its top level for now.
			_ = ReadMip(reader);
		}

		var layerMipCount = reader.ReadInt32();
		var indexMips = new TextureMipData[layerMipCount];
		var weightMips = new TextureMipData[layerMipCount];
		for (var i = 0; i < layerMipCount; i++)
		{
			indexMips[i] = ReadMip(reader);
			weightMips[i] = ReadMip(reader);
		}

		Texture? holeMask = null;
		if (reader.ReadBoolean())
		{
			holeMask = TerrainHoleMask.CreateTexture(TerrainTile.GetTextureName(name, coordinate, "holes"), ReadMip(reader));
		}

		return new TerrainTile(
			coordinate,
			new Texture(TerrainTile.GetTextureName(name, coordinate, "height"), topHeights.Width, topHeights.Height, false, TextureFormat.R16Unorm, [topHeights]),
			new Texture(TerrainTile.GetTextureName(name, coordinate, "layer_indices"), indexMips[0].Width, indexMips[0].Height, false, TextureFormat.Rgba8Uint, indexMips),
			new Texture(TerrainTile.GetTextureName(name, coordinate, "layer_weights"), weightMips[0].Width, weightMips[0].Height, false, TextureFormat.Rgba8Unorm, weightMips),
			holeMask);
	}

	private static void WriteMip(BinaryWriter writer, TextureMipData mip)
	{
		writer.Write(mip.Width);
		writer.Write(mip.Height);
		writer.Write(mip.Data.Length);
		writer.Write(mip.Data);
	}

	private static TextureMipData ReadMip(BinaryReader reader)
	{
		var width = reader.ReadInt32();
		var height = reader.ReadInt32();
		var length = reader.ReadInt32();
		var data = reader.ReadBytes(length);
		if (data.Length != length)
		{
			throw new InvalidDataException("Cooked terrain is truncated.");
		}

		return new TextureMipData(width, height, data);
	}
}
