using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// Turns an exported Unity terrain's maps and trees into WolfEngine terrain data. Free of the project and the asset
/// pipeline, so it can be tested on its own.
/// </summary>
/// <remarks>
/// A Unity terrain spans from its position along +X and +Z; a WolfEngine terrain tile is centred on its grid cell. Both
/// store map rows along +Z, heights at vertices and layer weights at texel centres, so the maps carry over row for row.
/// Which terrains become tiles of one terrain, and where its entity goes, is <see cref="UnityTerrainGrouping"/>'s.
/// </remarks>
internal static class UnityTerrainConversion
{
	/// <summary>WolfEngine layer maps hold this many layers per texel.</summary>
	public const int LayersPerTexel = 4;

	/// <summary>
	/// Adds one Unity terrain to a tiled terrain as the tile at <paramref name="coordinate"/>: its heights as they are, and
	/// its layer maps packed by <see cref="PackLayerMaps"/>, top mip only, as tile files store them.
	/// </summary>
	/// <param name="heights">Heightmap values, the terrain's heightmap resolution squared, rows along +Z.</param>
	public static TerrainTile AddTile(
		TerrainAsset terrain,
		TerrainTileCoordinate coordinate,
		ReadOnlySpan<ushort> heights,
		byte[] layerIndices,
		byte[] layerWeights)
	{
		ArgumentNullException.ThrowIfNull(terrain);

		var heightBytes = new byte[heights.Length * 2];
		for (var i = 0; i < heights.Length; i++)
		{
			System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(heightBytes.AsSpan(i * 2, 2), heights[i]);
		}

		var heightmap = new Texture(
			$"{terrain.Name}:height",
			terrain.HeightmapWidth,
			terrain.HeightmapHeight,
			false,
			TextureFormat.R16Unorm,
			[new TextureMipData(terrain.HeightmapWidth, terrain.HeightmapHeight, heightBytes)]);
		var indexMap = new Texture(
			$"{terrain.Name}:layer_indices",
			terrain.LayerMapWidth,
			terrain.LayerMapHeight,
			false,
			TextureFormat.Rgba8Uint,
			[new TextureMipData(terrain.LayerMapWidth, terrain.LayerMapHeight, layerIndices)]);
		var weightMap = new Texture(
			$"{terrain.Name}:layer_weights",
			terrain.LayerMapWidth,
			terrain.LayerMapHeight,
			false,
			TextureFormat.Rgba8Unorm,
			[new TextureMipData(terrain.LayerMapWidth, terrain.LayerMapHeight, layerWeights)]);

		return terrain.AddTile(coordinate, heightmap, indexMap, weightMap);
	}

	/// <summary>
	/// Cuts an exported Unity terrain's holes into a tile. Unity has a hole flag per heightmap cell, as WolfEngine does, so
	/// cell (x, z) carries over as it is; holes at another resolution than the tile's cells, as when a terrain joins a
	/// group with a finer heightmap, take the Unity cell under each tile cell's centre.
	/// </summary>
	/// <param name="holes">One byte per Unity hole cell, 1 for a hole, rows along +Z; null for a terrain without holes.</param>
	/// <returns>How many of the tile's cells are holes.</returns>
	public static int ApplyHoles(TerrainTile tile, byte[]? holes, int holesResolution)
	{
		ArgumentNullException.ThrowIfNull(tile);

		var cellsX = tile.HoleCellsX;
		var cellsY = tile.HoleCellsY;
		var cells = new bool[cellsX * cellsY];
		if (holes is null ||
		    holesResolution < 1)
		{
			tile.SetHoles(cells);
			return 0;
		}

		var source = new bool[holesResolution * holesResolution];
		for (var i = 0; i < source.Length; i++)
		{
			source[i] = holes[i] != 0;
		}

		if (holesResolution != cellsX ||
		    holesResolution != cellsY)
		{
			source = TerrainHoleMask.Resample(source, holesResolution, holesResolution, cellsX, cellsY);
		}

		var count = 0;
		for (var i = 0; i < cells.Length; i++)
		{
			cells[i] = source[i];
			if (cells[i])
			{
				count++;
			}
		}

		tile.SetHoles(cells);

		return count;
	}

	/// <summary>Packs per-layer weight planes into four-layer index and weight texels, Unity layer <c>i</c> as entry <c>i</c>.</summary>
	public static (byte[] Indices, byte[] Weights) PackLayerMaps(
		byte[] alphamaps,
		int resolution,
		int layerCount,
		out float discardedWeight)
	{
		return PackLayerMaps(alphamaps, resolution, layerCount, Enumerable.Range(0, layerCount).ToArray(), out discardedWeight);
	}

