using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace WolfEngine.Rendering;

/// <summary>
/// How one detail type grows on one terrain layer, as detail generation reads it, indexed by layer and then type.
/// A density of zero means the layer does not grow the type. Mirrors <c>GpuDetailEntry</c> in
/// foliage_detail_generate.compute.slang.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuDetailEntry
{
	/// <summary>x: density per square metre, y: min height scale, z: max height scale, w: align to normal.</summary>
	public Vector4 DensityScale;

	/// <summary>x: min width ratio, y: max width ratio, z: clump size in metres (zero for none), w: clump strength.</summary>
	public Vector4 WidthClump;

	/// <summary>x: steepest slope in degrees, y: lowest height, z: highest height, w: packed patch settings as an exact integer float.</summary>
	public Vector4 Limits;
}

/// <summary>
/// One detail type of a terrain: the foliage type it draws, and the grid of candidate plants generated around the
/// camera. Candidates sit one per grid cell of <see cref="Spacing"/>, jittered inside it, so the grid holds the
/// densest any layer grows the type. Tiles of <see cref="TerrainDetailRuntime.TileCandidatesPerAxis"/> squared cells
/// are one chunk each, and <see cref="GridDimension"/> squared tiles around the camera cover the type's distance.
/// </summary>
/// <param name="ChunkStart">The type's first chunk in the terrain's chunk buffer; its chunks follow in tile-slot order.</param>
/// <param name="Seed">Decorrelates the type's random values from other types', from its asset id.</param>
internal sealed record TerrainDetailTypeRuntime(
	FoliageTypeRuntime Type,
	int TypeIndex,
	float MaxDensity,
	float Spacing,
	float Distance,
	float FadeDistance,
	int GridDimension,
	int ChunkStart,
	uint Seed)
{
	public int Level { get; init; }
	public int LastLevel { get; init; }

	public float TileSize => Spacing * TerrainDetailRuntime.TileCandidatesPerAxis;

	public int ChunkCount => GridDimension * GridDimension;

	public int CandidateCount => ChunkCount * TerrainDetailRuntime.CandidatesPerTile;
}

/// <summary>
/// What a layer set's biomes grow, independent of the view: every foliage type any layer's biome grows, the entry table
/// generation looks density and growth up in, and each type's highest density. Built by
/// <see cref="TerrainDetailRuntimeCache"/>, which also keeps the <see cref="TerrainDetailRuntime"/> it is generated
/// with at a view's distance scale.
/// </summary>
internal sealed class TerrainDetailContent
{
	public TerrainDetailContent(
		TerrainLayerSet layerSet,
		IReadOnlyList<FoliageTypeRuntime> types,
		IReadOnlyList<Guid> typeIds,
		GpuDetailEntry[] entries,
		int layerCount)
	{
		ArgumentNullException.ThrowIfNull(layerSet);
		ArgumentNullException.ThrowIfNull(types);
		ArgumentNullException.ThrowIfNull(typeIds);
		ArgumentNullException.ThrowIfNull(entries);

		LayerSet = layerSet;
		LayerCount = layerCount;
		Entries = entries;
		Types = types.ToArray();
		TypeIds = typeIds.ToArray();

		MaxDensities = new float[types.Count];
		for (var layer = 0; layer < layerCount; layer++)
		{
			for (var typeIndex = 0; typeIndex < types.Count; typeIndex++)
			{
				MaxDensities[typeIndex] = MathF.Max(MaxDensities[typeIndex], entries[(layer * types.Count) + typeIndex].DensityScale.X);
			}
		}

		// Every grid doubles both spacing and radius, so all levels cost the same before tile rounding.
		for (var typeIndex = 0; typeIndex < types.Count; typeIndex++)
		{
			var distance = types[typeIndex].CullDistance;
			var levels = TerrainDetailRuntime.LevelCount(types[typeIndex].Type);
			var radius = distance / (1 << (levels - 1));
			RequestedCandidateCount += MaxDensities[typeIndex] * 4.0 * radius * radius * levels;
		}
	}

	public TerrainLayerSet LayerSet { get; }

	/// <summary>Layers the entry table covers, which is the layer set's resolved count.</summary>
	public int LayerCount { get; }

	/// <summary>Every foliage type any layer's biome grows, indexed like the entry table's columns.</summary>
	public FoliageTypeRuntime[] Types { get; }

	/// <summary>The types' asset ids, which seed their random values.</summary>
	public Guid[] TypeIds { get; }

