using System.Globalization;

namespace WolfEngine;

/// <summary>
/// The grid position of one tile of a terrain. Tile (0, 0) is centred on the terrain entity's origin, and tile (x, y)
/// covers the terrain-local rectangle from <c>(x - 0.5, y - 0.5)</c> to <c>(x + 0.5, y + 0.5)</c> times the tile size,
/// with local X along the grid's X and local Z along its Y. Coordinates may be negative and a grid need not be
/// contiguous: a missing neighbour is an open edge. See docs/terrain.md.
/// </summary>
public readonly record struct TerrainTileCoordinate(int X, int Y)
{
	/// <summary>The tile a single-tile terrain, including every terrain migrated from the one-heightmap format, uses.</summary>
	public static TerrainTileCoordinate Origin => new(0, 0);

	/// <summary>
	/// The tile's file name without extension, such as <c>x3_y-2</c>. Tile files are addressed by this name inside the
	/// terrain's tile folder, so it never changes for a coordinate.
	/// </summary>
	public string FileStem => string.Create(CultureInfo.InvariantCulture, $"x{X}_y{Y}");

	/// <summary>The tile <paramref name="deltaX"/> and <paramref name="deltaY"/> grid steps away from this one.</summary>
	public TerrainTileCoordinate Offset(int deltaX, int deltaY)
	{
		return new TerrainTileCoordinate(X + deltaX, Y + deltaY);
	}

	/// <summary>Reads a coordinate from its <see cref="FileStem"/> form.</summary>
	public static bool TryParse(string? text, out TerrainTileCoordinate coordinate)
	{
		coordinate = default;
		if (string.IsNullOrEmpty(text) ||
		    text.StartsWith('x') == false)
		{
			return false;
		}

		var separator = text.IndexOf("_y", StringComparison.Ordinal);
		if (separator < 2)
		{
			return false;
		}

		if (int.TryParse(text.AsSpan(1, separator - 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x) == false ||
		    int.TryParse(text.AsSpan(separator + 2), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y) == false)
		{
			return false;
		}

		coordinate = new TerrainTileCoordinate(x, y);
		return true;
	}

	/// <summary>Orders tiles row by row: by <see cref="Y"/>, then <see cref="X"/>.</summary>
	public static int CompareRowMajor(TerrainTileCoordinate left, TerrainTileCoordinate right)
	{
		var byRow = left.Y.CompareTo(right.Y);
		if (byRow != 0)
		{
			return byRow;
		}

		return left.X.CompareTo(right.X);
	}

	public override string ToString() => FileStem;
}