	/// <summary>
	/// Packs per-layer weight planes into four-layer index and weight texels. Each texel keeps its
	/// <see cref="LayersPerTexel"/> heaviest Unity layers, with their weights renormalised; Unity layer <c>i</c> becomes
	/// layer set entry <c>layerRemap[i]</c>, stored as that index plus one because stored index zero means the automatic
	/// layer.
	/// </summary>
	/// <param name="layerRemap">Per Unity layer, its entry in the terrain's layer set (see <see cref="UnityTerrainLayerUnion"/>).</param>
	/// <param name="discardedWeight">The mean weight per texel that did not fit, from 0 to 1.</param>
	public static (byte[] Indices, byte[] Weights) PackLayerMaps(
		byte[] alphamaps,
		int resolution,
		int layerCount,
		IReadOnlyList<int> layerRemap,
		out float discardedWeight)
	{
		ArgumentNullException.ThrowIfNull(alphamaps);
		ArgumentNullException.ThrowIfNull(layerRemap);

		if (layerRemap.Count < layerCount)
		{
			throw new ArgumentException("The layer remap needs an entry per Unity layer.", nameof(layerRemap));
		}

		for (var layer = 0; layer < layerCount; layer++)
		{
			if (layerRemap[layer] < 0 || layerRemap[layer] >= TerrainLayerSet.MaxLayerCount - 1)
			{
				throw new InvalidDataException($"Layer set entry {layerRemap[layer]} is beyond the {TerrainLayerSet.MaxLayerCount - 1} layers a WolfEngine terrain holds.");
			}
		}

		var planeSize = resolution * resolution;
		var indices = new byte[planeSize * 4];
		var weights = new byte[planeSize * 4];
		Span<int> heaviest = stackalloc int[LayersPerTexel];
		var discardedTotal = 0L;
		var weightTotal = 0L;
		for (var pixel = 0; pixel < planeSize; pixel++)
		{
			heaviest.Fill(-1);
			var pixelTotal = 0;
			for (var layer = 0; layer < layerCount; layer++)
			{
				var weight = alphamaps[(layer * planeSize) + pixel];
				pixelTotal += weight;
				InsertHeaviest(heaviest, alphamaps, planeSize, pixel, layer, weight);
			}

			var offset = pixel * 4;
			var kept = 0;
			for (var slot = 0; slot < LayersPerTexel; slot++)
			{
				var layer = heaviest[slot];
				if (layer < 0)
				{
					continue;
				}

				var weight = alphamaps[(layer * planeSize) + pixel];
				indices[offset + slot] = (byte)(layerRemap[layer] + 1);
				weights[offset + slot] = weight;
				kept += weight;
			}

			discardedTotal += pixelTotal - kept;
			weightTotal += pixelTotal;
			TerrainLayerMapUtility.NormalizePixel(indices, weights, pixel);
		}

		discardedWeight = weightTotal > 0 ? discardedTotal / (float)weightTotal : 0.0f;

		return (indices, weights);
	}

	/// <summary>
	/// Resamples per-layer weight planes to another resolution, bilinearly between texel centres, so a terrain with a
	/// smaller alphamap than its group's can join it. Each plane is resampled on its own; packing renormalises the texel.
	/// </summary>
	public static byte[] ResampleAlphamaps(byte[] alphamaps, int sourceResolution, int layerCount, int targetResolution)
	{
		ArgumentNullException.ThrowIfNull(alphamaps);

		if (sourceResolution == targetResolution)
		{
			return alphamaps;
		}

		var sourcePlane = sourceResolution * sourceResolution;
		var targetPlane = targetResolution * targetResolution;
		var output = new byte[targetPlane * layerCount];
		var scale = sourceResolution / (double)targetResolution;
		for (var z = 0; z < targetResolution; z++)
		{
			var sampleZ = Math.Clamp(((z + 0.5) * scale) - 0.5, 0.0, sourceResolution - 1);
			var z0 = (int)sampleZ;
			var z1 = Math.Min(z0 + 1, sourceResolution - 1);
			var tz = sampleZ - z0;
			for (var x = 0; x < targetResolution; x++)
			{
				var sampleX = Math.Clamp(((x + 0.5) * scale) - 0.5, 0.0, sourceResolution - 1);
				var x0 = (int)sampleX;
				var x1 = Math.Min(x0 + 1, sourceResolution - 1);
				var tx = sampleX - x0;
				for (var layer = 0; layer < layerCount; layer++)
				{
					var plane = layer * sourcePlane;
					var a = alphamaps[plane + (z0 * sourceResolution) + x0];
					var b = alphamaps[plane + (z0 * sourceResolution) + x1];
					var c = alphamaps[plane + (z1 * sourceResolution) + x0];
					var d = alphamaps[plane + (z1 * sourceResolution) + x1];
					var top = a + ((b - a) * tx);
					var bottom = c + ((d - c) * tx);
					var value = top + ((bottom - top) * tz);
					output[(layer * targetPlane) + (z * targetResolution) + x] = (byte)Math.Clamp((int)Math.Round(value), 0, 255);
				}
			}
		}

		return output;
	}

