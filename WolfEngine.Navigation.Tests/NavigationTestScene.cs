using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Physics;

namespace WolfEngine.Navigation.Tests;

/// <summary>Small scenes of boxes and terrain to bake navmeshes from.</summary>
internal static class NavigationTestScene
{
	public static Entity CreateBox(World world, string name, Vector3 center, Vector3 halfExtents)
	{
		var entity = world.CreateEntity(name, center, Quaternion.Identity, Vector3.One);
		var box = BoxCollider.CreateDefault();
		box.HalfExtents = halfExtents;
		world.AddComponent(entity, box);

		return entity;
	}

	/// <summary>A 40 by 40 metre floor whose top is at height 0, centred on the origin.</summary>
	public static Entity CreateFloor(World world)
	{
		return CreateBox(world, "Floor", new Vector3(0.0f, -0.5f, 0.0f), new Vector3(20.0f, 0.5f, 20.0f));
	}

	/// <summary>A wall across the floor along Z at X = 0, 2 metres tall, from Z = -20 up to <paramref name="endZ"/>.</summary>
	public static Entity CreateWall(World world, float endZ)
	{
		var halfLength = (endZ + 20.0f) * 0.5f;

		return CreateBox(world, "Wall", new Vector3(0.0f, 1.0f, -20.0f + halfLength), new Vector3(0.5f, 1.0f, halfLength));
	}

	/// <summary>Bakes the world and gives it a surface holding the result.</summary>
	public static NavMeshData BakeInto(World world, NavigationTestAssetRegistry registry, NavMeshBuildSettings? settings = null)
	{
		var buildSettings = settings ?? NavMeshBuildSettings.CreateDefault();
		var data = NavMeshBuilder.Build(world, buildSettings);
		var id = Guid.NewGuid();
		registry.Register(id, data);

		var surface = NavMeshSurface.CreateDefault();
		surface.Build = buildSettings;
		surface.NavMesh = new AssetRef<NavMeshData> { NodeId = id };
		var entity = world.CreateEntity("Navigation");
		world.AddComponent(entity, surface);

		return data;
	}

	public static Vector3 GetWorldPosition(World world, Entity entity)
	{
		world.TryGetCurrentWorldMatrix(entity, out var matrix);
		return matrix.Translation;
	}

	/// <summary>
	/// A terrain of one 32 metre tile of 33 by 33 samples centred on the origin, with heights from <paramref name="heightAt"/>,
	/// which takes terrain-space X and Z and returns metres from 0 to 8.
	/// </summary>
	public static Entity CreateTerrain(World world, NavigationTestAssetRegistry registry, Func<float, float, float> heightAt)
	{
		const int samples = 33;
		const float tileSize = 32.0f;
		const float heightScale = 8.0f;
		var terrainId = Guid.NewGuid();
		var terrainAsset = new TerrainAsset("navigation-terrain", samples, samples, 4, 4);
		terrainAsset.TileSizeMeters = new Vector2(tileSize, tileSize);
		terrainAsset.HeightScaleMeters = heightScale;
		var tile = terrainAsset.AddTile(TerrainTileCoordinate.Origin);
		var heights = new ushort[samples * samples];
		for (var z = 0; z < samples; z++)
		{
			for (var x = 0; x < samples; x++)
			{
				var localX = -0.5f * tileSize + x * (tileSize / (samples - 1));
				var localZ = -0.5f * tileSize + z * (tileSize / (samples - 1));
				var normalized = Math.Clamp(heightAt(localX, localZ) / heightScale, 0.0f, 1.0f);
				heights[z * samples + x] = (ushort)MathF.Round(normalized * ushort.MaxValue);
			}
		}

		tile.WriteHeights(0, 0, samples, samples, heights);
		registry.Register(terrainId, terrainAsset);
		var entity = world.CreateEntity("Terrain", Matrix4x4.Identity);
		world.AddComponent(entity, new TerrainComponent
		{
			TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainId },
			WorldSizeMeters = new Vector2(tileSize, tileSize),
			HeightScaleMeters = heightScale,
			ChunkSizeMeters = tileSize,
			LodCount = 3,
			Lod0ResolutionInQuads = 32,
			LodDistancesMeters = [120.0f, 320.0f]
		});

		return entity;
	}
}

/// <summary>Serves test assets through <see cref="AssetDatabase"/> for as long as it lives.</summary>
internal sealed class NavigationTestAssetRegistry : IAssetInstanceRegistry, IDisposable
{
	private readonly Dictionary<Guid, object> _assets = new();

	public NavigationTestAssetRegistry()
	{
		AssetDatabase.SetInstanceRegistry(this);
	}

	public void Register(Guid assetId, object asset)
	{
		_assets[assetId] = asset;
	}

	public object? GetInstance(Guid assetId, Type expectedType)
	{
		return _assets.TryGetValue(assetId, out var asset) && expectedType.IsInstanceOfType(asset)
			? asset
			: null;
	}

	public void RefreshProject(string projectRootPath, AssetDatabase database)
	{
	}

	public void InvalidateAssets(IEnumerable<Guid> assetIds)
	{
		foreach (var assetId in assetIds)
		{
			_assets.Remove(assetId);
		}
	}

	public void ClearCachedInstances()
	{
		_assets.Clear();
	}

	public void Clear()
	{
		_assets.Clear();
	}

	public void Dispose()
	{
		AssetDatabase.ClearInstanceRegistry();
	}
}
