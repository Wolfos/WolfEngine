using System.Numerics;
using WolfEngine.Rendering;
using WolfEngine.Mathematics;

namespace WolfEngine;

/// <summary>
/// What a terrain's chunks draw with: its tiles' textures, its tile layout and its layer set. Every chunk record of a
/// terrain shares one surface; a change to any tile's textures gives the terrain a new <see cref="TileSet"/>.
/// </summary>
internal readonly struct TerrainDrawSurface
{
	public TerrainDrawSurface(
		TerrainDrawTileSet tileSet,
		float heightScale,
		int layerCount,
		float heightBlendSharpness,
		float autoMaterialBlendDegrees,
		IReadOnlyList<TerrainResolvedLayer> layers)
	{
		TileSet = tileSet ?? throw new ArgumentNullException(nameof(tileSet));
		HeightScale = heightScale;
		LayerCount = layerCount;
		HeightBlendSharpness = heightBlendSharpness;
		AutoMaterialBlendDegrees = autoMaterialBlendDegrees;
		Layers = layers ?? throw new ArgumentNullException(nameof(layers));
	}

	/// <summary>
	/// A surface of one tile at <see cref="TerrainTileCoordinate.Origin"/>, sized by its heightmap and layer maps, for a
	/// terrain drawn without a <see cref="TerrainRuntimeData"/>.
	/// </summary>
	public static TerrainDrawSurface ForSingleTile(
		Texture? heightmap,
		Texture? layerIndexMap,
		Texture? layerWeightMap,
		float heightScale,
		int layerCount,
		float heightBlendSharpness,
		float autoMaterialBlendDegrees,
		IReadOnlyList<TerrainResolvedLayer> layers,
		Vector2? tileSizeMeters = null)
	{
		var layout = new TerrainTileLayout(
			tileSizeMeters ?? Vector2.One,
			heightmap?.Width ?? 2,
			heightmap?.Height ?? 2,
			layerIndexMap?.Width ?? 1,
			layerIndexMap?.Height ?? 1);
		var tileSet = new TerrainDrawTileSet(
			layout,
			[new TerrainDrawTile(TerrainTileCoordinate.Origin, heightmap, layerIndexMap, layerWeightMap)]);

		return new TerrainDrawSurface(tileSet, heightScale, layerCount, heightBlendSharpness, autoMaterialBlendDegrees, layers);
	}

	public TerrainDrawTileSet TileSet { get; }
	public float HeightScale { get; }
	public int LayerCount { get; }
	public float HeightBlendSharpness { get; }
	public float AutoMaterialBlendDegrees { get; }
	public IReadOnlyList<TerrainResolvedLayer> Layers { get; }
}

/// <summary>
/// The tiles a terrain draws, with the textures each samples, as of one frame. Immutable: a terrain whose tile textures
/// change makes a new set, so a renderer can tell a set changed by reference alone. The renderer turns a set into the
/// terrain's GPU indirection table, which maps a tile coordinate to its textures; see docs/terrain.md.
/// </summary>
internal sealed class TerrainDrawTileSet
{
	private readonly Dictionary<TerrainTileCoordinate, int> _indexByCoordinate;

	public TerrainDrawTileSet(TerrainTileLayout layout, IReadOnlyList<TerrainDrawTile> tiles)
	{
		ArgumentNullException.ThrowIfNull(tiles);

		Layout = layout;
		Tiles = tiles.ToArray();
		_indexByCoordinate = new Dictionary<TerrainTileCoordinate, int>(Tiles.Count);
		var minX = int.MaxValue;
		var minY = int.MaxValue;
		var maxX = int.MinValue;
		var maxY = int.MinValue;
		for (var i = 0; i < Tiles.Count; i++)
		{
			var coordinate = Tiles[i].Coordinate;
			_indexByCoordinate[coordinate] = i;
			minX = Math.Min(minX, coordinate.X);
			minY = Math.Min(minY, coordinate.Y);
			maxX = Math.Max(maxX, coordinate.X);
			maxY = Math.Max(maxY, coordinate.Y);
		}

		GridMin = Tiles.Count == 0 ? default : new TerrainTileCoordinate(minX, minY);
		GridWidth = Tiles.Count == 0 ? 0 : maxX - minX + 1;
		GridHeight = Tiles.Count == 0 ? 0 : maxY - minY + 1;
	}