	/// <summary><see cref="LayerCount"/> rows of one entry per type.</summary>
	public GpuDetailEntry[] Entries { get; }

	/// <summary>Per type, the highest density any layer grows it at.</summary>
	public float[] MaxDensities { get; }

	/// <summary>About how many candidates generating every type out to its full distance takes, per frame.</summary>
	public double RequestedCandidateCount { get; }

	/// <summary>
	/// Runtimes built from this content, by the distance scale they were built at. Views drawing different sets of
	/// terrains can need different scales, so a few are kept rather than one rebuilt every time the view changes.
	/// </summary>
	internal Dictionary<float, TerrainDetailRuntime> RuntimesByDistanceScale { get; } = new();
}

/// <summary>
/// A terrain's detail foliage, resolved for generation: its <see cref="TerrainDetailContent"/>, and for each type the
/// grid of candidates generated around the camera at the view's distance scale. Nothing is stored per plant; the GPU
/// regenerates plants near the camera every frame into chunks in the same packed form as placed foliage, which the
/// foliage cull then draws. Immutable once built; <see cref="TerrainDetailRuntimeCache"/> builds a new one when the layer
/// set, a biome or a type changes, or the view's distance scale does. See docs/foliage.md.
/// </summary>
internal sealed class TerrainDetailRuntime : IFoliageCullSource
{
	/// <summary>Candidate cells along each side of a tile.</summary>
	public const int TileCandidatesPerAxis = 8;

	/// <summary>Candidates per tile: one per thread of a generation and a cull thread group.</summary>
	public const int CandidatesPerTile = TileCandidatesPerAxis * TileCandidatesPerAxis;

	/// <summary>
	/// Most candidates a view generates per frame, across every terrain it draws and their types. Past it, every type's
	/// distance on every terrain shrinks by the same factor (<see cref="GetViewDistanceScale"/>).
	/// </summary>
	public const int MaxCandidateCount = 1 << 20;

	/// <summary>Highest density, in plants per square metre, an entry is generated at.</summary>
	public const float MaxDensity = 64.0f;

	internal static int LevelCount(FoliageType type) => Math.Clamp(type.DetailDensityLevels, 1, 6);

	/// <param name="distanceScale">What every type's distance is multiplied by, from <see cref="GetViewDistanceScale"/>.</param>
	public TerrainDetailRuntime(TerrainDetailContent content, float distanceScale)
	{
		ArgumentNullException.ThrowIfNull(content);

		Content = content;
		DistanceScale = float.IsFinite(distanceScale) ? Math.Clamp(distanceScale, 0.0f, 1.0f) : 1.0f;
		var types = content.Types;
		var maxDensities = content.MaxDensities;
		var detailTypes = new List<TerrainDetailTypeRuntime>();
		var chunkStart = 0;
		for (var typeIndex = 0; typeIndex < types.Length; typeIndex++)
		{
			var type = types[typeIndex];
			var maxDensity = maxDensities[typeIndex];
			var distance = type.CullDistance * DistanceScale;
			if (maxDensity <= 0.0f || distance <= 0.0f)
			{
				continue;
			}

			var lastLevel = LevelCount(type.Type) - 1;
			var seed = CreateSeed(content.TypeIds[typeIndex]);
			var baseSpacing = 1.0f / MathF.Sqrt(maxDensity);
			var fadeDistance = Math.Clamp(type.Type.DetailFadeDistance, 0.0f, distance);
			for (var level = 0; level <= lastLevel; level++)
			{
				var divisor = 1 << (lastLevel - level);
				var spacing = baseSpacing * (1 << level);
				var radius = distance / divisor;
				var dimension = GetGridDimension(radius, spacing * TileCandidatesPerAxis);
				var grid = new TerrainDetailTypeRuntime(type, typeIndex, maxDensity, spacing, radius,
					fadeDistance / divisor, dimension, chunkStart, seed)
				{
					Level = level,
					LastLevel = lastLevel
				};
				detailTypes.Add(grid);
				chunkStart += grid.ChunkCount;
			}
		}

		DetailTypes = detailTypes.ToArray();
		ChunkCount = chunkStart;
		CandidateCount = chunkStart * CandidatesPerTile;

		TypeCandidateCounts = new int[types.Length];
		foreach (var detailType in DetailTypes)
		{
			TypeCandidateCounts[detailType.TypeIndex] += detailType.CandidateCount;
			RendererInstanceCount += detailType.CandidateCount * detailType.Type.Renderers.Count;
		}
	}

	public TerrainDetailContent Content { get; }

