using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// One tile of a <see cref="TerrainAsset"/>: its heightmap, its two layer maps and its hole mask. A tile is addressed by the terrain
/// and its <see cref="Coordinate"/>; it has no asset id of its own. On disk it is the terrain's
/// <c>&lt;name&gt;.tiles/&lt;coordinate&gt;.terraintile</c> file. See docs/terrain.md.
/// </summary>
internal sealed class TerrainTile
{
	internal TerrainTile(
		TerrainTileCoordinate coordinate,
		Texture heightmap,
		Texture layerIndexMap,
		Texture layerWeightMap,
		Texture? holeMask = null)
	{
		Coordinate = coordinate;
		Heightmap = heightmap ?? throw new ArgumentNullException(nameof(heightmap));
		LayerIndexMap = layerIndexMap ?? throw new ArgumentNullException(nameof(layerIndexMap));
		LayerWeightMap = layerWeightMap ?? throw new ArgumentNullException(nameof(layerWeightMap));
		Validate(Heightmap, LayerIndexMap, LayerWeightMap);
		ValidateHoleMask(Heightmap, holeMask);
		HoleMask = holeMask;
	}

	public TerrainTileCoordinate Coordinate { get; }

	/// <summary>
	/// Heights as <see cref="TextureFormat.R16Unorm"/>, top mip only. Zero is the terrain's base and 65535 its height
	/// scale. Edge samples are shared with the neighbouring tiles.
	/// </summary>
	public Texture Heightmap { get; }

	/// <summary>
	/// Up to four layers per texel as <see cref="TextureFormat.Rgba8Uint"/>, stored as layer index plus one so zero means
	/// "chosen by slope". Holds a full mip chain in memory; tile files store the top mip.
	/// </summary>
	public Texture LayerIndexMap { get; }

	/// <summary>The weights of <see cref="LayerIndexMap"/>'s layers as <see cref="TextureFormat.Rgba8Unorm"/>, summing to 255.</summary>
	public Texture LayerWeightMap { get; }

	/// <summary>
	/// Which heightmap cells are holes, packed as <see cref="TerrainHoleMask"/> describes, or null when the tile has no
	/// holes, which is most tiles. A hole has no surface: it is not drawn, casts no shadow, is not ray traced and has no
	/// collision, so whatever is below the terrain, such as a cave, can be entered through it.
	/// </summary>
	public Texture? HoleMask { get; private set; }

	/// <summary>Whether any cell of the tile is a hole.</summary>
	public bool HasHoles => HoleMask is not null;

	/// <summary>Changes whenever the hole mask does, including when it appears or goes.</summary>
	public int HolesVersion { get; private set; }

	/// <summary>Hole cells along X: one fewer than the height samples.</summary>
	public int HoleCellsX => TerrainHoleMask.GetCellCount(Heightmap.Width);

	/// <summary>Hole cells along Z.</summary>
	public int HoleCellsY => TerrainHoleMask.GetCellCount(Heightmap.Height);

	public int HeightmapWidth => Heightmap.Width;
	public int HeightmapHeight => Heightmap.Height;
	public int LayerMapWidth => LayerIndexMap.Width;
	public int LayerMapHeight => LayerIndexMap.Height;

	/// <summary>
	/// Replaces the tile's maps with copies of the given ones, as an undo or a resize does. A null hole mask leaves the
	/// tile without holes.
	/// </summary>
	public void ApplyMaps(Texture heightmap, Texture layerIndexMap, Texture layerWeightMap, Texture? holeMask)
	{
		ArgumentNullException.ThrowIfNull(heightmap);
		ArgumentNullException.ThrowIfNull(layerIndexMap);
		ArgumentNullException.ThrowIfNull(layerWeightMap);
		Validate(heightmap, layerIndexMap, layerWeightMap);
		ValidateHoleMask(heightmap, holeMask);

		Heightmap.ApplyTextureData(
			heightmap.Width,
			heightmap.Height,
			heightmap.IsSrgb,
			heightmap.Format,
			TerrainAsset.CloneMipLevels(heightmap.MipLevels));
		LayerIndexMap.ApplyTextureData(
			layerIndexMap.Width,
			layerIndexMap.Height,
			layerIndexMap.IsSrgb,
			layerIndexMap.Format,
			TerrainAsset.CloneMipLevels(layerIndexMap.MipLevels));
		LayerWeightMap.ApplyTextureData(
			layerWeightMap.Width,
			layerWeightMap.Height,
			layerWeightMap.IsSrgb,
			layerWeightMap.Format,
			TerrainAsset.CloneMipLevels(layerWeightMap.MipLevels));
		ReplaceHoleMask(holeMask?.MipLevels[0]);
	}