	public TerrainTileLayout Layout { get; }

	public IReadOnlyList<TerrainDrawTile> Tiles { get; }

	/// <summary>The smallest tile coordinate; the indirection table starts here.</summary>
	public TerrainTileCoordinate GridMin { get; }

	/// <summary>Columns of the indirection table: the grid's bounding rectangle, missing tiles included.</summary>
	public int GridWidth { get; }

	/// <summary>Rows of the indirection table.</summary>
	public int GridHeight { get; }

	/// <summary>Whether every tile has both layer maps.</summary>
	public bool HasLayerMaps
	{
		get
		{
			for (var i = 0; i < Tiles.Count; i++)
			{
				if (Tiles[i].LayerIndexMap is null ||
				    Tiles[i].LayerWeightMap is null)
				{
					return false;
				}
			}

			return Tiles.Count > 0;
		}
	}

	public bool TryGetTile(TerrainTileCoordinate coordinate, out TerrainDrawTile tile)
	{
		if (_indexByCoordinate.TryGetValue(coordinate, out var index))
		{
			tile = Tiles[index];
			return true;
		}

		tile = default;
		return false;
	}
}

/// <summary>
/// One tile as a terrain draws it: the textures the indirection table points at for it, and the level they hold.
/// <see cref="ResidentMip"/> is the source level the textures' top mip is (0 until tile streaming exists); shaders scale
/// their sample positions by it, so streaming changes what is resident, not the shaders.
/// </summary>
internal readonly struct TerrainDrawTile
{
	public TerrainDrawTile(
		TerrainTileCoordinate coordinate,
		Texture? heightmap,
		Texture? layerIndexMap,
		Texture? layerWeightMap,
		int residentMip = 0,
		Texture? holeMask = null,
		WeakReference<object>? normalMapOwner = null)
	{
		Coordinate = coordinate;
		NormalMapOwner = normalMapOwner;
		HoleMask = holeMask;
		HoleMaskResourceRevision = holeMask?.ResourceRevision ?? 0;
		Heightmap = heightmap;
		HeightmapResourceRevision = heightmap?.ResourceRevision ?? 0;
		LayerIndexMap = layerIndexMap;
		LayerIndexMapResourceRevision = layerIndexMap?.ResourceRevision ?? 0;
		LayerWeightMap = layerWeightMap;
		LayerWeightMapResourceRevision = layerWeightMap?.ResourceRevision ?? 0;
		ResidentMip = Math.Max(residentMip, 0);
	}

	public TerrainTileCoordinate Coordinate { get; }
	public Texture? Heightmap { get; }
	public int HeightmapResourceRevision { get; }

	/// <summary>The layer index map as the GPU samples it, in a float-readable format.</summary>
	public Texture? LayerIndexMap { get; }
	public int LayerIndexMapResourceRevision { get; }
	public Texture? LayerWeightMap { get; }
	public int LayerWeightMapResourceRevision { get; }
	public int ResidentMip { get; }

	/// <summary>The tile's packed hole mask (see <see cref="TerrainHoleMask"/>), or null when it has no holes.</summary>
	public Texture? HoleMask { get; }
	public int HoleMaskResourceRevision { get; }

	/// <summary>
	/// What the renderer keeps the tile's normal map for: the same object for as long as the tile exists, however often its
	/// textures change, so the map is rewritten in place rather than reallocated. Weak, so a tile set something still holds
	/// does not keep the map of a terrain that is gone. Null for a tile with no lasting identity, whose heightmap stands in.
	/// </summary>
	public WeakReference<object>? NormalMapOwner { get; }

	/// <summary>Whether both draw the same textures at the same revisions.</summary>
	public bool HasSameTextures(in TerrainDrawTile other)
	{
		return Coordinate == other.Coordinate &&
		       ReferenceEquals(Heightmap, other.Heightmap) &&
		       HeightmapResourceRevision == other.HeightmapResourceRevision &&
		       ReferenceEquals(LayerIndexMap, other.LayerIndexMap) &&
		       LayerIndexMapResourceRevision == other.LayerIndexMapResourceRevision &&
		       ReferenceEquals(LayerWeightMap, other.LayerWeightMap) &&
		       LayerWeightMapResourceRevision == other.LayerWeightMapResourceRevision &&
		       ReferenceEquals(HoleMask, other.HoleMask) &&
		       HoleMaskResourceRevision == other.HoleMaskResourceRevision &&
		       ResidentMip == other.ResidentMip;
	}
}

