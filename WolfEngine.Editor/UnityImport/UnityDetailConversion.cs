namespace WolfEngine.Editor.UnityImport;

/// <summary>How well one Unity detail prototype's painted density is explained by the terrain's layers.</summary>
/// <param name="Densities">Plants per square metre the prototype grows on each layer where that layer is fully painted.</param>
/// <param name="PaintedPlants">Plants Unity's detail map places across the terrain.</param>
/// <param name="FittedPlants">Plants the fitted densities place across the terrain.</param>
/// <param name="RelativeError">
/// Root mean square difference between painted and fitted density per block of <see cref="UnityDetailConversion.BlockSizeMeters"/>,
/// as a fraction of the painted root mean square: 0 when layers explain where plants were painted, 1 when the fit
/// explains none of it.
/// </param>
internal sealed record UnityDetailFit(
	float[] Densities,
	double PaintedPlants,
	double FittedPlants,
	float RelativeError);

/// <summary>
/// Turns Unity's painted detail maps into densities per terrain layer. WolfEngine grows detail from layers rather than
/// storing a map per plant type, so each prototype's density is fitted as a weighted sum of the layer weights:
/// <c>density(block) ≈ Σ weight(layer, block) × density(layer)</c>, by non-negative least squares over blocks of detail
/// cells. Unity's cells are a few centimetres across and hold a plant or none, so the fit runs on blocks large enough to
/// hold a density.
/// Where the painting followed the layers the fit reproduces it; patches painted independently of them are lost, which
/// <see cref="UnityDetailFit.RelativeError"/> measures.
/// </summary>
internal static class UnityDetailConversion
{
	private const int SolverIterations = 400;

	/// <summary>Width of the square blocks densities are measured over, in metres.</summary>
	public const float BlockSizeMeters = 2.0f;

	/// <param name="alphamaps">One plane per layer of <paramref name="alphamapResolution"/> squared bytes, rows along Z.</param>
	/// <param name="details">One prototype's plane of <paramref name="detailResolution"/> squared values, rows along Z.</param>
	/// <param name="densityPerValue">Plants per square metre one unit of a detail map value stands for.</param>
	public static UnityDetailFit Fit(
		ReadOnlySpan<byte> alphamaps,
		int alphamapResolution,
		int layerCount,
		ReadOnlySpan<ushort> details,
		int detailResolution,
		float densityPerValue,
		float terrainArea)
	{
		if (alphamapResolution <= 0 || detailResolution <= 0 || layerCount <= 0)
		{
			return new UnityDetailFit(new float[Math.Max(layerCount, 0)], 0.0, 0.0, 0.0f);
		}

		var identity = Enumerable.Range(0, layerCount).ToArray();
		var blocks = MeasureBlocks(alphamaps, alphamapResolution, layerCount, identity, layerCount, detailResolution, terrainArea);
		var accumulator = new UnityDetailFitAccumulator(layerCount);
		accumulator.Add(blocks, details, densityPerValue);

		return accumulator.Solve();
	}

	/// <summary>
	/// Averages a terrain's layer weights over the fitting blocks of its detail grid. The result is the same for every
	/// detail prototype of the terrain, so it is measured once and passed to <see cref="UnityDetailFitAccumulator.Add"/>
	/// per prototype.
	/// </summary>
	/// <param name="alphamaps">One plane per terrain layer of <paramref name="alphamapResolution"/> squared bytes, rows along Z.</param>
	/// <param name="terrainLayerCount">Layers the alphamaps hold.</param>
	/// <param name="layerRemap">
	/// For each terrain layer, the layer it counts towards among <paramref name="layerCount"/>, so terrains with different
	/// layer lists fit one shared set of densities.
	/// </param>
	/// <param name="layerCount">Layers the fit solves for.</param>
	public static UnityDetailBlocks MeasureBlocks(
		ReadOnlySpan<byte> alphamaps,
		int alphamapResolution,
		int terrainLayerCount,
		ReadOnlySpan<int> layerRemap,
		int layerCount,
		int detailResolution,
		float terrainArea)
	{
		var planeSize = alphamapResolution * alphamapResolution;
		if (alphamaps.Length < planeSize * terrainLayerCount)
		{
			throw new ArgumentException("The alphamaps are smaller than their resolution says.");
		}

		if (layerRemap.Length < terrainLayerCount)
		{
			throw new ArgumentException("The layer remap needs an entry per terrain layer.");
		}

		var cellSize = MathF.Sqrt(MathF.Max(terrainArea, 0.0f)) / detailResolution;
		var blockCells = Math.Clamp((int)MathF.Round(BlockSizeMeters / MathF.Max(cellSize, 1e-6f)), 1, detailResolution);
		var blocksPerSide = (detailResolution + blockCells - 1) / blockCells;
		var blockCount = blocksPerSide * blocksPerSide;
		var blockWeights = new double[blockCount * layerCount];
		var blockCellCounts = new int[blockCount];
		var weights = new double[terrainLayerCount];
		for (var z = 0; z < detailResolution; z++)
		{
			for (var x = 0; x < detailResolution; x++)
			{
				var block = ((z / blockCells) * blocksPerSide) + (x / blockCells);
				SampleWeights(alphamaps, alphamapResolution, terrainLayerCount, (x + 0.5) / detailResolution, (z + 0.5) / detailResolution, weights);
				blockCellCounts[block]++;
				for (var i = 0; i < terrainLayerCount; i++)
				{
					blockWeights[(block * layerCount) + layerRemap[i]] += weights[i];
				}
			}
		}

		return new UnityDetailBlocks(
			detailResolution,
			blockCells,
			blocksPerSide,
			layerCount,
			blockWeights,
			blockCellCounts,
			terrainArea / ((double)detailResolution * detailResolution));
	}