	/// <summary>Copies the tile's maps, for undo or for saving later.</summary>
	public TerrainTileSnapshot CaptureSnapshot(Guid assetId)
	{
		return new TerrainTileSnapshot(
			assetId,
			Coordinate,
			TerrainAsset.CloneTexture(Heightmap),
			TerrainAsset.CloneTexture(LayerIndexMap),
			TerrainAsset.CloneTexture(LayerWeightMap),
			HoleMask is null ? null : TerrainAsset.CloneTexture(HoleMask));
	}

	/// <summary>Whether a heightmap cell is a hole. Cell (x, y) spans samples x to x + 1 and y to y + 1.</summary>
	public bool IsHole(int cellX, int cellY)
	{
		if (HoleMask is null)
		{
			return false;
		}

		return TerrainHoleMask.IsHole(HoleMask.MipLevels[0], cellX, cellY);
	}

	/// <summary>One flag per cell, row by row: <see cref="HoleCellsX"/> by <see cref="HoleCellsY"/>.</summary>
	public bool[] ReadHoles()
	{
		if (HoleMask is null)
		{
			return new bool[HoleCellsX * HoleCellsY];
		}

		return TerrainHoleMask.Unpack(HoleMask.MipLevels[0], HoleCellsX, HoleCellsY);
	}

	/// <summary>
	/// Sets a rectangle of cells to hole or solid, row by row. The mask is dropped once no cell is a hole, so a tile whose
	/// holes are all filled costs nothing again.
	/// </summary>
	public void WriteHoles(int x, int y, int width, int height, ReadOnlySpan<bool> holes)
	{
		var cellsX = HoleCellsX;
		var cellsY = HoleCellsY;
		ValidateRegion(x, y, width, height, cellsX, cellsY, holes.Length);
		var all = ReadHoles();
		for (var row = 0; row < height; row++)
		{
			for (var column = 0; column < width; column++)
			{
				all[((y + row) * cellsX) + x + column] = holes[row * width + column];
			}
		}

		ReplaceHoleMask(TerrainHoleMask.Pack(all, cellsX, cellsY));
	}

	/// <summary>Sets every cell, row by row, <see cref="HoleCellsX"/> by <see cref="HoleCellsY"/> flags.</summary>
	public void SetHoles(ReadOnlySpan<bool> holes)
	{
		WriteHoles(0, 0, HoleCellsX, HoleCellsY, holes);
	}

	/// <summary>One height sample, from 0 to 65535.</summary>
	public ushort ReadHeight(int sampleX, int sampleY)
	{
		var mip = Heightmap.MipLevels[0];
		if ((uint)sampleX >= (uint)mip.Width ||
		    (uint)sampleY >= (uint)mip.Height)
		{
			throw new ArgumentOutOfRangeException(nameof(sampleX), $"Sample ({sampleX}, {sampleY}) is outside the {mip.Width}x{mip.Height} heightmap.");
		}

		var offset = ((sampleY * mip.Width) + sampleX) * 2;

		return (ushort)(mip.Data[offset] | (mip.Data[offset + 1] << 8));
	}

	/// <summary>Copies a rectangle of height samples, row by row, into <paramref name="destination"/>.</summary>
	public void ReadHeights(int x, int y, int width, int height, Span<ushort> destination)
	{
		var mip = Heightmap.MipLevels[0];
		ValidateRegion(x, y, width, height, mip.Width, mip.Height, destination.Length);
		for (var row = 0; row < height; row++)
		{
			for (var column = 0; column < width; column++)
			{
				var offset = (((y + row) * mip.Width) + x + column) * 2;
				destination[row * width + column] = (ushort)(mip.Data[offset] | (mip.Data[offset + 1] << 8));
			}
		}
	}

