using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

/// <summary>A placed foliage instance hit by a viewport pick, with the terrain it is on and the distance along the ray.</summary>
internal readonly record struct FoliagePickHit(Entity Terrain, FoliageInstanceId Id, float Distance);

/// <summary>
/// Resolves which placed foliage instance a scene-viewport ray hits. Instances have no renderer component for
/// <see cref="SceneViewportPicker"/> to find, so this walks each terrain's foliage: a sphere test per instance, then the
/// triangles of the type's most detailed meshes. A pick visits every instance, which is cheap enough for a click and not
/// meant for every frame.
/// </summary>
internal static class FoliageViewportPicker
{
	/// <summary>Finds the closest instance along the ray that is near enough to be drawn.</summary>
	internal static bool TryPick(
		World world,
		in Ray ray,
		float maxDistance,
		FoliageTypeRuntimeCache types,
		out FoliagePickHit hit)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(types);

		hit = default;
		var closest = maxDistance > 0.0f ? maxDistance : float.PositiveInfinity;
		var found = false;

		foreach (var entry in world.View<WorldTransform, TerrainComponent>())
		{
			if (entry.Second.TerrainAsset.Asset is not { } terrain ||
			    terrain.Foliage.Tiles.Count == 0)
			{
				continue;
			}

			var resolvedTypes = new FoliageTypeRuntime?[terrain.Foliage.Types.Count];
			for (var i = 0; i < resolvedTypes.Length; i++)
			{
				resolvedTypes[i] = types.Resolve(terrain.Foliage.Types[i].Asset, renderGraph: null);
			}

			if (TryPickTerrain(terrain, entry.First.LocalToWorld, ray, closest, resolvedTypes, out var id, out var distance))
			{
				closest = distance;
				hit = new FoliagePickHit(entry.Entity, id, distance);
				found = true;
			}
		}

		return found;
	}

	/// <param name="types">Indexed like the terrain's foliage types.</param>
	internal static bool TryPickTerrain(
		TerrainAsset terrain,
		in Matrix4x4 terrainLocalToWorld,
		in Ray ray,
		float maxDistance,
		IReadOnlyList<FoliageTypeRuntime?> types,
		out FoliageInstanceId id,
		out float distance)
	{
		id = default;
		distance = maxDistance;
		var found = false;

		var terrainScale = FoliageTypeRuntime.GetMaxScale(terrainLocalToWorld);
		foreach (var tile in terrain.Foliage.Tiles)
		{
			// Foliage of a tile the terrain no longer has is not drawn either.
			if (terrain.ContainsTile(tile.Coordinate) == false) continue;

			foreach (var cell in tile.Cells)
			{
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var instance = cell.GetInstance(i);
					if ((uint)instance.TypeIndex >= (uint)types.Count ||
					    types[instance.TypeIndex] is not { } type)
					{
						continue;
					}

					var bounds = TerrainFoliageRuntime.GetInstanceBounds(type, instance);
					var center = Vector3.Transform(bounds.Center, terrainLocalToWorld);
					if (CouldHit(center, bounds.Radius * terrainScale, type.CullDistance, ray, distance) == false)
					{
						continue;
					}

					var instanceToWorld = TerrainFoliageRuntime.GetInstanceTransform(instance) * terrainLocalToWorld;
					if (TryIntersectType(type, instanceToWorld, ray, ref distance))
					{
						id = new FoliageInstanceId(tile.Coordinate, cell.X, cell.Z, i);
						found = true;
					}
				}
			}
		}

		return found;
	}

	/// <summary>Whether the ray passes the instance's bounds before the closest hit so far, and the cull would draw it.</summary>
	private static bool CouldHit(Vector3 center, float radius, float cullDistance, in Ray ray, float closest)
	{
		var toCenter = center - ray.Origin;
		var distanceSquared = toCenter.LengthSquared();
		var drawnWithin = cullDistance + radius;
		if (cullDistance <= 0.0f || distanceSquared > drawnWithin * drawnWithin)
		{
			return false;
		}

		var along = Vector3.Dot(toCenter, ray.Direction);
		if (along + radius < 0.0f || along - radius > closest)
		{
			return false;
		}

		return distanceSquared - (along * along) <= radius * radius;
	}

	private static bool TryIntersectType(FoliageTypeRuntime type, in Matrix4x4 instanceToWorld, in Ray ray, ref float closest)
	{
		var found = false;
		foreach (var renderer in type.Renderers)
		{
			if (renderer.FirstLevel > 0) continue;

			if (SceneViewportPicker.TryIntersectMesh(
				    renderer.Mesh,
				    renderer.LocalTransform * instanceToWorld,
				    ray,
				    closest,
				    out var distance))
			{
				closest = distance;
				found = true;
			}
		}

		return found;
	}
}