internal readonly struct TerrainChunkInstanceData
{
	public TerrainChunkInstanceData(Vector4 chunkOriginSize, Vector4 heightmapUvScaleOffset, bool hasHoles = false)
	{
		ChunkOriginSize = chunkOriginSize;
		HeightmapUvScaleOffset = heightmapUvScaleOffset;
		HasHoles = hasHoles;
	}

	public Vector4 ChunkOriginSize { get; }
	public Vector4 HeightmapUvScaleOffset { get; }

	/// <summary>Whether a hole cuts through the chunk, which draws it in the alpha-test lane; see docs/terrain.md.</summary>
	public bool HasHoles { get; }

	public TerrainChunkInstanceData WithHoles(bool hasHoles)
	{
		return new TerrainChunkInstanceData(ChunkOriginSize, HeightmapUvScaleOffset, hasHoles);
	}
}

internal readonly struct TerrainChunkDrawRecord
{
	public TerrainChunkDrawRecord(
		int chunkIndex,
		Mesh mesh,
		Material material,
		Matrix4x4 worldTransform,
		BoundingSphere localBounds,
		TerrainChunkInstanceData instanceData,
		TerrainDrawSurface surface,
		TerrainRayTracingChunkData rayTracingChunk)
	{
		ChunkIndex = chunkIndex;
		Mesh = mesh;
		Material = material;
		WorldTransform = worldTransform;
		LocalBounds = localBounds;
		InstanceData = instanceData;
		Surface = surface;
		RayTracingChunk = rayTracingChunk;
	}

	public int ChunkIndex { get; }
	public Mesh Mesh { get; }
	public Material Material { get; }
	public Matrix4x4 WorldTransform { get; }
	public BoundingSphere LocalBounds { get; }
	public TerrainChunkInstanceData InstanceData { get; }
	public TerrainDrawSurface Surface { get; }
	public TerrainRayTracingChunkData RayTracingChunk { get; }
}

internal readonly struct TerrainRayTracingChunkData
{
	public TerrainRayTracingChunkData(
		int chunkIndex,
		int resolutionInQuads,
		int geometryRevision,
		Vector4 chunkOriginSize,
		Vector4 heightmapUvScaleOffset,
		TerrainTileCoordinate tile = default,
		TerrainChunkHoleQuads? holeQuads = null)
	{
		ChunkIndex = chunkIndex;
		ResolutionInQuads = resolutionInQuads;
		GeometryRevision = geometryRevision;
		ChunkOriginSize = chunkOriginSize;
		HeightmapUvScaleOffset = heightmapUvScaleOffset;
		Tile = tile;
		HoleQuads = holeQuads;
	}

	public int ChunkIndex { get; }
	public int ResolutionInQuads { get; }
	public int GeometryRevision { get; }
	public Vector4 ChunkOriginSize { get; }
	public Vector4 HeightmapUvScaleOffset { get; }

	/// <summary>The tile the chunk lies in; its heights are sampled from this tile and its neighbours.</summary>
	public TerrainTileCoordinate Tile { get; }

	/// <summary>
	/// The quads holes remove from the chunk's ray-tracing geometry, or null when no hole reaches it. A new instance
	/// stands for a change, so a renderer can compare by reference.
	/// </summary>
	public TerrainChunkHoleQuads? HoleQuads { get; }
}

/// <summary>
/// Which quads of a terrain chunk's ray-tracing grid a hole removes: a quad goes when the heightmap cell under its centre
/// is a hole. The ray-tracing geometry keeps the quad's place in its index buffer as degenerate triangles, so a hit's
/// primitive index still names its quad. Immutable.
/// </summary>
internal sealed class TerrainChunkHoleQuads
{
	private readonly bool[] _quads;

	private TerrainChunkHoleQuads(int resolutionInQuads, bool[] quads)
	{
		ResolutionInQuads = resolutionInQuads;
		_quads = quads;
	}

	public int ResolutionInQuads { get; }

	/// <summary>Quads per row and column, row by row along Z.</summary>
	public ReadOnlySpan<bool> Quads => _quads;

	public bool IsHole(int quadX, int quadY)
	{
		return _quads[quadY * ResolutionInQuads + quadX];
	}

