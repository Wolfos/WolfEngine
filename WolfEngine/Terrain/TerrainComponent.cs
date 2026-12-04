using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine;

[DefaultIcon("terrain")]
public struct TerrainComponent : IEntityComponent
{
	public AssetRef<TerrainAsset> TerrainAsset;
	/// <summary>
	/// The layers of a terrain whose asset sets none. A terrain asset's own <see cref="WolfEngine.TerrainAsset.LayerSet"/>
	/// wins; see <see cref="ResolveLayerSet"/>.
	/// </summary>
	public AssetRef<TerrainLayerSet> LayerSetAsset;
	/// <summary>
	/// The foliage asset terrains referenced before foliage moved into the terrain asset's tiles. Only read to migrate it
	/// into <see cref="WolfEngine.TerrainAsset.Foliage"/> (see <see cref="TerrainFoliageMigration"/>); the editor clears
	/// it when it saves the scene. See docs/foliage.md.
	/// </summary>
	[HideFromEditor]
	public AssetRef<TerrainFoliage> Foliage;
	[JsonIgnore]
	public Material? Material;
	/// <summary>
	/// The size of the terrain's tile for a terrain asset that sets no <see cref="WolfEngine.TerrainAsset.TileSizeMeters"/>,
	/// which is every terrain migrated from the one-heightmap format. See <see cref="GetResolvedTileSize"/>.
	/// </summary>
	public Vector2 WorldSizeMeters;
	/// <summary>
	/// The height scale for a terrain asset that sets no <see cref="WolfEngine.TerrainAsset.HeightScaleMeters"/>. See
	/// <see cref="GetResolvedHeightScale"/>.
	/// </summary>
	public float HeightScaleMeters;
	public float ChunkSizeMeters;
	public int LodCount;
	public int Lod0ResolutionInQuads;
	public int RayTracingResolutionInQuads;
	public float[] LodDistancesMeters;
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
	public IReadOnlyDictionary<TerrainTileCoordinate, Texture>? AuthoringPreviewHeightmaps;
	[NotSerialized]
	[JsonIgnore]
	[HideFromEditor]
	public DecalProjector? AuthoringBrushPreviewDecal;
	[NotSerialized]
	[JsonIgnore]
	[HideFromEditor]
	public Matrix4x4 AuthoringBrushPreviewLocalTransform;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		_ = world;
		_ = entity;
		WorldSizeMeters = new Vector2(512.0f, 512.0f);
		HeightScaleMeters = 64.0f;
		ChunkSizeMeters = 64.0f;
		LodCount = 3;
		Lod0ResolutionInQuads = 32;
		RayTracingResolutionInQuads = 16;
		LodDistancesMeters = [120.0f, 320.0f];
		ChunkSizeInQuads = 0;
		PhysicsCacheValid = false;
		CachedHeightfieldFailureVersion = -1;
		AuthoringPreviewHeightmaps = null;
		AuthoringBrushPreviewDecal = null;
		AuthoringBrushPreviewLocalTransform = Matrix4x4.Identity;
	}

	/// <summary>
	/// The size of one terrain tile along local X and Z: the terrain asset's <see cref="WolfEngine.TerrainAsset.TileSizeMeters"/>
	/// when it sets one, otherwise <see cref="WorldSizeMeters"/>, otherwise 512 m.
	/// </summary>
	public Vector2 GetResolvedTileSize()
	{
		if (TerrainAsset.Asset is { HasTileSize: true } asset)
		{
			return asset.TileSizeMeters;
		}

		var width = WorldSizeMeters.X > 1.0f ? WorldSizeMeters.X : 512.0f;
		var height = WorldSizeMeters.Y > 1.0f ? WorldSizeMeters.Y : 512.0f;
		return new Vector2(width, height);
	}

	/// <summary>
	/// The height a heightmap value of 65535 stands for: the terrain asset's <see cref="WolfEngine.TerrainAsset.HeightScaleMeters"/>
	/// when it sets one, otherwise <see cref="HeightScaleMeters"/>, otherwise 64 m.
	/// </summary>
	public float GetResolvedHeightScale()
	{
		if (TerrainAsset.Asset is { HeightScaleMeters: > 0.01f } asset)
		{
			return asset.HeightScaleMeters;
		}

		return HeightScaleMeters > 0.01f ? HeightScaleMeters : 64.0f;
	}

	/// <summary>The terrain's layers: the terrain asset's <see cref="WolfEngine.TerrainAsset.LayerSet"/> when it sets one, otherwise <see cref="LayerSetAsset"/>.</summary>
	public AssetRef<TerrainLayerSet> ResolveLayerSet()
	{
		if (TerrainAsset.Asset is { LayerSet.IsValid: true } asset)
		{
			return asset.LayerSet;
		}

		return LayerSetAsset;
	}

	/// <summary>Where the terrain's tiles and samples sit in the entity's local space, or false without a terrain asset.</summary>
	public bool TryResolveTileLayout(out TerrainTileLayout layout)
	{
		if (TerrainAsset.Asset is not { } asset)
		{
			layout = default;
			return false;
		}

		layout = asset.GetLayout(GetResolvedTileSize());
		return true;
	}

	public float GetResolvedChunkSizeMeters()
	{
		var chunkSize = ChunkSizeMeters;
		if (chunkSize <= 0.01f)
		{
			chunkSize = 64.0f;
		}

		return Math.Max(1.0f, chunkSize);
	}

	public int GetResolvedLegacyChunkSizeInQuads()
	{
		var chunkSize = ChunkSizeInQuads;
		if (chunkSize < 4)
		{
			chunkSize = 64;
		}

		return Math.Max(4, chunkSize);
	}

	public int GetResolvedLodCount()
	{
		var count = LodCount;
		if (count < 1)
		{
			count = 3;
		}

		return Math.Clamp(count, 1, 8);
	}

	public int GetResolvedLod0ResolutionInQuads()
	{
		var resolution = Lod0ResolutionInQuads;
		if (resolution < 2)
		{
			resolution = 32;
		}

		return Math.Clamp(resolution, 2, 1024);
	}

	public int GetResolvedRayTracingResolutionInQuads()
	{
		var resolution = RayTracingResolutionInQuads;
		if (resolution < 1)
		{
			resolution = 16;
		}

		return Math.Clamp(resolution, 1, 256);
	}

	public float[] GetResolvedLodDistancesMeters()
	{
		var lodCount = GetResolvedLodCount();
		if (lodCount <= 1)
		{
			return Array.Empty<float>();
		}

		var source = LodDistancesMeters ?? Array.Empty<float>();
		var result = new float[lodCount - 1];
		var previous = 0.0f;
		for (var i = 0; i < result.Length; i++)
		{
			var fallback = GetDefaultLodDistance(i);
			var candidate = i < source.Length ? source[i] : fallback;
			if (candidate <= previous + 0.001f)
			{
				candidate = Math.Max(fallback, previous + 1.0f);
			}

			result[i] = candidate;
			previous = candidate;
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
