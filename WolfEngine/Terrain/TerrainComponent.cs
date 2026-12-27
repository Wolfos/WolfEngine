using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine;

[DefaultIcon("terrain")]
public struct TerrainComponent : IEntityComponent
{
	/// <summary>The smallest first entry of <see cref="LodDistances"/>.</summary>
	public const float MinimumLodDistanceMeters = 1.0f;

	public AssetRef<TerrainAsset> TerrainAsset;

	[NotSerialized, JsonIgnore, HideFromEditor]
	internal TerrainAsset? ModifierPreview;
	internal readonly TerrainAsset? EvaluatedTerrain => ModifierPreview ?? TerrainAsset.Asset;

	/// <summary>
	/// The layers of a terrain whose asset sets none. A terrain asset's own <see cref="WolfEngine.TerrainAsset.LayerSet"/>
	/// wins.
	/// </summary>
	public AssetRef<TerrainLayerSet> LayerSetAsset;
	/// <summary>
	/// The foliage asset terrains referenced before foliage moved into the terrain asset's tiles. Only read to migrate it
	/// into the terrain asset; the editor clears it when it saves the scene. See docs/foliage.md.
	/// </summary>
	[HideFromEditor]
	public AssetRef<TerrainFoliage> Foliage;
	[NotSerialized]
	[JsonIgnore]
	internal Material? Material;
	/// <summary>
	/// The size of the terrain's tile for a terrain asset that sets no <see cref="WolfEngine.TerrainAsset.TileSizeMeters"/>,
	/// which is every terrain migrated from the one-heightmap format. When neither sets one, a tile is 512 m on a side.
	/// </summary>
	[Unit("m")]
	public Vector2 WorldSize;
	/// <summary>
	/// The height scale for a terrain asset that sets no <see cref="WolfEngine.TerrainAsset.HeightScaleMeters"/>. When
	/// neither sets one, it is 64 m.
	/// </summary>
	[Unit("m")]
	public float HeightScale;
	[Unit("m")]
	public float ChunkSize;
	public int LodCount;
	public int Lod0ResolutionInQuads;
	public int RayTracingResolutionInQuads;
	/// <summary>
	/// How far the camera is from a chunk when it drops to the next level of detail: entry i is where level i gives way
	/// to level i + 1. The distance is to the nearest point of the box round the chunk's ground, so it is zero to the
	/// chunk the camera stands on. Only the first <see cref="LodCount"/> - 1 entries are used, with defaults for
	/// missing ones. The first is at least <see cref="MinimumLodDistanceMeters"/>, and one no larger than the entry
	/// before it counts as that entry plus 1 m.
	/// </summary>
	[Unit("m")]
	public float[] LodDistances;
	[HideFromEditor]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public int ChunkSizeInQuads;
	[NotSerialized]
	[HideFromEditor]
	internal bool PhysicsCacheValid;
	[NotSerialized]
	[HideFromEditor]
	internal int CachedRuntimeVersion;
	[NotSerialized]
	[HideFromEditor]
	internal uint CachedLayer;
	[NotSerialized]
	[HideFromEditor]
	internal uint CachedCollidesWith;
	[NotSerialized]
	[HideFromEditor]
	internal int CachedHeightfieldFailureVersion;
	/// <summary>
	/// Heightmaps the terrain draws in place of its tiles' own while an editor stroke is in progress, by tile, or null
	/// when no stroke is previewing. The tiles' heightmaps, CPU queries and physics keep the heights from before the
	/// stroke until it ends. The editor replaces the dictionary rather than changing it.
	/// </summary>
	[NotSerialized]
	[JsonIgnore]
	[HideFromEditor]
	internal IReadOnlyDictionary<TerrainTileCoordinate, Texture>? AuthoringPreviewHeightmaps;
	[NotSerialized]
	[JsonIgnore]
	[HideFromEditor]
	internal DecalProjector? AuthoringBrushPreviewDecal;
	[NotSerialized]
	[JsonIgnore]
	[HideFromEditor]
	internal Matrix4x4 AuthoringBrushPreviewLocalTransform;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		_ = world;
		_ = entity;
		WorldSize = new Vector2(512.0f, 512.0f);
		HeightScale = 64.0f;
		ChunkSize = 64.0f;
		LodCount = 3;
		Lod0ResolutionInQuads = 32;
		RayTracingResolutionInQuads = 16;
		LodDistances = [120.0f, 320.0f];
		ChunkSizeInQuads = 0;
		PhysicsCacheValid = false;
		CachedHeightfieldFailureVersion = -1;
		AuthoringPreviewHeightmaps = null;
		AuthoringBrushPreviewDecal = null;
		AuthoringBrushPreviewLocalTransform = Matrix4x4.Identity;
	}

	/// <summary>
	/// The size of one terrain tile along local X and Z: the terrain asset's <see cref="WolfEngine.TerrainAsset.TileSizeMeters"/>
	/// when it sets one, otherwise <see cref="WorldSize"/>, otherwise 512 m.
	/// </summary>
	internal Vector2 GetResolvedTileSize()
	{
		if (EvaluatedTerrain is { HasTileSize: true } asset)
		{
			return asset.TileSizeMeters;
		}

		var width = WorldSize.X > 1.0f ? WorldSize.X : 512.0f;
		var height = WorldSize.Y > 1.0f ? WorldSize.Y : 512.0f;
		return new Vector2(width, height);
	}

	/// <summary>
	/// The height a heightmap value of 65535 stands for: the terrain asset's <see cref="WolfEngine.TerrainAsset.HeightScaleMeters"/>
	/// when it sets one, otherwise <see cref="HeightScale"/>, otherwise 64 m.
	/// </summary>
	internal float GetResolvedHeightScale()
	{
		if (EvaluatedTerrain is { HeightScaleMeters: > 0.01f } asset)
		{
			return asset.HeightScaleMeters;
		}

		return HeightScale > 0.01f ? HeightScale : 64.0f;
	}

	/// <summary>The terrain's layers: the terrain asset's <see cref="WolfEngine.TerrainAsset.LayerSet"/> when it sets one, otherwise <see cref="LayerSetAsset"/>.</summary>
	internal AssetRef<TerrainLayerSet> ResolveLayerSet()
	{
		if (EvaluatedTerrain is { LayerSet.IsValid: true } asset)
		{
			return asset.LayerSet;
		}

		return LayerSetAsset;
	}

	/// <summary>Where the terrain's tiles and samples sit in the entity's local space, or false without a terrain asset.</summary>
	internal bool TryResolveTileLayout(out TerrainTileLayout layout)
	{
		if (EvaluatedTerrain is not { } asset)
		{
			layout = default;
			return false;
		}

		layout = asset.GetLayout(GetResolvedTileSize());
		return true;
	}

	internal float GetResolvedChunkSizeMeters()
	{
		var chunkSize = ChunkSize;
		if (chunkSize <= 0.01f)
		{
			chunkSize = 64.0f;
		}

		return Math.Max(1.0f, chunkSize);
	}

	internal int GetResolvedLegacyChunkSizeInQuads()
	{
		var chunkSize = ChunkSizeInQuads;
		if (chunkSize < 4)
		{
			chunkSize = 64;
		}

		return Math.Max(4, chunkSize);
	}

	internal int GetResolvedLodCount()
	{
		var count = LodCount;
		if (count < 1)
		{
			count = 3;
		}

		return Math.Clamp(count, 1, 8);
	}

	internal int GetResolvedLod0ResolutionInQuads()
	{
		var resolution = Lod0ResolutionInQuads;
		if (resolution < 2)
		{
			resolution = 32;
		}

		return Math.Clamp(resolution, 2, 1024);
	}

	internal int GetResolvedRayTracingResolutionInQuads()
	{
		var resolution = RayTracingResolutionInQuads;
		if (resolution < 1)
		{
			resolution = 16;
		}

		return Math.Clamp(resolution, 1, 256);
	}

	/// <summary>The level-of-detail distances the terrain uses, one per transition and each larger than the last.</summary>
	internal float[] GetResolvedLodDistancesMeters()
	{
		var lodCount = GetResolvedLodCount();
		if (lodCount <= 1)
		{
			return Array.Empty<float>();
		}

		var source = LodDistances ?? Array.Empty<float>();
		var result = new float[lodCount - 1];
		for (var i = 0; i < result.Length; i++)
		{
			var distance = i < source.Length ? source[i] : GetDefaultLodDistance(i);
			if (i == 0)
			{
				// Max would keep a NaN.
				result[i] = distance >= MinimumLodDistanceMeters ? distance : MinimumLodDistanceMeters;
				continue;
			}

			result[i] = distance > result[i - 1] ? distance : result[i - 1] + 1.0f;
		}

		return result;
	}

	private static float GetDefaultLodDistance(int index)
	{
		if (index <= 0)
		{
			return 120.0f;
		}

		var distance = 120.0f;
		var step = 200.0f;
		for (var i = 0; i < index; i++)
		{
			distance += step;
			step *= 2.0f;
		}

		return distance;
	}
}
