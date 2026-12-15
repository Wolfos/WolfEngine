using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

/// <summary>
/// The heights one sculpt stroke edits: the terrain's virtual heightfield (see <see cref="TerrainTileLayout"/>), where a
/// sample on a tile edge belongs to every tile storing it. Tiles the stroke has changed are read from and written to a
/// preview copy of their heightmap, which the terrain draws in place of the tile's own until the stroke ends; the tiles
/// themselves, and the CPU queries and physics built from them, keep their heights until then.
/// </summary>
/// <remarks>
/// A write goes to every tile that stores the sample, so the two copies of a shared edge cannot drift apart. Samples no
/// tile stores read as missing and are never written.
/// </remarks>
internal sealed class TerrainStrokeHeightfield
{
	/// <summary>What <see cref="Read"/> returns for a sample no tile stores.</summary>
	public const int Missing = -1;

	private readonly TerrainAsset _terrainAsset;
	private readonly Guid _terrainAssetId;
	private readonly TerrainTileLayout _layout;
	private readonly Dictionary<TerrainTileCoordinate, TerrainStrokeHeightPreview> _previews = new();
	private readonly List<TerrainStrokeHeightPreview> _orderedPreviews = new();

	public TerrainStrokeHeightfield(TerrainAsset terrainAsset, Guid terrainAssetId, TerrainTileLayout layout)
	{
		_terrainAsset = terrainAsset ?? throw new ArgumentNullException(nameof(terrainAsset));
		_terrainAssetId = terrainAssetId;
		_layout = layout;
	}

	public TerrainTileLayout Layout => _layout;

	/// <summary>The tiles the stroke has changed, in the order it first changed them.</summary>
	public IReadOnlyList<TerrainStrokeHeightPreview> Previews => _orderedPreviews;

	/// <summary>The preview heightmaps by tile, as the terrain component publishes them to the renderer.</summary>
	public IReadOnlyDictionary<TerrainTileCoordinate, Texture> CreatePreviewTextureMap()
	{
		var map = new Dictionary<TerrainTileCoordinate, Texture>(_orderedPreviews.Count);
		for (var i = 0; i < _orderedPreviews.Count; i++)
		{
			map[_orderedPreviews[i].Tile.Coordinate] = _orderedPreviews[i].Texture;
		}

		return map;
	}

	/// <summary>
	/// Reads a rectangle of the virtual heightfield, row by row, as values from 0 to 65535, or <see cref="Missing"/> where
	/// no tile stores the sample.
	/// </summary>
	public void Read(int globalX, int globalY, int width, int height, Span<int> destination)
	{
		if (destination.Length < width * height)
		{
			throw new ArgumentException($"The buffer holds {destination.Length} samples; the region needs {width * height}.", nameof(destination));
		}

		destination.Slice(0, width * height).Fill(Missing);
		var spanX = _layout.HeightmapWidth - 1;
		var spanY = _layout.HeightmapHeight - 1;
		var minTileX = FloorDivide(globalX, spanX) - 1;
		var minTileY = FloorDivide(globalY, spanY) - 1;
		var maxTileX = FloorDivide(globalX + width - 1, spanX);
		var maxTileY = FloorDivide(globalY + height - 1, spanY);
		for (var tileY = minTileY; tileY <= maxTileY; tileY++)
		{
			for (var tileX = minTileX; tileX <= maxTileX; tileX++)
			{
				var coordinate = new TerrainTileCoordinate(tileX, tileY);
				if (TryIntersect(coordinate, globalX, globalY, width, height, out var region) == false ||
				    TryGetSamples(coordinate, out var samples) == false)
				{
					continue;
				}

				for (var y = region.MinY; y <= region.MaxY; y++)
				{
					var sampleY = y - tileY * spanY;
					for (var x = region.MinX; x <= region.MaxX; x++)
					{
						var sampleX = x - tileX * spanX;
						var offset = ((sampleY * _layout.HeightmapWidth) + sampleX) * 2;
						destination[(y - globalY) * width + (x - globalX)] = samples[offset] | (samples[offset + 1] << 8);
					}
				}
			}
		}
	}

	/// <summary>
	/// Writes a rectangle of the virtual heightfield, row by row, into every tile storing each sample. Values below zero
	/// leave their sample unchanged. Returns whether any sample changed.
	/// </summary>
	public bool Write(int globalX, int globalY, int width, int height, ReadOnlySpan<int> source)
	{
		if (source.Length < width * height)
		{
			throw new ArgumentException($"The buffer holds {source.Length} samples; the region needs {width * height}.", nameof(source));
		}

		var changed = false;
		var spanX = _layout.HeightmapWidth - 1;
		var spanY = _layout.HeightmapHeight - 1;
		var minTileX = FloorDivide(globalX, spanX) - 1;
		var minTileY = FloorDivide(globalY, spanY) - 1;
		var maxTileX = FloorDivide(globalX + width - 1, spanX);
		var maxTileY = FloorDivide(globalY + height - 1, spanY);
		for (var tileY = minTileY; tileY <= maxTileY; tileY++)
		{
			for (var tileX = minTileX; tileX <= maxTileX; tileX++)
			{
				var coordinate = new TerrainTileCoordinate(tileX, tileY);
				if (TryIntersect(coordinate, globalX, globalY, width, height, out var region) == false ||
				    _terrainAsset.TryGetTile(coordinate, out var tile) == false)
				{
					continue;
				}

				TerrainStrokeHeightPreview? preview = null;
				for (var y = region.MinY; y <= region.MaxY; y++)
				{
					var sampleY = y - tileY * spanY;
					for (var x = region.MinX; x <= region.MaxX; x++)
					{
						var value = source[(y - globalY) * width + (x - globalX)];
						if (value < 0)
						{
							continue;
						}

						var sampleX = x - tileX * spanX;
						preview ??= GetOrCreatePreview(tile);
						if (preview.WriteSample(sampleX, sampleY, (ushort)Math.Min(value, ushort.MaxValue)))
						{
							changed = true;
						}
					}
				}
			}
		}

		return changed;
	}

