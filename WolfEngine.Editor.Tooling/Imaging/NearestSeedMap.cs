namespace WolfEngine.Editor.Tooling.Imaging;

/// <summary>
/// The nearest seed pixel of every pixel in an image, by exact Euclidean distance. Runs in linear time whatever the
/// distance to the seeds, so large, mostly empty atlases stay cheap.
/// </summary>
internal sealed class NearestSeedMap
{
	private const int NoSeed = -1;

	private readonly int[] _nearest;
	private readonly int _width;

	private NearestSeedMap(int[] nearest, int width)
	{
		_nearest = nearest;
		_width = width;
	}

	/// <summary>The index of the seed nearest to the pixel at <paramref name="index"/>; a seed's nearest is itself.</summary>
	public int this[int index] => _nearest[index];

	/// <summary>The squared distance in pixels between the pixel at <paramref name="index"/> and its nearest seed.</summary>
	public long DistanceSquared(int index)
	{
		var seed = _nearest[index];
		long deltaX = (index % _width) - (seed % _width);
		long deltaY = (index / _width) - (seed / _width);

		return (deltaX * deltaX) + (deltaY * deltaY);
	}

	/// <returns>The map, or null when no pixel is a seed.</returns>
	public static NearestSeedMap? Build(int width, int height, Func<int, bool> isSeed)
	{
		var nearest = new int[width * height];
		if (FindNearestRows(nearest, width, height, isSeed) == false) return null;

		Parallel.For(
			0,
			height,
			() => new RowEnvelope(width),
			(y, _, envelope) =>
			{
				envelope.Resolve(nearest.AsSpan(y * width, width), y);

				return envelope;
			},
			_ => { });

		return new NearestSeedMap(nearest, width);
	}

	/// <summary>Gives every pixel the row of the nearest seed in its own column, or <see cref="NoSeed"/>.</summary>
	private static bool FindNearestRows(int[] rows, int width, int height, Func<int, bool> isSeed)
	{
		var found = false;
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var index = (y * width) + x;
				if (isSeed(index))
				{
					rows[index] = y;
					found = true;
				}
				else
				{
					rows[index] = y > 0 ? rows[index - width] : NoSeed;
				}
			}
		}

		for (var y = height - 2; y >= 0; y--)
		{
			for (var x = 0; x < width; x++)
			{
				var index = (y * width) + x;
				var below = rows[index + width];
				if (below == NoSeed) continue;

				if (rows[index] == NoSeed || Math.Abs(below - y) < Math.Abs(y - rows[index]))
				{
					rows[index] = below;
				}
			}
		}

		return found;
	}

	/// <summary>
	/// Combines the columns of one row. Each column with a seed is a parabola of squared distance along the row, and the
	/// nearest seed of a pixel belongs to the lowest parabola there (Felzenszwalb and Huttenlocher).
	/// </summary>
	private sealed class RowEnvelope(int width)
	{
		private readonly int[] _seedRows = new int[width];
		private readonly int[] _columns = new int[width];
		private readonly double[] _starts = new double[width];

		public void Resolve(Span<int> row, int y)
		{
			row.CopyTo(_seedRows);
			var count = 0;
			for (var x = 0; x < width; x++)
			{
				if (_seedRows[x] == NoSeed) continue;

				var start = double.NegativeInfinity;
				while (count > 0)
				{
					start = Intersect(_columns[count - 1], x, y);
					if (start > _starts[count - 1]) break;

					count--;
					start = double.NegativeInfinity;
				}

				_columns[count] = x;
				_starts[count] = start;
				count++;
			}

			var current = 0;
			for (var x = 0; x < width; x++)
			{
				while (current + 1 < count && _starts[current + 1] < x)
				{
					current++;
				}

				var column = _columns[current];
				row[x] = (_seedRows[column] * width) + column;
			}
		}

		private double Intersect(int left, int right, int y)
		{
			return (Height(right, y) - Height(left, y)) / (2.0 * (right - left));
		}

		private double Height(int column, int y)
		{
			double deltaY = _seedRows[column] - y;

			return (deltaY * deltaY) + ((double)column * column);
		}
	}
}
