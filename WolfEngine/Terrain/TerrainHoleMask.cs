using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// The packing of a terrain tile's hole mask. A tile has one hole flag per heightmap cell, the square between four
/// neighbouring height samples, so a tile of W x H samples has (W - 1) x (H - 1) cells. The mask packs sixteen cells of
/// a row into each texel of an <see cref="TextureFormat.R16Unorm"/> texture: bit b of texel (x, y) is cell
/// (x * 16 + b, y), and a set bit is a hole. Shaders read the texel's value back as an integer, which R16Unorm holds
/// exactly. See docs/terrain.md.
/// </summary>
internal static class TerrainHoleMask
{
	/// <summary>Cells packed into one texel.</summary>
	public const int CellsPerTexel = 16;

	/// <summary>Cells along X of a tile with the given height samples along X.</summary>
	public static int GetCellCount(int heightSamples)
	{
		return Math.Max(heightSamples - 1, 1);
	}

	/// <summary>Texels along X of a mask for the given cells along X.</summary>
	public static int GetTexelWidth(int cellsX)
	{
		return (Math.Max(cellsX, 1) + CellsPerTexel - 1) / CellsPerTexel;
	}

	/// <summary>Packs one flag per cell, row by row, into a mask's top mip. Null when no cell is a hole.</summary>
	public static TextureMipData? Pack(ReadOnlySpan<bool> holes, int cellsX, int cellsY)
	{
		if (holes.Length != cellsX * cellsY)
		{
			throw new ArgumentException($"A {cellsX}x{cellsY} hole mask needs {cellsX * cellsY} flags; {holes.Length} were given.", nameof(holes));
		}

		if (holes.Contains(true) == false)
		{
			return null;
		}

		var texelWidth = GetTexelWidth(cellsX);
		var data = new byte[texelWidth * cellsY * 2];
		for (var y = 0; y < cellsY; y++)
		{
			for (var x = 0; x < cellsX; x++)
			{
				if (holes[y * cellsX + x] == false)
				{
					continue;
				}

				SetBit(data, texelWidth, x, y);
			}
		}

		return new TextureMipData(texelWidth, cellsY, data);
	}

	/// <summary>Unpacks a mask's top mip to one flag per cell, row by row.</summary>
	public static bool[] Unpack(TextureMipData mask, int cellsX, int cellsY)
	{
		var holes = new bool[cellsX * cellsY];
		for (var y = 0; y < cellsY; y++)
		{
			for (var x = 0; x < cellsX; x++)
			{
				holes[y * cellsX + x] = IsHole(mask, x, y);
			}
		}

		return holes;
	}

	/// <summary>Whether a cell of a packed mask is a hole. Cells outside the mask are not.</summary>
	public static bool IsHole(TextureMipData mask, int cellX, int cellY)
	{
		if (cellX < 0 ||
		    cellY < 0 ||
		    cellY >= mask.Height ||
		    cellX >= mask.Width * CellsPerTexel)
		{
			return false;
		}

		var offset = ((cellY * mask.Width) + (cellX / CellsPerTexel)) * 2;
		var texel = mask.Data[offset] | (mask.Data[offset + 1] << 8);

		return ((texel >> (cellX % CellsPerTexel)) & 1) != 0;
	}

	/// <summary>Whether any cell of a packed mask is a hole.</summary>
	public static bool HasAnyHole(TextureMipData mask)
	{
		return mask.Data.AsSpan(0, mask.Width * mask.Height * 2).ContainsAnyExcept((byte)0);
	}

	/// <summary>Whether any cell in a rectangle of cells is a hole. The rectangle is clipped to the mask.</summary>
	public static bool AnyHoleInRegion(TextureMipData mask, int cellX, int cellY, int width, int height)
	{
		var minX = Math.Max(cellX, 0);
		var minY = Math.Max(cellY, 0);
		var maxX = Math.Min(cellX + width, mask.Width * CellsPerTexel);
		var maxY = Math.Min(cellY + height, mask.Height);
		for (var y = minY; y < maxY; y++)
		{
			for (var x = minX; x < maxX; x++)
			{
				if (IsHole(mask, x, y))
				{
					return true;
				}
			}
		}

		return false;
	}

	/// <summary>A mask texture for a tile from a packed top mip.</summary>
	public static Texture CreateTexture(string name, TextureMipData mask)
	{
		return new Texture(name, mask.Width, mask.Height, false, TextureFormat.R16Unorm, [mask]);
	}

	/// <summary>
	/// Resamples one flag per cell to another cell resolution, each new cell taking the old cell under its centre, as a
	/// heightmap resize keeps the holes where they were.
	/// </summary>
	public static bool[] Resample(ReadOnlySpan<bool> holes, int cellsX, int cellsY, int newCellsX, int newCellsY)
	{
		var resampled = new bool[newCellsX * newCellsY];
		for (var y = 0; y < newCellsY; y++)
		{
			var sourceY = Math.Clamp((int)((y + 0.5) * cellsY / newCellsY), 0, cellsY - 1);
			for (var x = 0; x < newCellsX; x++)
			{
				var sourceX = Math.Clamp((int)((x + 0.5) * cellsX / newCellsX), 0, cellsX - 1);
				resampled[y * newCellsX + x] = holes[sourceY * cellsX + sourceX];
			}
		}

		return resampled;
	}

	private static void SetBit(byte[] data, int texelWidth, int cellX, int cellY)
	{
		var offset = ((cellY * texelWidth) + (cellX / CellsPerTexel)) * 2;
		var bit = cellX % CellsPerTexel;
		if (bit < 8)
		{
			data[offset] |= (byte)(1 << bit);
			return;
		}

		data[offset + 1] |= (byte)(1 << (bit - 8));
	}
}