	/// <summary>Hands the samples written since the last call to the preview textures, so the next frame draws them.</summary>
	public void UploadChangedPreviews()
	{
		for (var i = 0; i < _orderedPreviews.Count; i++)
		{
			_orderedPreviews[i].UploadIfChanged();
		}
	}

	private TerrainStrokeHeightPreview GetOrCreatePreview(TerrainTile tile)
	{
		if (_previews.TryGetValue(tile.Coordinate, out var preview))
		{
			return preview;
		}

		preview = new TerrainStrokeHeightPreview(tile, tile.CaptureSnapshot(_terrainAssetId));
		_previews.Add(tile.Coordinate, preview);
		_orderedPreviews.Add(preview);

		return preview;
	}

	private bool TryGetSamples(TerrainTileCoordinate coordinate, out byte[] samples)
	{
		if (_previews.TryGetValue(coordinate, out var preview))
		{
			samples = preview.Samples;
			return true;
		}

		if (_terrainAsset.TryGetTile(coordinate, out var tile))
		{
			samples = tile.Heightmap.MipLevels[0].Data;
			return true;
		}

		samples = [];
		return false;
	}

	private bool TryIntersect(
		TerrainTileCoordinate tile,
		int globalX,
		int globalY,
		int width,
		int height,
		out (int MinX, int MinY, int MaxX, int MaxY) region)
	{
		var spanX = _layout.HeightmapWidth - 1;
		var spanY = _layout.HeightmapHeight - 1;
		var tileMinX = tile.X * spanX;
		var tileMinY = tile.Y * spanY;
		region = (
			Math.Max(globalX, tileMinX),
			Math.Max(globalY, tileMinY),
			Math.Min(globalX + width - 1, tileMinX + spanX),
			Math.Min(globalY + height - 1, tileMinY + spanY));

		return region.MinX <= region.MaxX && region.MinY <= region.MaxY;
	}

	internal static int FloorDivide(int value, int divisor)
	{
		var quotient = value / divisor;
		if (value % divisor != 0 &&
		    (value < 0) != (divisor < 0))
		{
			quotient--;
		}

		return quotient;
	}
}

/// <summary>
/// One tile's heights during a sculpt stroke: an <see cref="TextureFormat.R16Unorm"/> copy of its heightmap that the
/// stroke writes, the tile as it was before the stroke, and the samples the stroke changed.
/// </summary>
internal sealed class TerrainStrokeHeightPreview
{
	private bool _changedSinceUpload;

	public TerrainStrokeHeightPreview(TerrainTile tile, TerrainTileSnapshot before)
	{
		Tile = tile ?? throw new ArgumentNullException(nameof(tile));
		Before = before;
		var source = tile.Heightmap.MipLevels[0];
		Samples = source.Data.ToArray();
		Texture = new Texture(
			tile.Heightmap.Name + "__stroke_preview",
			source.Width,
			source.Height,
			false,
			TextureFormat.R16Unorm,
			[new TextureMipData(source.Width, source.Height, Samples)]);
	}

	public TerrainTile Tile { get; }

	/// <summary>The tile before the stroke, for undo.</summary>
	public TerrainTileSnapshot Before { get; }

	/// <summary>The preview's R16 samples, two bytes per sample, row by row.</summary>
	public byte[] Samples { get; }

	/// <summary>The texture the terrain draws in place of the tile's heightmap during the stroke.</summary>
	public Texture Texture { get; }

	/// <summary>The samples the stroke changed, widened by one for the normals around them; null until one changes.</summary>
	public TerrainHeightmapDirtyRegion? DirtyRegion { get; private set; }

	/// <summary>Writes one sample, returning whether its value changed.</summary>
	public bool WriteSample(int sampleX, int sampleY, ushort value)
	{
		var offset = ((sampleY * Texture.Width) + sampleX) * 2;
		var current = (ushort)(Samples[offset] | (Samples[offset + 1] << 8));
		if (current == value)
		{
			return false;
		}

		Samples[offset] = (byte)value;
		Samples[offset + 1] = (byte)(value >> 8);
		_changedSinceUpload = true;
		var sampleRegion = new TerrainHeightmapDirtyRegion(sampleX - 1, sampleY - 1, 3, 3, Texture.Width, Texture.Height);
		DirtyRegion = DirtyRegion.HasValue
			? TerrainHeightmapDirtyRegion.Union(DirtyRegion.Value, sampleRegion)
			: sampleRegion;

		return true;
	}

	public void UploadIfChanged()
	{
		if (_changedSinceUpload == false)
		{
			return;
		}

		Texture.ApplyTextureData(
			Texture.Width,
			Texture.Height,
			false,
			TextureFormat.R16Unorm,
			[new TextureMipData(Texture.Width, Texture.Height, Samples)]);
		_changedSinceUpload = false;
	}
}
