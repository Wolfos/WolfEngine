using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// A terrain: a grid of <see cref="TerrainTile"/>s and the settings every tile shares. One terrain entity draws the
/// whole grid; on disk each tile is its own file next to the terrain, so people editing different tiles do not touch
/// the same file. See docs/terrain.md.
/// </summary>
/// <remarks>
/// <para>
/// The <c>.terrain</c> file holds the shared settings and the list of tile coordinates; each tile's heights and layer
/// maps are in <c>&lt;name&gt;.tiles/&lt;coordinate&gt;.terraintile</c>. Terrains saved before tiles existed hold one
/// heightmap and load as a single tile at <see cref="TerrainTileCoordinate.Origin"/> with identical heights.
/// </para>
/// <para>
/// <see cref="TileSizeMeters"/>, <see cref="HeightScaleMeters"/> and <see cref="LayerSet"/> may be unset on a migrated
/// terrain; the terrain component's <c>WorldSizeMeters</c>, <c>HeightScaleMeters</c> and <c>LayerSetAsset</c> then
/// supply them, as they always did. A value set here wins over the component's.
/// </para>
/// </remarks>
[RuntimeAsset(AssetType.Terrain, typeof(TerrainAsset), typeof(ITerrainAssetRuntimeResolver))]
public sealed class TerrainAsset
{
	public const string FileExtension = ".terrain";

	/// <summary>The extension of a tile's height and layer file inside the terrain's tile folder.</summary>
	public const string TileFileExtension = ".terraintile";

	/// <summary>Appended to the terrain's file name, without its extension, to name the folder its tiles are in.</summary>
	public const string TilesFolderSuffix = ".tiles";

	private readonly Dictionary<TerrainTileCoordinate, TerrainTile> _tiles = new();
	private TerrainTile[] _orderedTiles = [];
	private Vector2 _tileSizeMeters;
	private float _heightScaleMeters;
	private AssetRef<TerrainLayerSet> _layerSet;

	/// <summary>An empty terrain whose tiles will use the given resolutions.</summary>
	public TerrainAsset(string name, int heightmapWidth, int heightmapHeight, int layerMapWidth, int layerMapHeight)
	{
		Name = name ?? throw new ArgumentNullException(nameof(name));
		HeightmapWidth = Math.Max(heightmapWidth, 2);
		HeightmapHeight = Math.Max(heightmapHeight, 2);
		LayerMapWidth = Math.Max(layerMapWidth, 1);
		LayerMapHeight = Math.Max(layerMapHeight, 1);
		Foliage = new TerrainFoliageData(this);
	}

	public string Name { get; }

	/// <summary>
	/// The terrain's placed foliage: its foliage types, and per tile the instances rooted in that tile. Saved as the
	/// header's type list and a <c>.foliage</c> file per tile. See docs/foliage.md.
	/// </summary>
	internal TerrainFoliageData Foliage { get; }

	/// <summary>
	/// The size of every tile along local X and Z, in metres, or zero when the terrain component's
	/// <c>WorldSizeMeters</c> supplies it (a terrain migrated from the one-heightmap format).
	/// </summary>
	public Vector2 TileSizeMeters
	{
		get => _tileSizeMeters;
		set
		{
			_tileSizeMeters = new Vector2(MathF.Max(value.X, 0.0f), MathF.Max(value.Y, 0.0f));
			Revision++;
		}
	}

	/// <summary>Whether <see cref="TileSizeMeters"/> is set rather than taken from the terrain component.</summary>
	public bool HasTileSize => _tileSizeMeters.X > 0.0f && _tileSizeMeters.Y > 0.0f;

	/// <summary>
	/// The height a heightmap value of 65535 stands for, in metres, or zero when the terrain component's
	/// <c>HeightScaleMeters</c> supplies it.
	/// </summary>
	public float HeightScaleMeters
	{
		get => _heightScaleMeters;
		set
		{
			_heightScaleMeters = MathF.Max(value, 0.0f);
			Revision++;
		}
	}

	/// <summary>The layers the layer maps index, or unset when the terrain component's <c>LayerSetAsset</c> supplies them.</summary>
	public AssetRef<TerrainLayerSet> LayerSet
	{
		get => _layerSet;
		set
		{
			_layerSet = value;
			Revision++;
		}
	}

	/// <summary>Height samples per tile along X, edge samples included. Every tile has this resolution.</summary>
	public int HeightmapWidth { get; private set; }