	/// <summary>Keeps the slots sorted heaviest first, so a lighter layer never displaces a heavier one.</summary>
	private static void InsertHeaviest(Span<int> heaviest, byte[] alphamaps, int planeSize, int pixel, int layer, byte weight)
	{
		if (weight == 0) return;

		for (var slot = 0; slot < heaviest.Length; slot++)
		{
			var current = heaviest[slot];
			if (current >= 0 && alphamaps[(current * planeSize) + pixel] >= weight)
			{
				continue;
			}

			for (var move = heaviest.Length - 1; move > slot; move--)
			{
				heaviest[move] = heaviest[move - 1];
			}

			heaviest[slot] = layer;
			return;
		}
	}

	/// <summary>A Unity terrain tree as a placed foliage instance in the terrain entity's local space.</summary>
	public static FoliageInstance CreateTreeInstance(UnityTreeExport tree, Vector3 terrainSize, int typeIndex)
	{
		var normalized = UnitySpace.ToVector3(tree.Position);
		var position = new Vector3(
			(normalized.X - 0.5f) * terrainSize.X,
			normalized.Y * terrainSize.Y,
			(normalized.Z - 0.5f) * terrainSize.Z);

		return new FoliageInstance(
			position,
			UnitySpace.ToTreeRotation(tree.Rotation),
			tree.HeightScale,
			typeIndex,
			tree.WidthScale);
	}
}

/// <summary>
/// The layers of several Unity terrains as one layer set. Unity gives each terrain its own layer list, in its own order;
/// a tiled terrain has one. The same Unity terrain layer asset becomes one entry, in the order layers first appear.
/// </summary>
internal sealed class UnityTerrainLayerUnion
{
	private readonly Dictionary<UnityTerrainExport, int[]> _remaps = new(ReferenceEqualityComparer.Instance);

	private UnityTerrainLayerUnion(IReadOnlyList<UnityTerrainLayerExport> layers)
	{
		Layers = layers;
	}

	/// <summary>The distinct layers, each as the first terrain that has it exported it.</summary>
	public IReadOnlyList<UnityTerrainLayerExport> Layers { get; }

	/// <summary>For each of the terrain's own layers, its entry in <see cref="Layers"/>.</summary>
	public IReadOnlyList<int> GetRemap(UnityTerrainExport terrain)
	{
		return _remaps[terrain];
	}

	public static UnityTerrainLayerUnion Create(IEnumerable<UnityTerrainExport> terrains)
	{
		ArgumentNullException.ThrowIfNull(terrains);

		var layers = new List<UnityTerrainLayerExport>();
		var entries = new Dictionary<string, int>(StringComparer.Ordinal);
		var remaps = new List<(UnityTerrainExport Terrain, int[] Remap)>();
		foreach (var terrain in terrains)
		{
			var remap = new int[terrain.Layers.Count];
			for (var i = 0; i < terrain.Layers.Count; i++)
			{
				var layer = terrain.Layers[i];
				var key = GetKey(layer);
				if (entries.TryGetValue(key, out var entry) == false)
				{
					entry = layers.Count;
					entries.Add(key, entry);
					layers.Add(layer);
				}

				remap[i] = entry;
			}

			remaps.Add((terrain, remap));
		}

		if (layers.Count > TerrainLayerSet.MaxLayerCount - 1)
		{
			throw new InvalidDataException($"The terrains have {layers.Count} distinct layers; a WolfEngine terrain holds at most {TerrainLayerSet.MaxLayerCount - 1}.");
		}

		var union = new UnityTerrainLayerUnion(layers);
		foreach (var (terrain, remap) in remaps)
		{
			union._remaps[terrain] = remap;
		}

		return union;
	}

	/// <summary>
	/// The Unity terrain layer asset identifies a layer. Exports without it fall back to the name and diffuse texture, and
	/// every empty slot shares one entry.
	/// </summary>
	private static string GetKey(UnityTerrainLayerExport layer)
	{
		if (layer.Missing) return "\0missing";
		if (string.IsNullOrEmpty(layer.Asset) == false) return layer.Asset;

		return $"{layer.Name}\n{layer.DiffuseTexture}";
	}
}