	/// <summary>
	/// Writes a rectangle of height samples, row by row. Writing an edge sample changes this tile only: to keep a shared
	/// edge identical in both tiles, write through <see cref="TerrainAsset.WriteHeightRegion"/> instead.
	/// </summary>
	public void WriteHeights(int x, int y, int width, int height, ReadOnlySpan<ushort> source)
	{
		var mip = Heightmap.MipLevels[0];
		ValidateRegion(x, y, width, height, mip.Width, mip.Height, source.Length);
		var data = mip.Data.ToArray();
		for (var row = 0; row < height; row++)
		{
			for (var column = 0; column < width; column++)
			{
				var value = source[row * width + column];
				var offset = (((y + row) * mip.Width) + x + column) * 2;
				data[offset] = (byte)value;
				data[offset + 1] = (byte)(value >> 8);
			}
		}

		Heightmap.ApplyTextureData(mip.Width, mip.Height, false, TextureFormat.R16Unorm, [new TextureMipData(mip.Width, mip.Height, data)]);
	}

	/// <summary>
	/// Copies a rectangle of layer texels, row by row: four index bytes and four weight bytes per texel, from the top
	/// mip.
	/// </summary>
	public void ReadLayers(int x, int y, int width, int height, Span<byte> indices, Span<byte> weights)
	{
		var indexMip = LayerIndexMap.MipLevels[0];
		var weightMip = LayerWeightMap.MipLevels[0];
		ValidateRegion(x, y, width, height, indexMip.Width, indexMip.Height, indices.Length / 4);
		ValidateRegion(x, y, width, height, weightMip.Width, weightMip.Height, weights.Length / 4);
		for (var row = 0; row < height; row++)
		{
			var sourceOffset = (((y + row) * indexMip.Width) + x) * 4;
			var destinationOffset = row * width * 4;
			indexMip.Data.AsSpan(sourceOffset, width * 4).CopyTo(indices.Slice(destinationOffset, width * 4));
			weightMip.Data.AsSpan(sourceOffset, width * 4).CopyTo(weights.Slice(destinationOffset, width * 4));
		}
	}

	/// <summary>
	/// Writes a rectangle of layer texels, row by row, four index and four weight bytes per texel, and regenerates the
	/// layer maps' lower mips.
	/// </summary>
	public void WriteLayers(int x, int y, int width, int height, ReadOnlySpan<byte> indices, ReadOnlySpan<byte> weights)
	{
		var indexMip = LayerIndexMap.MipLevels[0];
		var weightMip = LayerWeightMap.MipLevels[0];
		ValidateRegion(x, y, width, height, indexMip.Width, indexMip.Height, indices.Length / 4);
		ValidateRegion(x, y, width, height, weightMip.Width, weightMip.Height, weights.Length / 4);
		var indexData = indexMip.Data.ToArray();
		var weightData = weightMip.Data.ToArray();
		for (var row = 0; row < height; row++)
		{
			var destinationOffset = (((y + row) * indexMip.Width) + x) * 4;
			var sourceOffset = row * width * 4;
			indices.Slice(sourceOffset, width * 4).CopyTo(indexData.AsSpan(destinationOffset, width * 4));
			weights.Slice(sourceOffset, width * 4).CopyTo(weightData.AsSpan(destinationOffset, width * 4));
		}

		var mips = TerrainLayerMapUtility.GenerateLayerMipChain(
			new TextureMipData(indexMip.Width, indexMip.Height, indexData),
			new TextureMipData(weightMip.Width, weightMip.Height, weightData));
		LayerIndexMap.ApplyTextureData(indexMip.Width, indexMip.Height, false, TextureFormat.Rgba8Uint, mips.Indices);
		LayerWeightMap.ApplyTextureData(weightMip.Width, weightMip.Height, false, TextureFormat.Rgba8Unorm, mips.Weights);
	}