	/// <summary>Height samples per tile along Z, edge samples included.</summary>
	public int HeightmapHeight { get; private set; }

	/// <summary>Layer-map texels per tile along X.</summary>
	public int LayerMapWidth { get; private set; }

	/// <summary>Layer-map texels per tile along Z.</summary>
	public int LayerMapHeight { get; private set; }

	internal int TileCount => _tiles.Count;

	/// <summary>The tiles, row by row: ordered by Y, then X.</summary>
	internal IReadOnlyList<TerrainTile> Tiles => _orderedTiles;

	/// <summary>
	/// Changes whenever tiles are added or removed, the resolution changes or a shared setting is set, so a runtime can
	/// tell its tile layout is stale. Height and layer edits do not change it; they change the tiles' textures.
	/// </summary>
	internal int Revision { get; private set; }

	internal bool ContainsTile(TerrainTileCoordinate coordinate) => _tiles.ContainsKey(coordinate);

	internal bool TryGetTile(TerrainTileCoordinate coordinate, out TerrainTile tile)
	{
		return _tiles.TryGetValue(coordinate, out tile!);
	}

	internal TerrainTile GetTile(TerrainTileCoordinate coordinate)
	{
		if (_tiles.TryGetValue(coordinate, out var tile) == false)
		{
			throw new KeyNotFoundException($"Terrain '{Name}' has no tile {coordinate}.");
		}

		return tile;
	}

	/// <summary>Adds a flat tile: every height zero and layer slot zero at full weight.</summary>
	internal TerrainTile AddTile(TerrainTileCoordinate coordinate)
	{
		var tile = TerrainTile.CreateFlat(Name, coordinate, HeightmapWidth, HeightmapHeight, LayerMapWidth, LayerMapHeight);
		InsertTile(tile);

		return tile;
	}

	/// <summary>
	/// Adds a tile holding copies of the given maps, which must match the terrain's resolutions. A null hole mask gives a
	/// tile without holes.
	/// </summary>
	internal TerrainTile AddTile(
		TerrainTileCoordinate coordinate,
		Texture heightmap,
		Texture layerIndexMap,
		Texture layerWeightMap,
		Texture? holeMask = null)
	{
		ArgumentNullException.ThrowIfNull(heightmap);
		ArgumentNullException.ThrowIfNull(layerIndexMap);
		ArgumentNullException.ThrowIfNull(layerWeightMap);

		var tile = new TerrainTile(
			coordinate,
			RenameTexture(heightmap, TerrainTile.GetTextureName(Name, coordinate, "height")),
			RenameTexture(layerIndexMap, TerrainTile.GetTextureName(Name, coordinate, "layer_indices")),
			RenameTexture(layerWeightMap, TerrainTile.GetTextureName(Name, coordinate, "layer_weights")),
			holeMask is null ? null : RenameTexture(holeMask, TerrainTile.GetTextureName(Name, coordinate, "holes")));
		InsertTile(tile);

		return tile;
	}

	/// <summary>Adds a tile a reader built, taking ownership of its textures rather than copying them.</summary>
	internal void AddLoadedTile(TerrainTile tile)
	{
		ArgumentNullException.ThrowIfNull(tile);
		InsertTile(tile);
	}

	/// <summary>Removes a tile. Its neighbours' shared edges keep their samples.</summary>
	internal bool RemoveTile(TerrainTileCoordinate coordinate)
	{
		if (_tiles.Remove(coordinate) == false)
		{
			return false;
		}

		RebuildOrder();
		Revision++;

		return true;
	}

	/// <summary>The smallest and largest tile coordinates, or false for a terrain without tiles.</summary>
	internal bool TryGetTileBounds(out TerrainTileCoordinate min, out TerrainTileCoordinate max)
	{
		min = default;
		max = default;
		if (_orderedTiles.Length == 0)
		{
			return false;
		}

		var minX = int.MaxValue;
		var minY = int.MaxValue;
		var maxX = int.MinValue;
		var maxY = int.MinValue;
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var coordinate = _orderedTiles[i].Coordinate;
			minX = Math.Min(minX, coordinate.X);
			minY = Math.Min(minY, coordinate.Y);
			maxX = Math.Max(maxX, coordinate.X);
			maxY = Math.Max(maxY, coordinate.Y);
		}

