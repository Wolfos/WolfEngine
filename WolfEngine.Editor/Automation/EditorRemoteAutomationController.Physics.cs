using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Editor.Automation;

/// <param name="PlayMode">Whether the ray was cast in the Play-mode scene rather than the authoring scene.</param>
/// <param name="EntityId">The persistent id of the entity whose collider was hit, when it has one.</param>
internal sealed record PhysicsRaycastResult(
	bool PlayMode,
	bool Hit,
	string? EntityId,
	string? EntityName,
	float[]? Point,
	float[]? Normal,
	float Distance,
	bool IsSensor);

/// <param name="PlayMode">Whether the counts are of the Play-mode scene rather than the authoring scene.</param>
/// <param name="ComponentCounts">Entities holding each component type, by the type's full name.</param>
internal sealed record SceneComponentCountsResult(
	bool PlayMode,
	int EntityCount,
	int DisabledEntityCount,
	IReadOnlyDictionary<string, int> ComponentCounts);

/// <summary>Physics queries and component counts, for checking what an imported scene holds.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>
	/// Casts a ray against the colliders of the Play-mode scene, or the authoring scene outside Play mode, the way
	/// gameplay queries physics.
	/// </summary>
	public Task<PhysicsRaycastResult> RaycastAsync(
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var playMode = _playSession.RuntimeScene is not null;
			var scene = _playSession.RuntimeScene ?? _sceneWorkspace.CurrentScene;
			if (direction.LengthSquared() <= 0.0f || maxDistance <= 0.0f)
			{
				throw new InvalidOperationException("The ray needs a direction and a positive maximum distance.");
			}

			var displacement = Vector3.Normalize(direction) * maxDistance;
			if (_rigidbodySystem.TryRaycast(scene.World, origin, displacement, out var hit) == false)
			{
				return new PhysicsRaycastResult(playMode, false, null, null, null, null, 0.0f, false);
			}

			var entityId = scene.EntityIds.TryGetValue(hit.Entity, out var id) ? id.ToString("D") : null;
			var name = scene.World.HasComponent<NameComponent>(hit.Entity)
				? scene.World.GetComponent<NameComponent>(hit.Entity).Name
				: null;

			return new PhysicsRaycastResult(
				playMode,
				true,
				entityId,
				name,
				[hit.Point.X, hit.Point.Y, hit.Point.Z],
				[hit.Normal.X, hit.Normal.Y, hit.Normal.Z],
				hit.Fraction * maxDistance,
				hit.IsSensor);
		}, cancellationToken);

	/// <summary>Counts the entities holding each component type in the Play-mode scene, or the authoring scene outside it.</summary>
	public Task<SceneComponentCountsResult> GetSceneComponentCountsAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var playMode = _playSession.RuntimeScene is not null;
			var world = (_playSession.RuntimeScene ?? _sceneWorkspace.CurrentScene).World;
			var entities = new List<Entity>();
			world.GetAllEntities(entities);

			var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
			var types = new List<Type>();
			var disabled = 0;
			foreach (var entity in entities)
			{
				if (world.IsEnabled(entity) == false)
				{
					disabled++;
				}

				types.Clear();
				world.GetComponentTypes(entity, types);
				foreach (var type in types)
				{
					var name = type.FullName ?? type.Name;
					counts[name] = counts.GetValueOrDefault(name) + 1;
				}
			}

			return new SceneComponentCountsResult(playMode, entities.Count, disabled, counts);
		}, cancellationToken);
}