	/// <summary>
	/// Layer weights at a normalised terrain position, bilinearly from the alphamaps and normalised to sum to one.
	/// </summary>
	private static void SampleWeights(
		ReadOnlySpan<byte> alphamaps,
		int resolution,
		int layerCount,
		double u,
		double v,
		double[] weights)
	{
		var planeSize = resolution * resolution;
		var sampleX = Math.Clamp((u * resolution) - 0.5, 0.0, resolution - 1);
		var sampleZ = Math.Clamp((v * resolution) - 0.5, 0.0, resolution - 1);
		var x0 = (int)sampleX;
		var z0 = (int)sampleZ;
		var x1 = Math.Min(x0 + 1, resolution - 1);
		var z1 = Math.Min(z0 + 1, resolution - 1);
		var tx = sampleX - x0;
		var tz = sampleZ - z0;
		var sum = 0.0;
		for (var layer = 0; layer < layerCount; layer++)
		{
			var plane = layer * planeSize;
			var a = alphamaps[plane + (z0 * resolution) + x0];
			var b = alphamaps[plane + (z0 * resolution) + x1];
			var c = alphamaps[plane + (z1 * resolution) + x0];
			var d = alphamaps[plane + (z1 * resolution) + x1];
			var top = a + ((b - a) * tx);
			var bottom = c + ((d - c) * tx);
			weights[layer] = top + ((bottom - top) * tz);
			sum += weights[layer];
		}

		for (var layer = 0; layer < layerCount; layer++)
		{
			weights[layer] = sum > 0.0 ? weights[layer] / sum : 0.0;
		}
	}

	/// <summary>
	/// Minimises xᵀGx - 2mᵀx subject to x ≥ 0 by cyclic coordinate descent, which converges for the positive
	/// semi-definite gram matrices layer weights give. A layer no cell paints has a zero diagonal and stays zero.
	/// </summary>
	internal static double[] SolveNonNegative(double[,] gram, double[] moment, int count)
	{
		var solution = new double[count];
		for (var iteration = 0; iteration < SolverIterations; iteration++)
		{
			var largestChange = 0.0;
			for (var i = 0; i < count; i++)
			{
				if (gram[i, i] <= 1e-12)
				{
					continue;
				}

				var gradient = moment[i];
				for (var j = 0; j < count; j++)
				{
					if (j != i)
					{
						gradient -= gram[i, j] * solution[j];
					}
				}

				var updated = Math.Max(0.0, gradient / gram[i, i]);
				largestChange = Math.Max(largestChange, Math.Abs(updated - solution[i]));
				solution[i] = updated;
			}

			if (largestChange < 1e-7)
			{
				break;
			}
		}

		return solution;
	}
}

/// <summary>A terrain's layer weights summed over the fitting blocks of its detail grid; see <see cref="UnityDetailConversion.MeasureBlocks"/>.</summary>
internal sealed class UnityDetailBlocks
{
	internal UnityDetailBlocks(
		int detailResolution,
		int blockCells,
		int blocksPerSide,
		int layerCount,
		double[] weightSums,
		int[] cellCounts,
		double cellArea)
	{
		DetailResolution = detailResolution;
		BlockCells = blockCells;
		BlocksPerSide = blocksPerSide;
		LayerCount = layerCount;
		WeightSums = weightSums;
		CellCounts = cellCounts;
		CellArea = cellArea;
	}