	public TerrainLayerSet LayerSet => Content.LayerSet;

	/// <summary>Layers the entry table covers, which is the layer set's resolved count.</summary>
	public int LayerCount => Content.LayerCount;

	/// <summary>Every foliage type any layer's biome grows, indexed like the entry table's columns.</summary>
	public FoliageTypeRuntime[] Types => Content.Types;

	/// <summary>One candidate grid per active type and density level.</summary>
	public TerrainDetailTypeRuntime[] DetailTypes { get; }

	/// <summary><see cref="LayerCount"/> rows of one entry per type.</summary>
	public GpuDetailEntry[] Entries => Content.Entries;

	/// <summary>
	/// What every type's distance was multiplied by to keep the view within <see cref="MaxCandidateCount"/>; 1 when it
	/// fits.
	/// </summary>
	public float DistanceScale { get; }

	public int ChunkCount { get; }

	public int CandidateCount { get; }

	/// <summary>Per type, how many candidates its grid holds: the most of it that can be visible at once.</summary>
	public int[] TypeCandidateCounts { get; }

	/// <summary>Every candidate's renderers added up: what drawing all of them at once would expand into.</summary>
	public int RendererInstanceCount { get; }

	IReadOnlyList<FoliageTypeRuntime?> IFoliageCullSource.Types => Types;

	int IFoliageCullSource.SlotCount => CandidateCount;

	int IFoliageCullSource.GetTypeSlotCount(int typeIndex) => TypeCandidateCounts[typeIndex];

	/// <summary>
	/// The factor every detail type's distance is multiplied by so that a view generating <paramref name="requestedCandidates"/>
	/// at full distance, summed over every terrain it draws, stays within <see cref="MaxCandidateCount"/>. Candidates grow
	/// with the square of the distance, so one factor on every distance brings the total under the limit.
	/// </summary>
	public static float GetViewDistanceScale(double requestedCandidates)
	{
		if (requestedCandidates <= MaxCandidateCount ||
		    double.IsFinite(requestedCandidates) == false)
		{
			return 1.0f;
		}

		return (float)Math.Sqrt(MaxCandidateCount / requestedCandidates);
	}

	/// <summary>
	/// Tiles along each side of the window around the camera. The window has to reach the distance from wherever the camera
	/// sits inside its tile, so it is the camera's tile and enough whole tiles on each side to reach the distance from
	/// either edge of it.
	/// </summary>
	public static int GetGridDimension(float distance, float tileSize)
	{
		var tilesPerSide = (int)MathF.Ceiling(distance / tileSize);

		return (2 * tilesPerSide) + 1;
	}

	/// <summary>
	/// The tile, in tile coordinates of the type's grid, that the window of tiles around the camera starts at. Tile
	/// <c>(x, z)</c> covers terrain-local X and Z from <c>x * TileSize</c> to <c>(x + 1) * TileSize</c>.
	/// </summary>
	public static (int X, int Z) GetWindowOrigin(TerrainDetailTypeRuntime type, Vector3 localCamera)
	{
		var tileSize = type.TileSize;
		var half = type.GridDimension / 2;

		return (
			(int)MathF.Floor(localCamera.X / tileSize) - half,
			(int)MathF.Floor(localCamera.Z / tileSize) - half);
	}

	/// <summary>
	/// Where a tile lives in the type's chunks: tiles map onto slots modulo the grid dimension, so a tile keeps its
	/// chunk, and its plants their level-of-detail state, while the camera moves and it stays in the window.
	/// </summary>
	public static int GetTileSlot(TerrainDetailTypeRuntime type, int tileX, int tileZ)
	{
		var dimension = type.GridDimension;
		var slotX = ((tileX % dimension) + dimension) % dimension;
		var slotZ = ((tileZ % dimension) + dimension) % dimension;

		return (slotZ * dimension) + slotX;
	}

	private static uint CreateSeed(Guid typeId)
	{
		Span<byte> bytes = stackalloc byte[16];
		typeId.TryWriteBytes(bytes);
		var words = MemoryMarshal.Cast<byte, uint>(bytes);

		return words[0] ^ (words[1] * 0x9E3779B9u) ^ (words[2] * 0x85EBCA6Bu) ^ (words[3] * 0xC2B2AE35u);
	}
}

