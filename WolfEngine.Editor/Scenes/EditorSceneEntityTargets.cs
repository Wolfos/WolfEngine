using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Editor;

/// <summary>
/// <see cref="SceneEntityTarget"/> support for editor scenes: Play mode fills each target's id from the scene's
/// persistent entity ids and registers it in the world's index, as the cooked loader does in a standalone game.
/// </summary>
internal static class EditorSceneEntityTargets
{
	/// <summary>
	/// Gives every <see cref="SceneEntityTarget"/> in <paramref name="scene"/> its entity's persistent id, and registers
	/// it in <see cref="World.SceneTargets"/> under the scene's asset id and the entity's cell. Entities without a
	/// persistent id are skipped; saving or entering Play mode gives every entity one.
	/// </summary>
	public static void Register(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);

		var world = scene.World;
		var entities = new List<Entity>();
		world.GetAllEntities(entities);
		for (var i = 0; i < entities.Count; i++)
		{
			var entity = entities[i];
			if (world.HasComponent<SceneEntityTarget>(entity) == false)
			{
				continue;
			}

			if (scene.EntityIds.TryGetValue(entity, out var id) == false || id == Guid.Empty)
			{
				continue;
			}

			world.GetComponent<SceneEntityTarget>(entity).Id = id;
			world.SceneTargets.Add(id, entity, scene.AssetId, GetCellId(scene, entity));
		}
	}

	/// <summary>The asset id of the cell <paramref name="entity"/> is saved in, or empty for a cell never saved.</summary>
	public static Guid GetCellId(EditorScene scene, Entity entity)
	{
		ArgumentNullException.ThrowIfNull(scene);

		if (scene.EntityCellKeys.TryGetValue(entity, out var key) == false || key.IsGlobal)
		{
			return scene.GlobalCellId;
		}

		return scene.SpatialCellIds.TryGetValue(key.Coordinates, out var cellId)
			? cellId
			: scene.GlobalCellId;
	}

	/// <summary>
	/// Lists the scene's targets as its cooked target table would, from the live world, so the open scene's unsaved
	/// changes are included. An entity that has never had a persistent id gets one now, as saving would give it.
	/// </summary>
	internal static List<SceneEntityTargetDocument> BuildTable(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);

		var world = scene.World;
		var entities = new List<Entity>();
		world.GetAllEntities(entities);
		var rows = new List<SceneEntityTargetDocument>();
		for (var i = 0; i < entities.Count; i++)
		{
			var entity = entities[i];
			if (world.HasComponent<SceneEntityTarget>(entity) == false)
			{
				continue;
			}

			if (scene.EntityIds.TryGetValue(entity, out var id) == false || id == Guid.Empty)
			{
				id = Guid.NewGuid();
				scene.EntityIds[entity] = id;
			}

			var position = Vector3.Zero;
			var rotation = Quaternion.Identity;
			if (world.TryGetCurrentWorldMatrix(entity, out var worldMatrix))
			{
				Matrix4x4.Decompose(worldMatrix, out _, out rotation, out position);
				rotation = Quaternion.Normalize(rotation);
			}

			rows.Add(new SceneEntityTargetDocument
			{
				EntityId = id,
				CellId = GetCellId(scene, entity),
				Name = world.HasComponent<NameComponent>(entity)
					? world.GetComponent<NameComponent>(entity).Name ?? string.Empty
					: string.Empty,
				Position = position,
				Rotation = rotation
			});
		}

		rows.Sort(static (left, right) => left.EntityId.CompareTo(right.EntityId));

		return rows;
	}

	/// <summary>The persistent ids of the targets among <paramref name="entities"/>, with their names.</summary>
	public static List<(Guid Id, string Name)> GetTargets(EditorScene scene, IReadOnlyList<Entity> entities)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(entities);

		var world = scene.World;
		var targets = new List<(Guid Id, string Name)>();
		for (var i = 0; i < entities.Count; i++)
		{
			var entity = entities[i];
			if (world.IsAlive(entity) == false || world.HasComponent<SceneEntityTarget>(entity) == false)
			{
				continue;
			}

			if (scene.EntityIds.TryGetValue(entity, out var id) == false || id == Guid.Empty)
			{
				continue;
			}

			var name = world.HasComponent<NameComponent>(entity)
				? world.GetComponent<NameComponent>(entity).Name ?? string.Empty
				: string.Empty;
			targets.Add((id, name));
		}

		return targets;
	}
}