	private void ReplaceHoleMask(TextureMipData? mask)
	{
		if (mask is { } packed &&
		    TerrainHoleMask.HasAnyHole(packed) == false)
		{
			mask = null;
		}

		if (mask is null)
		{
			if (HoleMask is null)
			{
				return;
			}

			HoleMask = null;
			HolesVersion++;
			return;
		}

		if (HoleMask is not null &&
		    HoleMask.MipLevels[0].Width == mask.Value.Width &&
		    HoleMask.MipLevels[0].Height == mask.Value.Height &&
		    HoleMask.MipLevels[0].Data.AsSpan().SequenceEqual(mask.Value.Data))
		{
			// The same holes: nothing to rebuild.
			return;
		}

		var copy = new TextureMipData(mask.Value.Width, mask.Value.Height, mask.Value.Data.ToArray());
		if (HoleMask is null)
		{
			HoleMask = TerrainHoleMask.CreateTexture(GetTextureName(Heightmap.Name, "holes"), copy);
		}
		else
		{
			HoleMask.ApplyTextureData(copy.Width, copy.Height, false, TextureFormat.R16Unorm, [copy]);
		}

		HolesVersion++;
	}

	/// <summary>A flat tile: every height zero and layer slot zero at full weight.</summary>
	internal static TerrainTile CreateFlat(
		string terrainName,
		TerrainTileCoordinate coordinate,
		int heightmapWidth,
		int heightmapHeight,
		int layerMapWidth,
		int layerMapHeight)
	{
		var heightData = new byte[heightmapWidth * heightmapHeight * 2];
		var indices = new byte[layerMapWidth * layerMapHeight * 4];
		var weights = new byte[layerMapWidth * layerMapHeight * 4];
		for (var i = 0; i < layerMapWidth * layerMapHeight; i++)
		{
			weights[i * 4] = 255;
		}

		return Create(
			terrainName,
			coordinate,
			new TextureMipData(heightmapWidth, heightmapHeight, heightData),
			new TextureMipData(layerMapWidth, layerMapHeight, indices),
			new TextureMipData(layerMapWidth, layerMapHeight, weights));
	}

	/// <summary>A tile from top mips, generating the layer maps' lower mips. A null or empty hole mask means no holes.</summary>
	internal static TerrainTile Create(
		string terrainName,
		TerrainTileCoordinate coordinate,
		TextureMipData heights,
		TextureMipData layerIndices,
		TextureMipData layerWeights,
		TextureMipData? holes = null)
	{
		var mips = TerrainLayerMapUtility.GenerateLayerMipChain(layerIndices, layerWeights);
		var holeMask = holes is { } packed && TerrainHoleMask.HasAnyHole(packed)
			? TerrainHoleMask.CreateTexture(GetTextureName(terrainName, coordinate, "holes"), packed)
			: null;

		return new TerrainTile(
			coordinate,
			new Texture(GetTextureName(terrainName, coordinate, "height"), heights.Width, heights.Height, false, TextureFormat.R16Unorm, [heights]),
			new Texture(GetTextureName(terrainName, coordinate, "layer_indices"), layerIndices.Width, layerIndices.Height, false, TextureFormat.Rgba8Uint, mips.Indices),
			new Texture(GetTextureName(terrainName, coordinate, "layer_weights"), layerWeights.Width, layerWeights.Height, false, TextureFormat.Rgba8Unorm, mips.Weights),
			holeMask);
	}

	internal static string GetTextureName(string terrainName, TerrainTileCoordinate coordinate, string map)
	{
		return $"{terrainName}:{coordinate.FileStem}:{map}";
	}

	/// <summary>A sibling map's name from the heightmap's, which <see cref="GetTextureName(string, TerrainTileCoordinate, string)"/> named.</summary>
	private static string GetTextureName(string heightmapName, string map)
	{
		const string heightSuffix = ":height";
		var stem = heightmapName.EndsWith(heightSuffix, StringComparison.Ordinal)
			? heightmapName[..^heightSuffix.Length]
			: heightmapName;

		return $"{stem}:{map}";
	}