	/// <summary>
	/// The hole quads of a chunk spanning <paramref name="uvScaleOffset"/> of a tile (size in XY, corner in ZW), or
	/// null when none of its quads is over a hole.
	/// </summary>
	public static TerrainChunkHoleQuads? Create(
		TextureMipData holeMask,
		int cellsX,
		int cellsY,
		Vector4 uvScaleOffset,
		int resolutionInQuads)
	{
		if (resolutionInQuads < 1)
		{
			return null;
		}

		var quads = new bool[resolutionInQuads * resolutionInQuads];
		var any = false;
		for (var quadY = 0; quadY < resolutionInQuads; quadY++)
		{
			var v = uvScaleOffset.W + ((quadY + 0.5f) / resolutionInQuads * uvScaleOffset.Y);
			var cellY = Math.Clamp((int)MathF.Floor(v * cellsY), 0, cellsY - 1);
			for (var quadX = 0; quadX < resolutionInQuads; quadX++)
			{
				var u = uvScaleOffset.Z + ((quadX + 0.5f) / resolutionInQuads * uvScaleOffset.X);
				var cellX = Math.Clamp((int)MathF.Floor(u * cellsX), 0, cellsX - 1);
				if (TerrainHoleMask.IsHole(holeMask, cellX, cellY))
				{
					quads[quadY * resolutionInQuads + quadX] = true;
					any = true;
				}
			}
		}

		return any ? new TerrainChunkHoleQuads(resolutionInQuads, quads) : null;
	}

	/// <summary>Whether both remove the same quads; two nulls are equal.</summary>
	public static bool AreEqual(TerrainChunkHoleQuads? left, TerrainChunkHoleQuads? right)
	{
		if (ReferenceEquals(left, right))
		{
			return true;
		}

		if (left is null ||
		    right is null)
		{
			return false;
		}

		return left.ResolutionInQuads == right.ResolutionInQuads &&
		       left._quads.AsSpan().SequenceEqual(right._quads);
	}
}

internal readonly struct TerrainResolvedLayer
{
	public TerrainResolvedLayer(
		Texture? albedo,
		Texture? normal,
		Texture? orm,
		Texture? height,
		float scale,
		bool autoMaterial = false,
		bool useMinimumSlope = false,
		float minimumSlopeDegrees = 45.0f,
		GlintShading? glints = null)
	{
		Albedo = albedo;
		AlbedoResourceRevision = albedo?.ResourceRevision ?? 0;
		Normal = normal;
		NormalResourceRevision = normal?.ResourceRevision ?? 0;
		Orm = orm;
		OrmResourceRevision = orm?.ResourceRevision ?? 0;
		Height = height;
		HeightResourceRevision = height?.ResourceRevision ?? 0;
		Scale = scale;
		AutoMaterial = autoMaterial;
		UseMinimumSlope = useMinimumSlope;
		MinimumSlopeDegrees = minimumSlopeDegrees;
		Glints = glints;
	}

	public Texture? Albedo { get; }
	public int AlbedoResourceRevision { get; }
	public Texture? Normal { get; }
	public int NormalResourceRevision { get; }
	public Texture? Orm { get; }
	public int OrmResourceRevision { get; }
	public Texture? Height { get; }
	public int HeightResourceRevision { get; }
	public float Scale { get; }
	public bool AutoMaterial { get; }
	public bool UseMinimumSlope { get; }
	public float MinimumSlopeDegrees { get; }
	public GlintShading? Glints { get; }

	/// <summary>Exactly the same textures, revisions and settings.</summary>
	public bool IsSameAs(in TerrainResolvedLayer other)
	{
		return ReferenceEquals(Albedo, other.Albedo) &&
		       AlbedoResourceRevision == other.AlbedoResourceRevision &&
		       ReferenceEquals(Normal, other.Normal) &&
		       NormalResourceRevision == other.NormalResourceRevision &&
		       ReferenceEquals(Orm, other.Orm) &&
		       OrmResourceRevision == other.OrmResourceRevision &&
		       ReferenceEquals(Height, other.Height) &&
		       HeightResourceRevision == other.HeightResourceRevision &&
		       Scale.Equals(other.Scale) &&
		       AutoMaterial == other.AutoMaterial &&
		       UseMinimumSlope == other.UseMinimumSlope &&
		       MinimumSlopeDegrees.Equals(other.MinimumSlopeDegrees) &&
		       Glints == other.Glints;
	}
}