	public int DetailResolution { get; }

	/// <summary>Detail cells along each side of a block.</summary>
	public int BlockCells { get; }

	public int BlocksPerSide { get; }

	public int LayerCount { get; }

	/// <summary>Per block and layer, the layer's weight summed over the block's cells.</summary>
	internal double[] WeightSums { get; }

	internal int[] CellCounts { get; }

	/// <summary>The area of one detail cell, in square metres.</summary>
	public double CellArea { get; }
}

/// <summary>
/// Fits one detail prototype's density per layer over the blocks of one or more terrains, so terrains imported as tiles
/// of one terrain share one set of densities. See <see cref="UnityDetailConversion"/>.
/// </summary>
internal sealed class UnityDetailFitAccumulator
{
	private readonly int _layerCount;
	private readonly double[,] _gram;
	private readonly double[] _moment;
	private readonly double[] _layerArea;
	private double _paintedSquares;
	private double _paintedPlants;

	public UnityDetailFitAccumulator(int layerCount)
	{
		_layerCount = Math.Max(layerCount, 0);
		_gram = new double[_layerCount, _layerCount];
		_moment = new double[_layerCount];
		_layerArea = new double[_layerCount];
	}

	/// <summary>Adds one terrain's painted density for the prototype.</summary>
	/// <param name="details">The prototype's plane of detail resolution squared values, rows along Z.</param>
	/// <param name="densityPerValue">Plants per square metre one unit of a detail map value stands for.</param>
	public void Add(UnityDetailBlocks blocks, ReadOnlySpan<ushort> details, float densityPerValue)
	{
		ArgumentNullException.ThrowIfNull(blocks);

		if (blocks.LayerCount != _layerCount)
		{
			throw new ArgumentException($"The blocks hold {blocks.LayerCount} layers; this fit is over {_layerCount}.");
		}

		var resolution = blocks.DetailResolution;
		if (details.Length < resolution * resolution)
		{
			throw new ArgumentException("The detail map is smaller than its resolution says.");
		}

		var blockCount = blocks.BlocksPerSide * blocks.BlocksPerSide;
		var blockDensities = new double[blockCount];
		for (var z = 0; z < resolution; z++)
		{
			var blockRow = (z / blocks.BlockCells) * blocks.BlocksPerSide;
			for (var x = 0; x < resolution; x++)
			{
				var density = details[(z * resolution) + x] * (double)densityPerValue;
				blockDensities[blockRow + (x / blocks.BlockCells)] += density;
				_paintedPlants += density * blocks.CellArea;
			}
		}

		// Normal equations over blocks: gram = Σ w wᵀ and moment = Σ w d, with w a block's mean weights and d its density.
		var weights = new double[_layerCount];
		for (var block = 0; block < blockCount; block++)
		{
			var cells = blocks.CellCounts[block];
			if (cells == 0)
			{
				continue;
			}

			var density = blockDensities[block] / cells;
			_paintedSquares += density * density;
			for (var i = 0; i < _layerCount; i++)
			{
				var weightSum = blocks.WeightSums[(block * _layerCount) + i];
				weights[i] = weightSum / cells;

				// The block's summed weights times the cell area is its mean weight times its area.
				_layerArea[i] += weightSum * blocks.CellArea;
			}

			for (var i = 0; i < _layerCount; i++)
			{
				if (weights[i] == 0.0)
				{
					continue;
				}

				_moment[i] += weights[i] * density;
				for (var j = 0; j < _layerCount; j++)
				{
					_gram[i, j] += weights[i] * weights[j];
				}
			}
		}
	}

	public UnityDetailFit Solve()
	{
		var solution = UnityDetailConversion.SolveNonNegative(_gram, _moment, _layerCount);

		// The residual follows from the normal equations: Σ (d - wᵀx)² = Σ d² - 2 xᵀm + xᵀGx.
		var residual = _paintedSquares;
		var fittedPlants = 0.0;
		for (var i = 0; i < _layerCount; i++)
		{
			residual -= 2.0 * solution[i] * _moment[i];
			fittedPlants += solution[i] * _layerArea[i];
			for (var j = 0; j < _layerCount; j++)
			{
				residual += solution[i] * _gram[i, j] * solution[j];
			}
		}

		var relativeError = _paintedSquares > 0.0
			? (float)Math.Sqrt(Math.Max(residual, 0.0) / _paintedSquares)
			: 0.0f;

		return new UnityDetailFit(
			solution.Select(value => (float)value).ToArray(),
			_paintedPlants,
			fittedPlants,
			relativeError);
	}
}
