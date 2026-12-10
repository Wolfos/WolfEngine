using System.Numerics;
using WolfEngine.Mathematics;

namespace WolfEngine;

/// <summary>
/// What a terrain's chunks draw with: its tiles' textures, its tile layout and its layer set. Every chunk record of a
/// terrain shares one surface; a change to any tile's textures gives the terrain a new <see cref="TileSet"/>.
/// </summary>
public readonly struct TerrainDrawSurface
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
public sealed class TerrainDrawTileSet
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
public readonly struct TerrainDrawTile
{
	public TerrainDrawTile(
		TerrainTileCoordinate coordinate,
		Texture? heightmap,
		Texture? layerIndexMap,
		Texture? layerWeightMap,
		int residentMip = 0)
	{
		Coordinate = coordinate;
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
		       ResidentMip == other.ResidentMip;
	}
}

public readonly struct TerrainChunkInstanceData
{
	public TerrainChunkInstanceData(Vector4 chunkOriginSize, Vector4 heightmapUvScaleOffset)
	{
		ChunkOriginSize = chunkOriginSize;
		HeightmapUvScaleOffset = heightmapUvScaleOffset;
	}

	public Vector4 ChunkOriginSize { get; }
	public Vector4 HeightmapUvScaleOffset { get; }
}

public readonly struct TerrainChunkDrawRecord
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

public readonly struct TerrainRayTracingChunkData
{
	public TerrainRayTracingChunkData(
		int chunkIndex,
		int resolutionInQuads,
		int geometryRevision,
		Vector4 chunkOriginSize,
		Vector4 heightmapUvScaleOffset,
		TerrainTileCoordinate tile = default)
	{
		ChunkIndex = chunkIndex;
		ResolutionInQuads = resolutionInQuads;
		GeometryRevision = geometryRevision;
		ChunkOriginSize = chunkOriginSize;
		HeightmapUvScaleOffset = heightmapUvScaleOffset;
		Tile = tile;
	}

	public int ChunkIndex { get; }
	public int ResolutionInQuads { get; }
	public int GeometryRevision { get; }
	public Vector4 ChunkOriginSize { get; }
	public Vector4 HeightmapUvScaleOffset { get; }

	/// <summary>The tile the chunk lies in; its heights are sampled from this tile and its neighbours.</summary>
	public TerrainTileCoordinate Tile { get; }
}

public readonly struct TerrainResolvedLayer
{
	public TerrainResolvedLayer(
		Texture? albedo,
		Texture? normal,
		Texture? orm,
		Texture? height,
		float scale,
		bool autoMaterial = false,
		bool useMinimumSlope = false,
		float minimumSlopeDegrees = 45.0f)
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
		       MinimumSlopeDegrees.Equals(other.MinimumSlopeDegrees);
	}
}
