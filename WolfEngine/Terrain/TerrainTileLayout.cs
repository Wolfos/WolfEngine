using System.Numerics;

namespace WolfEngine;

/// <summary>
/// Where a tiled terrain's tiles and samples sit in the terrain entity's local space: the mapping between local
/// positions, tile coordinates and the terrain's virtual heightfield. Every tile of a terrain shares one layout.
/// </summary>
/// <remarks>
/// <para>
/// Heights are vertex-centred: a tile's heightmap has a sample on each of its four edges, and neighbouring tiles both
/// store the samples of the edge they share (as Unity does, 1025 samples over 1000 m). The virtual heightfield numbers
/// samples across the whole grid, so global sample <c>(gx, gy)</c> is sample <c>(gx - x * (W - 1), gy - y * (H - 1))</c>
/// of tile (x, y), and a sample on a tile edge belongs to every tile that edge touches.
/// </para>
/// <para>
/// Layer maps are texel-centred and not duplicated: global texel <c>(qx, qy)</c> is texel
/// <c>(qx - x * L, qy - y * L)</c> of tile (x, y) and belongs to exactly one tile.
/// </para>
/// </remarks>
internal readonly struct TerrainTileLayout : IEquatable<TerrainTileLayout>
{
	public TerrainTileLayout(Vector2 tileSizeMeters, int heightmapWidth, int heightmapHeight, int layerMapWidth, int layerMapHeight)
	{
		TileSizeMeters = new Vector2(MathF.Max(tileSizeMeters.X, 0.001f), MathF.Max(tileSizeMeters.Y, 0.001f));
		HeightmapWidth = Math.Max(heightmapWidth, 2);
		HeightmapHeight = Math.Max(heightmapHeight, 2);
		LayerMapWidth = Math.Max(layerMapWidth, 1);
		LayerMapHeight = Math.Max(layerMapHeight, 1);
	}

	/// <summary>The size of one tile along local X and Z.</summary>
	public Vector2 TileSizeMeters { get; }

	/// <summary>Height samples per tile along X, edge samples included.</summary>
	public int HeightmapWidth { get; }

	/// <summary>Height samples per tile along Z, edge samples included.</summary>
	public int HeightmapHeight { get; }

	/// <summary>Layer-map texels per tile along X.</summary>
	public int LayerMapWidth { get; }

	/// <summary>Layer-map texels per tile along Z.</summary>
	public int LayerMapHeight { get; }

	/// <summary>Distance between neighbouring height samples along local X and Z.</summary>
	public Vector2 SampleSpacing => new(
		TileSizeMeters.X / (HeightmapWidth - 1),
		TileSizeMeters.Y / (HeightmapHeight - 1));

	/// <summary>The local XZ position of a tile's corner with the smallest coordinates.</summary>
	public Vector2 GetTileMinCorner(TerrainTileCoordinate tile)
	{
		return new Vector2(
			(tile.X - 0.5f) * TileSizeMeters.X,
			(tile.Y - 0.5f) * TileSizeMeters.Y);
	}

	/// <summary>The local XZ position of a tile's centre.</summary>
	public Vector2 GetTileCenter(TerrainTileCoordinate tile)
	{
		return new Vector2(tile.X * TileSizeMeters.X, tile.Y * TileSizeMeters.Y);
	}

	/// <summary>
	/// The tile whose rectangle contains a local XZ position. A position exactly on an edge between two tiles maps to
	/// the tile with the larger coordinate; <see cref="GetTileCandidatesAt"/> also returns the other.
	/// </summary>
	public TerrainTileCoordinate GetTileAt(Vector2 localPosition)
	{
		return new TerrainTileCoordinate(
			(int)MathF.Floor(localPosition.X / TileSizeMeters.X + 0.5f),
			(int)MathF.Floor(localPosition.Y / TileSizeMeters.Y + 0.5f));
	}

	/// <summary>
	/// Up to four tiles whose rectangles contain a local XZ position, nearest first: one inside a tile, two on an edge
	/// and four on a corner, within <paramref name="toleranceMeters"/>. Callers pick the first that exists, so a point on
	/// the outer edge of the grid still finds its tile.
	/// </summary>
	public int GetTileCandidatesAt(Vector2 localPosition, Span<TerrainTileCoordinate> destination, float toleranceMeters = 1e-3f)
	{
		var primary = GetTileAt(localPosition);
		var minCorner = GetTileMinCorner(primary);
		var offsetX = localPosition.X - minCorner.X;
		var offsetY = localPosition.Y - minCorner.Y;
		var alternateX = offsetX <= toleranceMeters
			? -1
			: (offsetX >= TileSizeMeters.X - toleranceMeters ? 1 : 0);
		var alternateY = offsetY <= toleranceMeters
			? -1
			: (offsetY >= TileSizeMeters.Y - toleranceMeters ? 1 : 0);
		var count = 0;
		destination[count++] = primary;
		if (alternateX != 0)
		{
			destination[count++] = primary.Offset(alternateX, 0);
		}

		if (alternateY != 0)
		{
			destination[count++] = primary.Offset(0, alternateY);
		}

		if (alternateX != 0 &&
		    alternateY != 0)
		{
			destination[count++] = primary.Offset(alternateX, alternateY);
		}

		return count;
	}

	/// <summary>
	/// A local XZ position in a tile's height-sample space: (0, 0) is the tile's first sample and
	/// <c>(W - 1, H - 1)</c> its last. Positions outside the tile give coordinates outside that range.
	/// </summary>
	public Vector2 GetTileSamplePosition(TerrainTileCoordinate tile, Vector2 localPosition)
	{
		var minCorner = GetTileMinCorner(tile);
		var u = (localPosition.X - minCorner.X) / TileSizeMeters.X;
		var v = (localPosition.Y - minCorner.Y) / TileSizeMeters.Y;

		return new Vector2(u * (HeightmapWidth - 1), v * (HeightmapHeight - 1));
	}

	/// <summary>The local XZ position of a tile's height sample.</summary>
	public Vector2 GetSampleLocalPosition(TerrainTileCoordinate tile, int sampleX, int sampleY)
	{
		var minCorner = GetTileMinCorner(tile);
		var spacing = SampleSpacing;

		return new Vector2(minCorner.X + sampleX * spacing.X, minCorner.Y + sampleY * spacing.Y);
	}

	/// <summary>A tile's height sample as a sample of the virtual heightfield.</summary>
	public (int X, int Y) GetGlobalSample(TerrainTileCoordinate tile, int sampleX, int sampleY)
	{
		return (tile.X * (HeightmapWidth - 1) + sampleX, tile.Y * (HeightmapHeight - 1) + sampleY);
	}

	/// <summary>
	/// The tiles that store a sample of the virtual heightfield, with the sample's position in each: one for an
	/// interior sample, two on an edge, four on a corner. Returns how many were written.
	/// </summary>
	public int GetTilesStoringGlobalSample(int globalX, int globalY, Span<(TerrainTileCoordinate Tile, int SampleX, int SampleY)> destination)
	{
		var spanX = HeightmapWidth - 1;
		var spanY = HeightmapHeight - 1;
		var tileX = FloorDivide(globalX, spanX);
		var tileY = FloorDivide(globalY, spanY);
		var localX = globalX - tileX * spanX;
		var localY = globalY - tileY * spanY;
		var count = 0;
		destination[count++] = (new TerrainTileCoordinate(tileX, tileY), localX, localY);
		if (localX == 0)
		{
			destination[count++] = (new TerrainTileCoordinate(tileX - 1, tileY), spanX, localY);
		}

		if (localY == 0)
		{
			destination[count++] = (new TerrainTileCoordinate(tileX, tileY - 1), localX, spanY);
		}

		if (localX == 0 &&
		    localY == 0)
		{
			destination[count++] = (new TerrainTileCoordinate(tileX - 1, tileY - 1), spanX, spanY);
		}

		return count;
	}

	/// <summary>The tile storing a texel of the virtual layer map, and the texel's position in it.</summary>
	public (TerrainTileCoordinate Tile, int TexelX, int TexelY) GetTileStoringGlobalLayerTexel(int globalX, int globalY)
	{
		var tileX = FloorDivide(globalX, LayerMapWidth);
		var tileY = FloorDivide(globalY, LayerMapHeight);

		return (new TerrainTileCoordinate(tileX, tileY), globalX - tileX * LayerMapWidth, globalY - tileY * LayerMapHeight);
	}

	public bool Equals(TerrainTileLayout other)
	{
		return TileSizeMeters == other.TileSizeMeters &&
		       HeightmapWidth == other.HeightmapWidth &&
		       HeightmapHeight == other.HeightmapHeight &&
		       LayerMapWidth == other.LayerMapWidth &&
		       LayerMapHeight == other.LayerMapHeight;
	}

	public override bool Equals(object? obj) => obj is TerrainTileLayout other && Equals(other);

	public override int GetHashCode() => HashCode.Combine(TileSizeMeters, HeightmapWidth, HeightmapHeight, LayerMapWidth, LayerMapHeight);

	public static bool operator ==(TerrainTileLayout left, TerrainTileLayout right) => left.Equals(right);

	public static bool operator !=(TerrainTileLayout left, TerrainTileLayout right) => left.Equals(right) == false;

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