	/// <summary>A hole mask must be a packed R16Unorm top mip sized for the heightmap's cells.</summary>
	internal static void ValidateHoleMask(Texture heightmap, Texture? holeMask)
	{
		if (holeMask is null)
		{
			return;
		}

		var cellsX = TerrainHoleMask.GetCellCount(heightmap.Width);
		var cellsY = TerrainHoleMask.GetCellCount(heightmap.Height);
		if (holeMask.Format != TextureFormat.R16Unorm ||
		    holeMask.MipLevels.Length != 1 ||
		    holeMask.Width != TerrainHoleMask.GetTexelWidth(cellsX) ||
		    holeMask.Height != cellsY)
		{
			throw new InvalidOperationException(
				$"A terrain hole mask for a {heightmap.Width}x{heightmap.Height} heightmap must be one R16Unorm mip of " +
				$"{TerrainHoleMask.GetTexelWidth(cellsX)}x{cellsY} texels.");
		}
	}

	internal static void Validate(Texture heightmap, Texture layerIndexMap, Texture layerWeightMap)
	{
		if (heightmap.Format != TextureFormat.R16Unorm)
		{
			throw new InvalidOperationException("Terrain heightmap must use R16Unorm.");
		}

		if (layerIndexMap.Format != TextureFormat.Rgba8Uint)
		{
			throw new InvalidOperationException("Terrain layer index map must use Rgba8Uint.");
		}

		if (layerWeightMap.Format != TextureFormat.Rgba8Unorm)
		{
			throw new InvalidOperationException("Terrain layer weight map must use Rgba8Unorm.");
		}

		if (heightmap.MipLevels.Length != 1)
		{
			throw new InvalidOperationException("Terrain heightmap must contain only its top mip.");
		}

		if (heightmap.Width < 2 ||
		    heightmap.Height < 2)
		{
			throw new InvalidOperationException("Terrain heightmap needs at least two samples along each axis.");
		}

		if (layerIndexMap.Width != layerWeightMap.Width ||
		    layerIndexMap.Height != layerWeightMap.Height ||
		    layerIndexMap.MipLevels.Length != layerWeightMap.MipLevels.Length)
		{
			throw new InvalidOperationException("Terrain layer index and weight maps must have matching dimensions and mip counts.");
		}
	}

	private static void ValidateRegion(int x, int y, int width, int height, int mapWidth, int mapHeight, int bufferLength)
	{
		if (x < 0 ||
		    y < 0 ||
		    width < 0 ||
		    height < 0 ||
		    x + width > mapWidth ||
		    y + height > mapHeight)
		{
			throw new ArgumentOutOfRangeException(nameof(x), $"Region ({x}, {y}, {width}x{height}) is outside the {mapWidth}x{mapHeight} map.");
		}

		if (bufferLength < width * height)
		{
			throw new ArgumentException($"The buffer holds {bufferLength} texels; the region needs {width * height}.");
		}
	}
}

/// <summary>
/// A copy of one terrain tile's maps, its hole mask included, or of its absence, for undo and for saving. A snapshot with no maps
/// (<see cref="Exists"/> false) records that the tile did not exist, so applying it removes the tile.
/// </summary>
internal readonly record struct TerrainTileSnapshot(
	Guid AssetId,
	TerrainTileCoordinate Coordinate,
	Texture? Heightmap,
	Texture? LayerIndexMap,
	Texture? LayerWeightMap,
	Texture? HoleMask = null)
{
	/// <summary>Whether the tile existed when the snapshot was taken.</summary>
	public bool Exists => Heightmap is not null && LayerIndexMap is not null && LayerWeightMap is not null;

	/// <summary>A snapshot recording that a tile did not exist.</summary>
	public static TerrainTileSnapshot Absent(Guid assetId, TerrainTileCoordinate coordinate)
	{
		return new TerrainTileSnapshot(assetId, coordinate, null, null, null);
	}

	/// <summary>A snapshot whose maps are copies of this one's, so later changes to either do not reach the other.</summary>
	public TerrainTileSnapshot CloneMaps()
	{
		if (Exists == false)
		{
			return this;
		}

		return new TerrainTileSnapshot(
			AssetId,
			Coordinate,
			TerrainAsset.CloneTexture(Heightmap!),
			TerrainAsset.CloneTexture(LayerIndexMap!),
			TerrainAsset.CloneTexture(LayerWeightMap!),
			HoleMask is null ? null : TerrainAsset.CloneTexture(HoleMask));
	}
}
