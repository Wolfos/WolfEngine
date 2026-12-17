using System.Numerics;
using System.Text;
using WolfEngine.ECS;

namespace WolfEngine.AssetPipeline;

/// <summary>One cell of a scene as saved: its asset id and its entities.</summary>
internal readonly record struct SceneCellEntities(Guid CellId, IReadOnlyList<EntityDocument> Entities);

/// <summary>
/// Builds a scene's target table from its saved cells: one row per <see cref="SceneEntityTarget"/> entity with its
/// cell, world pose and name. The build cooks it into the scene manifest, and the editor builds the same table from
/// authored scenes, so a picker, Play mode and a shipped game agree on every target.
/// </summary>
internal static class SceneEntityTargetTable
{
	private static readonly string TargetTypeName = typeof(SceneEntityTarget).FullName!;
	private static readonly byte[] TargetTypeNameUtf8 = Encoding.UTF8.GetBytes(TargetTypeName);

	/// <summary>Whether a saved component is a <see cref="SceneEntityTarget"/>, by its stable type id or type name.</summary>
	public static bool IsTargetComponent(ComponentDocument component)
	{
		ArgumentNullException.ThrowIfNull(component);

		return HasTargetTypeName(component.TypeId) || HasTargetTypeName(component.Type);
	}

	/// <summary>
	/// A quick test of a cell file's bytes: false means the cell certainly has no target, so a scan can skip parsing it.
	/// </summary>
	public static bool MayContainTargets(ReadOnlySpan<byte> cellJson)
	{
		return cellJson.IndexOf(TargetTypeNameUtf8) >= 0;
	}

	/// <summary>
	/// Lists every target of the scene made of <paramref name="cells"/>. A target's world pose follows its parents
	/// across cells; a parent that isn't in the scene leaves the pose at the last parent found.
	/// </summary>
	public static List<SceneEntityTargetDocument> Build(IReadOnlyList<SceneCellEntities> cells)
	{
		ArgumentNullException.ThrowIfNull(cells);

		var entities = new Dictionary<Guid, EntityDocument>();
		var targets = new List<(EntityDocument Entity, Guid CellId)>();
		for (var cellIndex = 0; cellIndex < cells.Count; cellIndex++)
		{
			var cell = cells[cellIndex];
			for (var i = 0; i < cell.Entities.Count; i++)
			{
				var entity = cell.Entities[i];
				entities.TryAdd(entity.EntityId, entity);
				if (HasTargetComponent(entity))
				{
					targets.Add((entity, cell.CellId));
				}
			}
		}

		var rows = new List<SceneEntityTargetDocument>(targets.Count);
		for (var i = 0; i < targets.Count; i++)
		{
			var (entity, cellId) = targets[i];
			var world = GetWorldMatrix(entity, entities);
			Matrix4x4.Decompose(world, out _, out var rotation, out var position);
			rows.Add(new SceneEntityTargetDocument
			{
				EntityId = entity.EntityId,
				CellId = cellId,
				Name = entity.HasName ? entity.Name : string.Empty,
				Position = position,
				Rotation = Quaternion.Normalize(rotation)
			});
		}

		rows.Sort(static (left, right) => left.EntityId.CompareTo(right.EntityId));

		return rows;
	}

	private static bool HasTargetComponent(EntityDocument entity)
	{
		for (var i = 0; i < entity.Components.Count; i++)
		{
			if (IsTargetComponent(entity.Components[i]))
			{
				return true;
			}
		}

		return false;
	}

	private static Matrix4x4 GetWorldMatrix(EntityDocument entity, IReadOnlyDictionary<Guid, EntityDocument> entities)
	{
		var world = entity.LocalTransform ?? Matrix4x4.Identity;
		var visited = new HashSet<Guid>
		{
			entity.EntityId
		};
		var parentId = entity.ParentEntityId;
		while (parentId is { } id &&
		       visited.Add(id) &&
		       entities.TryGetValue(id, out var parent))
		{
			world *= parent.LocalTransform ?? Matrix4x4.Identity;
			parentId = parent.ParentEntityId;
		}

		return world;
	}

	private static bool HasTargetTypeName(string? typeName)
	{
		if (string.IsNullOrEmpty(typeName))
		{
			return false;
		}

		var comma = typeName.IndexOf(',');
		var fullName = comma < 0
			? typeName.AsSpan()
			: typeName.AsSpan(0, comma);

		return fullName.Trim().SequenceEqual(TargetTypeName);
	}
}
