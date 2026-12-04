using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Physics.Tests;

/// <summary>Builds small physics scenes for the character controller, query and hitbox tests.</summary>
internal static class PhysicsTestScene
{
	public const float FixedDeltaTime = 1.0f / 60.0f;

	public static Entity CreateStaticBox(World world, string name, Vector3 center, Vector3 halfExtents, Quaternion? rotation = null)
	{
		var entity = world.CreateEntity(name, center, rotation ?? Quaternion.Identity, Vector3.One);
		var box = BoxCollider.CreateDefault();
		box.HalfExtents = halfExtents;
		world.AddComponent(entity, box);

		return entity;
	}

	/// <summary>A 40 by 40 meter floor whose top is at height 0.</summary>
	public static Entity CreateFloor(World world)
	{
		return CreateStaticBox(world, "Floor", new Vector3(0.0f, -0.5f, 0.0f), new Vector3(20.0f, 0.5f, 20.0f));
	}

	/// <summary>
	/// A ramp rising along +X at <paramref name="degrees"/> from <paramref name="foot"/>, where its top surface meets the
	/// floor.
	/// </summary>
	public static Entity CreateRamp(World world, Vector3 foot, float degrees)
	{
		var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees * MathF.PI / 180.0f);
		var halfExtents = new Vector3(5.0f, 0.25f, 3.0f);
		var center = foot + Vector3.Transform(new Vector3(halfExtents.X, -halfExtents.Y, 0.0f), rotation);

		return CreateStaticBox(world, "Ramp", center, halfExtents, rotation);
	}

	public static Entity CreateDynamicBox(World world, Vector3 center, Vector3 halfExtents, float mass, Vector3 velocity, float gravityFactor)
	{
		var entity = CreateStaticBox(world, "Dynamic Box", center, halfExtents);
		var rigidbody = Rigidbody.CreateDefault();
		rigidbody.Mass = mass;
		rigidbody.LinearVelocity = velocity;
		rigidbody.GravityFactor = gravityFactor;
		rigidbody.AllowSleeping = false;
		world.AddComponent(entity, rigidbody);

		return entity;
	}

	public static Entity CreateCharacter(World world, Vector3 feet)
	{
		return CreateCharacter(world, feet, CharacterController.CreateDefault());
	}

	public static Entity CreateCharacter(World world, Vector3 feet, CharacterController controller)
	{
		var entity = world.CreateEntity("Character", feet, Quaternion.Identity, Vector3.One);
		world.AddComponent(entity, controller);

		return entity;
	}

	public static Vector3 GetWorldPosition(World world, Entity entity)
	{
		world.TryGetCurrentWorldMatrix(entity, out var matrix);
		return matrix.Translation;
	}

	/// <summary>
	/// A terrain entity at the origin with 4 meter tiles of 5 by 5 samples and a 4 meter height range; tile (0, 0) spans
	/// -2 to 2 along X and Z. Each listed tile gets heights from <paramref name="heightAt"/>, which takes a terrain-space X
	/// and Z and returns meters.
	/// </summary>
	public static Entity CreateTerrain(
		World world,
		PhysicsTestAssetRegistry registry,
		IReadOnlyList<TerrainTileCoordinate> tiles,
		Func<float, float, float> heightAt)
	{
		const int samples = 5;
		const float tileSize = 4.0f;
		const float heightScale = 4.0f;
		var terrainId = Guid.NewGuid();
		var terrainAsset = new TerrainAsset("character-terrain", samples, samples, 4, 4);
		terrainAsset.TileSizeMeters = new Vector2(tileSize, tileSize);
		terrainAsset.HeightScaleMeters = heightScale;
		foreach (var coordinate in tiles)
		{
			var tile = terrainAsset.AddTile(coordinate);
			var heights = new ushort[samples * samples];
			for (var z = 0; z < samples; z++)
			{
				for (var x = 0; x < samples; x++)
				{
					var worldX = (coordinate.X - 0.5f) * tileSize + x * (tileSize / (samples - 1));
					var worldZ = (coordinate.Y - 0.5f) * tileSize + z * (tileSize / (samples - 1));
					var normalized = Math.Clamp(heightAt(worldX, worldZ) / heightScale, 0.0f, 1.0f);
					heights[z * samples + x] = (ushort)MathF.Round(normalized * ushort.MaxValue);
				}
			}

			tile.WriteHeights(0, 0, samples, samples, heights);
		}

		registry.Register(terrainId, terrainAsset);
		var entity = world.CreateEntity("Terrain", Matrix4x4.Identity);
		world.AddComponent(entity, new TerrainComponent
		{
			TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainId },
			WorldSizeMeters = new Vector2(tileSize, tileSize),
			HeightScaleMeters = heightScale,
			ChunkSizeMeters = tileSize,
			LodCount = 3,
			Lod0ResolutionInQuads = 4,
			LodDistancesMeters = [120.0f, 320.0f]
		});

		return entity;
	}
}

/// <summary>Serves test assets through <see cref="AssetDatabase"/> for as long as it lives.</summary>
internal sealed class PhysicsTestAssetRegistry : IAssetInstanceRegistry, IDisposable
{
	private readonly Dictionary<Guid, object> _assets = new();

	public PhysicsTestAssetRegistry()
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