		min = new TerrainTileCoordinate(minX, minY);
		max = new TerrainTileCoordinate(maxX, maxY);

		return true;
	}

	/// <summary>
	/// The terrain's tile layout, with <paramref name="fallbackTileSizeMeters"/> standing in when
	/// <see cref="TileSizeMeters"/> is unset. <see cref="TerrainComponent.ResolveTileLayout"/> supplies the component's.
	/// </summary>
	internal TerrainTileLayout GetLayout(Vector2 fallbackTileSizeMeters)
	{
		return new TerrainTileLayout(
			HasTileSize ? _tileSizeMeters : fallbackTileSizeMeters,
			HeightmapWidth,
			HeightmapHeight,
			LayerMapWidth,
			LayerMapHeight);
	}

	/// <summary>Resamples every tile to new resolutions. Shared edges stay identical, as each tile resamples its own edge samples.</summary>
	internal void ResizeMaps(int heightmapResolution, int layerMapResolution)
	{
		heightmapResolution = Math.Max(heightmapResolution, 2);
		layerMapResolution = Math.Max(layerMapResolution, 1);
		if (HeightmapWidth == heightmapResolution &&
		    HeightmapHeight == heightmapResolution &&
		    LayerMapWidth == layerMapResolution &&
		    LayerMapHeight == layerMapResolution)
		{
			return;
		}

		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var tile = _orderedTiles[i];
			var heightmap = CreateResampledHeightmap(tile.Heightmap, heightmapResolution, heightmapResolution);
			var (layerIndices, layerWeights) = CreateResampledLayerMaps(tile.LayerIndexMap, tile.LayerWeightMap, layerMapResolution, layerMapResolution);
			tile.ApplyMaps(heightmap, layerIndices, layerWeights, CreateResampledHoleMask(tile, heightmapResolution, heightmapResolution));
		}

		HeightmapWidth = heightmapResolution;
		HeightmapHeight = heightmapResolution;
		LayerMapWidth = layerMapResolution;
		LayerMapHeight = layerMapResolution;
		Revision++;
	}

	/// <summary>A copy of one tile, or a record that it does not exist.</summary>
	internal TerrainTileSnapshot CaptureTileSnapshot(Guid assetId, TerrainTileCoordinate coordinate)
	{
		return _tiles.TryGetValue(coordinate, out var tile)
			? tile.CaptureSnapshot(assetId)
			: TerrainTileSnapshot.Absent(assetId, coordinate);
	}

	/// <summary>Copies of every tile, row by row.</summary>
	internal IReadOnlyList<TerrainTileSnapshot> CaptureTileSnapshots(Guid assetId)
	{
		var snapshots = new TerrainTileSnapshot[_orderedTiles.Length];
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			snapshots[i] = _orderedTiles[i].CaptureSnapshot(assetId);
		}

		return snapshots;
	}

	/// <summary>
	/// Puts tiles back as snapshots recorded them: replaces the maps of tiles that exist, adds missing ones and removes
	/// tiles recorded as absent. Snapshots of other assets are ignored. When the snapshots change the resolution, as
	/// undoing a resize does, the terrain takes the resolution of the tiles they hold.
	/// </summary>
	internal void ApplyTileSnapshots(IReadOnlyList<TerrainTileSnapshot> snapshots)
	{
		ArgumentNullException.ThrowIfNull(snapshots);

		var tileSetChanged = false;
		for (var i = 0; i < snapshots.Count; i++)
		{
			var snapshot = snapshots[i];
			if (snapshot.Exists == false)
			{
				tileSetChanged |= _tiles.Remove(snapshot.Coordinate);
				continue;
			}

			HeightmapWidth = snapshot.Heightmap!.Width;
			HeightmapHeight = snapshot.Heightmap.Height;
			LayerMapWidth = snapshot.LayerIndexMap!.Width;
			LayerMapHeight = snapshot.LayerIndexMap.Height;
			if (_tiles.TryGetValue(snapshot.Coordinate, out var tile))
			{
				tile.ApplyMaps(snapshot.Heightmap, snapshot.LayerIndexMap, snapshot.LayerWeightMap!, snapshot.HoleMask);
				continue;
			}

			_tiles[snapshot.Coordinate] = new TerrainTile(
				snapshot.Coordinate,
				RenameTexture(snapshot.Heightmap, TerrainTile.GetTextureName(Name, snapshot.Coordinate, "height")),
				RenameTexture(snapshot.LayerIndexMap, TerrainTile.GetTextureName(Name, snapshot.Coordinate, "layer_indices")),
				RenameTexture(snapshot.LayerWeightMap!, TerrainTile.GetTextureName(Name, snapshot.Coordinate, "layer_weights")),
				snapshot.HoleMask is null
					? null
					: RenameTexture(snapshot.HoleMask, TerrainTile.GetTextureName(Name, snapshot.Coordinate, "holes")));
			tileSetChanged = true;
		}

		if (tileSetChanged)
		{
			RebuildOrder();
		}

		Revision++;
	}

	/// <summary>
	/// Reads a rectangle of the virtual heightfield (see <see cref="TerrainTileLayout"/>), row by row. Samples no tile
	/// stores get <paramref name="missingValue"/>.
	/// </summary>
	/// <returns>How many samples a tile stored.</returns>
	internal int ReadHeightRegion(int globalX, int globalY, int width, int height, Span<ushort> destination, ushort missingValue = 0)
	{
		if (destination.Length < width * height)
		{
			throw new ArgumentException($"The buffer holds {destination.Length} samples; the region needs {width * height}.", nameof(destination));
		}

		destination.Slice(0, width * height).Fill(missingValue);
		var found = new bool[width * height];
		var foundCount = 0;
		var spanX = HeightmapWidth - 1;
		var spanY = HeightmapHeight - 1;
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var tile = _orderedTiles[i];
			if (TryIntersectTileSamples(tile.Coordinate, spanX, spanY, globalX, globalY, width, height, out var region) == false)
			{
				continue;
			}

			var mip = tile.Heightmap.MipLevels[0];
			for (var y = region.MinY; y <= region.MaxY; y++)
			{
				for (var x = region.MinX; x <= region.MaxX; x++)
				{
					var index = (y - globalY) * width + (x - globalX);
					if (found[index])
					{
						continue;
					}

					var sampleX = x - tile.Coordinate.X * spanX;
					var sampleY = y - tile.Coordinate.Y * spanY;
					var offset = ((sampleY * mip.Width) + sampleX) * 2;
					destination[index] = (ushort)(mip.Data[offset] | (mip.Data[offset + 1] << 8));
					found[index] = true;
					foundCount++;
				}
			}
		}

		return foundCount;
	}

	/// <summary>
	/// Writes a rectangle of the virtual heightfield, row by row, into every tile that stores each sample, so the two
	/// copies of a shared edge stay identical. Samples no tile stores are dropped.
	/// </summary>
	/// <returns>The tiles that changed, row by row.</returns>
	internal IReadOnlyList<TerrainTileCoordinate> WriteHeightRegion(int globalX, int globalY, int width, int height, ReadOnlySpan<ushort> source)
	{
		if (source.Length < width * height)
		{
			throw new ArgumentException($"The buffer holds {source.Length} samples; the region needs {width * height}.", nameof(source));
		}

		var touched = new List<TerrainTileCoordinate>();
		var spanX = HeightmapWidth - 1;
		var spanY = HeightmapHeight - 1;
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var tile = _orderedTiles[i];
			if (TryIntersectTileSamples(tile.Coordinate, spanX, spanY, globalX, globalY, width, height, out var region) == false)
			{
				continue;
			}

			var regionWidth = region.MaxX - region.MinX + 1;
			var regionHeight = region.MaxY - region.MinY + 1;
			var values = new ushort[regionWidth * regionHeight];
			for (var y = 0; y < regionHeight; y++)
			{
				for (var x = 0; x < regionWidth; x++)
				{
					values[y * regionWidth + x] = source[(region.MinY + y - globalY) * width + (region.MinX + x - globalX)];
				}
			}

			tile.WriteHeights(
				region.MinX - tile.Coordinate.X * spanX,
				region.MinY - tile.Coordinate.Y * spanY,
				regionWidth,
				regionHeight,
				values);
			touched.Add(tile.Coordinate);
		}

		return touched;
	}

	/// <summary>
	/// Writes a rectangle of the virtual layer map (see <see cref="TerrainTileLayout"/>), row by row, four index and
	/// four weight bytes per texel. Texels no tile stores are dropped.
	/// </summary>
	/// <returns>The tiles that changed, row by row.</returns>
	internal IReadOnlyList<TerrainTileCoordinate> WriteLayerRegion(
		int globalX,
		int globalY,
		int width,
		int height,
		ReadOnlySpan<byte> indices,
		ReadOnlySpan<byte> weights)
	{
		if (indices.Length < width * height * 4 ||
		    weights.Length < width * height * 4)
		{
			throw new ArgumentException($"The region needs {width * height * 4} index and weight bytes.");
		}

		var touched = new List<TerrainTileCoordinate>();
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var tile = _orderedTiles[i];
			var tileMinX = tile.Coordinate.X * LayerMapWidth;
			var tileMinY = tile.Coordinate.Y * LayerMapHeight;
			var minX = Math.Max(globalX, tileMinX);
			var minY = Math.Max(globalY, tileMinY);
			var maxX = Math.Min(globalX + width - 1, tileMinX + LayerMapWidth - 1);
			var maxY = Math.Min(globalY + height - 1, tileMinY + LayerMapHeight - 1);
			if (minX > maxX ||
			    minY > maxY)
			{
				continue;
			}

			var regionWidth = maxX - minX + 1;
			var regionHeight = maxY - minY + 1;
			var tileIndices = new byte[regionWidth * regionHeight * 4];
			var tileWeights = new byte[regionWidth * regionHeight * 4];
			for (var y = 0; y < regionHeight; y++)
			{
				var sourceOffset = ((minY + y - globalY) * width + (minX - globalX)) * 4;
				indices.Slice(sourceOffset, regionWidth * 4).CopyTo(tileIndices.AsSpan(y * regionWidth * 4));
				weights.Slice(sourceOffset, regionWidth * 4).CopyTo(tileWeights.AsSpan(y * regionWidth * 4));
			}

			tile.WriteLayers(minX - tileMinX, minY - tileMinY, regionWidth, regionHeight, tileIndices, tileWeights);
			touched.Add(tile.Coordinate);
		}

		return touched;
	}

	/// <summary>A terrain with one flat tile at <see cref="TerrainTileCoordinate.Origin"/>.</summary>
	public static TerrainAsset CreateDefault(string name, int heightmapWidth = 257, int heightmapHeight = 257, int layerMapWidth = 256, int layerMapHeight = 256)
	{
		var terrain = new TerrainAsset(name, heightmapWidth, heightmapHeight, layerMapWidth, layerMapHeight);
		terrain.AddTile(TerrainTileCoordinate.Origin);

		return terrain;
	}

	/// <summary>
	/// A terrain with one tile at <see cref="TerrainTileCoordinate.Origin"/> holding the given maps, which is what a
	/// terrain saved before tiles existed loads as. The shared settings are left unset.
	/// </summary>
	public static TerrainAsset CreateSingleTile(string name, Texture heightmap, Texture layerIndexMap, Texture layerWeightMap)
	{
		ArgumentNullException.ThrowIfNull(heightmap);
		ArgumentNullException.ThrowIfNull(layerIndexMap);

		var terrain = new TerrainAsset(name, heightmap.Width, heightmap.Height, layerIndexMap.Width, layerIndexMap.Height);
		terrain.InsertTile(new TerrainTile(
			TerrainTileCoordinate.Origin,
			heightmap,
			layerIndexMap,
			layerWeightMap));

		return terrain;
	}

	internal static Texture CloneTexture(Texture source)
	{
		return new Texture(
			source.Name,
			source.Width,
			source.Height,
			source.IsSrgb,
			source.Format,
			CloneMipLevels(source.MipLevels));
	}

	internal static TextureMipData[] CloneMipLevels(TextureMipData[] mipLevels)
	{
		var clone = new TextureMipData[mipLevels.Length];
		for (var i = 0; i < mipLevels.Length; i++)
		{
			var mip = mipLevels[i];
			clone[i] = new TextureMipData(mip.Width, mip.Height, mip.Data.ToArray());
		}

		return clone;
	}

	private void InsertTile(TerrainTile tile)
	{
		if (_tiles.ContainsKey(tile.Coordinate))
		{
			throw new InvalidOperationException($"Terrain '{Name}' already has tile {tile.Coordinate}.");
		}

		if (tile.HeightmapWidth != HeightmapWidth ||
		    tile.HeightmapHeight != HeightmapHeight ||
		    tile.LayerMapWidth != LayerMapWidth ||
		    tile.LayerMapHeight != LayerMapHeight)
		{
			throw new InvalidOperationException(
				$"Tile {tile.Coordinate} is {tile.HeightmapWidth}x{tile.HeightmapHeight} heights and {tile.LayerMapWidth}x{tile.LayerMapHeight} layers; " +
				$"terrain '{Name}' tiles are {HeightmapWidth}x{HeightmapHeight} and {LayerMapWidth}x{LayerMapHeight}.");
		}

		_tiles.Add(tile.Coordinate, tile);
		RebuildOrder();
		Revision++;
	}

	private void RebuildOrder()
	{
		var ordered = _tiles.Values.ToArray();
		Array.Sort(ordered, (left, right) => TerrainTileCoordinate.CompareRowMajor(left.Coordinate, right.Coordinate));
		_orderedTiles = ordered;
	}

	private static Texture RenameTexture(Texture source, string name)
	{
		return new Texture(name, source.Width, source.Height, source.IsSrgb, source.Format, CloneMipLevels(source.MipLevels));
	}

	private static bool TryIntersectTileSamples(
		TerrainTileCoordinate tile,
		int spanX,
		int spanY,
		int globalX,
		int globalY,
		int width,
		int height,
		out (int MinX, int MinY, int MaxX, int MaxY) region)
	{
		var tileMinX = tile.X * spanX;
		var tileMinY = tile.Y * spanY;
		region = (
			Math.Max(globalX, tileMinX),
			Math.Max(globalY, tileMinY),
			Math.Min(globalX + width - 1, tileMinX + spanX),
			Math.Min(globalY + height - 1, tileMinY + spanY));

		return region.MinX <= region.MaxX && region.MinY <= region.MaxY;
	}

	/// <summary>The tile's holes at another heightmap resolution, each new cell a hole where the old cell under it was.</summary>
	private static Texture? CreateResampledHoleMask(TerrainTile tile, int targetWidth, int targetHeight)
	{
		if (tile.HoleMask is null)
		{
			return null;
		}

		var cellsX = TerrainHoleMask.GetCellCount(targetWidth);
		var cellsY = TerrainHoleMask.GetCellCount(targetHeight);
		var holes = TerrainHoleMask.Resample(tile.ReadHoles(), tile.HoleCellsX, tile.HoleCellsY, cellsX, cellsY);
		var packed = TerrainHoleMask.Pack(holes, cellsX, cellsY);

		return packed is null ? null : TerrainHoleMask.CreateTexture(tile.HoleMask.Name, packed.Value);
	}

	private static Texture CreateResampledHeightmap(Texture source, int targetWidth, int targetHeight)
	{
		var sourceMip = source.MipLevels[0];
		var data = new byte[targetWidth * targetHeight * 2];
		for (var y = 0; y < targetHeight; y++)
		{
			var sourceY = GetResampleCoordinate(y, targetHeight, sourceMip.Height);
			for (var x = 0; x < targetWidth; x++)
			{
				var sourceX = GetResampleCoordinate(x, targetWidth, sourceMip.Width);
				var value = SampleR16Bilinear(sourceMip, sourceX, sourceY);
				var offset = ((y * targetWidth) + x) * 2;
				data[offset] = (byte)value;
				data[offset + 1] = (byte)(value >> 8);
			}
		}

		return new Texture(source.Name, targetWidth, targetHeight, false, TextureFormat.R16Unorm,
			[new TextureMipData(targetWidth, targetHeight, data)]);
	}

	private static (Texture Indices, Texture Weights) CreateResampledLayerMaps(
		Texture sourceIndices,
		Texture sourceWeights,
		int targetWidth,
		int targetHeight)
	{
		var sourceIndexMip = sourceIndices.MipLevels[0];
		var sourceWeightMip = sourceWeights.MipLevels[0];
		var indices = new byte[targetWidth * targetHeight * 4];
		var weights = new byte[targetWidth * targetHeight * 4];
		for (var y = 0; y < targetHeight; y++)
		{
			var sourceY = GetResampleCoordinate(y, targetHeight, sourceIndexMip.Height);
			for (var x = 0; x < targetWidth; x++)
			{
				var sourceX = GetResampleCoordinate(x, targetWidth, sourceIndexMip.Width);
				ResampleLayerPixel(sourceIndexMip, sourceWeightMip, sourceX, sourceY, indices, weights, y * targetWidth + x);
			}
		}

		var indexMip = new TextureMipData(targetWidth, targetHeight, indices);
		var weightMip = new TextureMipData(targetWidth, targetHeight, weights);
		var mips = TerrainLayerMapUtility.GenerateLayerMipChain(indexMip, weightMip);
		return (
			new Texture(sourceIndices.Name, targetWidth, targetHeight, false, TextureFormat.Rgba8Uint, mips.Indices),
			new Texture(sourceWeights.Name, targetWidth, targetHeight, false, TextureFormat.Rgba8Unorm, mips.Weights));
	}

	private static void ResampleLayerPixel(
		TextureMipData sourceIndices,
		TextureMipData sourceWeights,
		float sourceX,
		float sourceY,
		byte[] destinationIndices,
		byte[] destinationWeights,
		int destinationPixel)
	{
		var x0 = Math.Clamp((int)MathF.Floor(sourceX), 0, sourceIndices.Width - 1);
		var y0 = Math.Clamp((int)MathF.Floor(sourceY), 0, sourceIndices.Height - 1);
		var x1 = Math.Min(x0 + 1, sourceIndices.Width - 1);
		var y1 = Math.Min(y0 + 1, sourceIndices.Height - 1);
		var tx = sourceX - x0;
		var ty = sourceY - y0;
		var layerWeights = new Dictionary<byte, float>();
		AccumulateLayerPixel(x0, y0, (1.0f - tx) * (1.0f - ty));
		AccumulateLayerPixel(x1, y0, tx * (1.0f - ty));
		AccumulateLayerPixel(x0, y1, (1.0f - tx) * ty);
		AccumulateLayerPixel(x1, y1, tx * ty);

		var offset = destinationPixel * 4;
		var strongestLayers = layerWeights
			.Where(pair => pair.Value > 0.0f)
			.OrderByDescending(pair => pair.Value)
			.ThenBy(pair => pair.Key)
			.Take(4)
			.ToArray();
		if (strongestLayers.Length == 0)
		{
			destinationWeights[offset] = 255;
			return;
		}

		var totalWeight = strongestLayers.Sum(pair => pair.Value);
		var remaining = 255;
		for (var i = 0; i < strongestLayers.Length; i++)
		{
			destinationIndices[offset + i] = strongestLayers[i].Key;
			var weight = i == strongestLayers.Length - 1
				? remaining
				: Math.Clamp((int)MathF.Round(strongestLayers[i].Value / totalWeight * 255.0f), 0, remaining);
			destinationWeights[offset + i] = (byte)weight;
			remaining -= weight;
		}

		void AccumulateLayerPixel(int x, int y, float bilinearWeight)
		{
			var sourceOffset = ((y * sourceIndices.Width) + x) * 4;
			for (var channel = 0; channel < 4; channel++)
			{
				var weight = sourceWeights.Data[sourceOffset + channel];
				if (weight == 0)
				{
					continue;
				}

				var layer = sourceIndices.Data[sourceOffset + channel];
				layerWeights[layer] = layerWeights.TryGetValue(layer, out var total)
					? total + weight * bilinearWeight
					: weight * bilinearWeight;
			}
		}
	}

	private static ushort SampleR16Bilinear(TextureMipData source, float sourceX, float sourceY)
	{
		var x0 = Math.Clamp((int)MathF.Floor(sourceX), 0, source.Width - 1);
		var y0 = Math.Clamp((int)MathF.Floor(sourceY), 0, source.Height - 1);
		var x1 = Math.Min(x0 + 1, source.Width - 1);
		var y1 = Math.Min(y0 + 1, source.Height - 1);
		var tx = sourceX - x0;
		var ty = sourceY - y0;
		var top = Lerp(ReadR16(source, x0, y0), ReadR16(source, x1, y0), tx);
		var bottom = Lerp(ReadR16(source, x0, y1), ReadR16(source, x1, y1), tx);
		return (ushort)Math.Clamp((int)MathF.Round(Lerp(top, bottom, ty)), 0, ushort.MaxValue);
	}

	private static ushort ReadR16(TextureMipData source, int x, int y)
	{
		var offset = ((y * source.Width) + x) * 2;
		return (ushort)(source.Data[offset] | (source.Data[offset + 1] << 8));
	}

	private static float GetResampleCoordinate(int targetCoordinate, int targetSize, int sourceSize)
	{
		return targetSize <= 1 || sourceSize <= 1
			? 0.0f
			: targetCoordinate / (float)(targetSize - 1) * (sourceSize - 1);
	}

	private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