/// <summary>
/// Keeps one <see cref="TerrainDetailContent"/> per layer set, rebuilt when a layer's biome, a biome's entries, a
/// type's settings or a type's prefab change, and the runtime generated from it at the view's distance scale. A view
/// resolves every terrain's content first, adds up what they request, and then gets each runtime at the one distance
/// scale that keeps the view within <see cref="TerrainDetailRuntime.MaxCandidateCount"/>. Main thread only.
/// </summary>
internal sealed class TerrainDetailRuntimeCache
{
	/// <summary>Distance scales a content keeps a runtime for at once; more than a few views with different terrains is rare.</summary>
	private const int MaxRuntimesPerContent = 4;

	private readonly ConditionalWeakTable<TerrainLayerSet, Entry> _entries = new();

	/// <returns>Null when no layer grows detail.</returns>
	public TerrainDetailContent? ResolveContent(TerrainLayerSet layerSet, RenderGraph? renderGraph)
	{
		ArgumentNullException.ThrowIfNull(layerSet);

		if (_entries.TryGetValue(layerSet, out var entry))
		{
			var comparer = new BuildSignatureComparer(entry.Signature);
			WriteSignature(layerSet, ref comparer);
			if (comparer.Matches)
			{
				return entry.Content;
			}
		}

		var recorder = new BuildSignatureRecorder();
		WriteSignature(layerSet, ref recorder);
		var content = Build(layerSet, renderGraph);
		_entries.AddOrUpdate(layerSet, new Entry(content, recorder.ToArray()));

		return content;
	}

	/// <summary>
	/// The runtime generated from <paramref name="content"/> at a distance scale, reused while the scale stays the same,
	/// which it does while the view draws the same terrains.
	/// </summary>
	public static TerrainDetailRuntime GetRuntime(TerrainDetailContent content, float distanceScale)
	{
		ArgumentNullException.ThrowIfNull(content);

		var runtimes = content.RuntimesByDistanceScale;
		if (runtimes.TryGetValue(distanceScale, out var cached))
		{
			return cached;
		}

		if (runtimes.Count >= MaxRuntimesPerContent)
		{
			runtimes.Clear();
		}

		var runtime = new TerrainDetailRuntime(content, distanceScale);
		runtimes.Add(distanceScale, runtime);

		return runtime;
	}

	private static TerrainDetailContent? Build(TerrainLayerSet layerSet, RenderGraph? renderGraph)
	{
		var layerCount = layerSet.ResolvedLayerCount;
		var typeIndices = new Dictionary<Guid, int>();
		var types = new List<FoliageTypeRuntime>();
		var typeIds = new List<Guid>();
		var layerEntries = new List<(int Layer, int TypeIndex, FoliageBiomeEntry Entry)>();
		for (var layer = 0; layer < layerCount; layer++)
		{
			if (layerSet.Layers[layer].Biome.Asset is not { } biome)
			{
				continue;
			}

			foreach (var entry in biome.Entries)
			{
				if (entry is null || entry.Type.Asset is not { } type || float.IsFinite(entry.Density) == false || entry.Density <= 0.0f)
				{
					continue;
				}

				if (typeIndices.TryGetValue(entry.Type.NodeId, out var typeIndex) == false)
				{
					if (FoliageTypeRuntime.TryCreate(type, renderGraph) is not { } typeRuntime)
					{
						continue;
					}

					typeIndex = types.Count;
					types.Add(typeRuntime);
					typeIds.Add(entry.Type.NodeId);
					typeIndices.Add(entry.Type.NodeId, typeIndex);
				}

				layerEntries.Add((layer, typeIndex, entry));
			}
		}

		if (types.Count == 0)
		{
			return null;
		}

		var entries = new GpuDetailEntry[layerCount * types.Count];
		foreach (var (layer, typeIndex, entry) in layerEntries)
		{
			// A biome naming a type twice grows both, so their densities add; the rest of the first entry is kept.
			ref var target = ref entries[(layer * types.Count) + typeIndex];
			var density = Math.Clamp(target.DensityScale.X + entry.Density, 0.0f, TerrainDetailRuntime.MaxDensity);
			if (target.DensityScale.X > 0.0f)
			{
				target.DensityScale.X = density;
				continue;
			}

			var minHeightScale = MathF.Max(0.0f, entry.MinHeightScale);
			var minWidthRatio = MathF.Max(0.0f, entry.MinWidthRatio);
			target = new GpuDetailEntry
			{
				DensityScale = new Vector4(
					density,
					minHeightScale,
					MathF.Max(minHeightScale, entry.MaxHeightScale),
					Math.Clamp(entry.AlignToNormal, 0.0f, 1.0f)),
				WidthClump = new Vector4(
					minWidthRatio,
					MathF.Max(minWidthRatio, entry.MaxWidthRatio),
					MathF.Max(0.0f, entry.ClumpSizeMeters),
					Math.Clamp(entry.ClumpStrength, 0.0f, 1.0f)),
				Limits = new Vector4(
					Math.Clamp(entry.MaxSlopeDegrees, 0.0f, 90.0f),
					ToFiniteLimit(entry.MinHeight, float.MinValue),
					ToFiniteLimit(entry.MaxHeight, float.MaxValue),
					PackPatch(entry))
			};
		}

		return new TerrainDetailContent(layerSet, types, typeIds, entries, layerCount);
	}

	// Keep the GPU entry stride unchanged. Zero selects legacy noise. Bytes from low to high:
	// inverse CDF threshold, feather, seed. Full coverage skips noise, zero coverage suppresses patches.
	internal static float PackPatch(FoliageBiomeEntry entry)
	{
		if (!(entry.PatchCoverage >= 0)) return 0;
		if (entry.PatchCoverage >= 1) return -1;
		if (entry.PatchCoverage == 0) return -2;

		// Lower-tail quantiles sampled from DetailClumpNoise (65/35 smooth value noise).
		// The upper tail is symmetric. Interpolate once at biome build time.
		ReadOnlySpan<float> area = [0, .001f, .005f, .01f, .025f, .05f, .1f, .15f, .2f, .25f, .3f, .35f, .4f, .45f, .5f];
		ReadOnlySpan<float> level = [0, .087f, .131f, .156f, .199f, .240f, .291f, .328f, .358f, .386f, .411f, .434f, .456f, .478f, .5f];
		float p = MathF.Min(entry.PatchCoverage, 1 - entry.PatchCoverage);
		int i = 1;
		while (area[i] < p) i++;
		float t = (p - area[i - 1]) / (area[i] - area[i - 1]);
		float threshold = float.Lerp(level[i - 1], level[i], t);
		if (entry.PatchCoverage < .5f) threshold = 1 - threshold;
		int cutoff = Math.Clamp((int)MathF.Round(threshold * 255), 1, 254);
		int feather = (int)MathF.Round(Math.Clamp(ToFiniteLimit(entry.PatchFeather, 0), 0, 1) * 255);
		return cutoff | (feather << 8) | (Math.Clamp(entry.PatchSeed, 0, 255) << 16);
	}

	private static float ToFiniteLimit(float value, float fallback)
	{
		if (float.IsNaN(value)) return fallback;

		return Math.Clamp(value, -1.0e30f, 1.0e30f);
	}

	/// <summary>Everything a rebuild depends on, compared by reference and value.</summary>
	private static void WriteSignature<TSink>(TerrainLayerSet layerSet, ref TSink signature)
		where TSink : struct, IBuildSignatureSink
	{
		signature.AddValue<int>(layerSet.ResolvedLayerCount);
		for (var layer = 0; layer < layerSet.ResolvedLayerCount; layer++)
		{
			var biome = layerSet.Layers[layer].Biome.Asset;
			signature.Add(biome);
			if (biome is null)
			{
				continue;
			}

			signature.AddValue<int>(biome.Entries.Count);
			foreach (var entry in biome.Entries)
			{
				var type = entry?.Type.Asset;
				signature.Add(entry);
				signature.Add(type);
				signature.Add(type?.Prefab.Asset);
				signature.AddValue(type?.CullDistance);
				signature.AddValue(type?.ShadowDistance);
				signature.AddValue(type?.DetailFadeDistance);
				signature.AddValue(type?.DetailDensityLevels);
				signature.AddValue(entry?.Density);
				signature.AddValue(entry?.MinHeightScale);
				signature.AddValue(entry?.MaxHeightScale);
				signature.AddValue(entry?.MinWidthRatio);
				signature.AddValue(entry?.MaxWidthRatio);
				signature.AddValue(entry?.ClumpSizeMeters);
				signature.AddValue(entry?.ClumpStrength);
				signature.AddValue(entry?.PatchCoverage);
				signature.AddValue(entry?.PatchFeather);
				signature.AddValue(entry?.PatchSeed);
				signature.AddValue(entry?.MaxSlopeDegrees);
				signature.AddValue(entry?.MinHeight);
				signature.AddValue(entry?.MaxHeight);
				signature.AddValue(entry?.AlignToNormal);
			}
		}
	}

	private sealed record Entry(TerrainDetailContent? Content, object?[] Signature);
}
