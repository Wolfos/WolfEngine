using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;

namespace WolfEngine.Editor;

internal readonly record struct SceneComponentSnapshot(
	Guid EntityId,
	string ComponentType,
	string ComponentTypeId,
	JsonElement Data,
	bool Enabled = true);

internal readonly record struct DeletedEntitySnapshot(
	SceneCellKey CellKey,
	SavedEntity Entity);

internal interface IEditorSceneSnapshotService
{
	SceneComponentSnapshot CaptureComponent(EditorScene scene, Entity entity, Type componentType);
	IReadOnlyList<DeletedEntitySnapshot> CaptureDeletedEntities(EditorScene scene, IReadOnlyList<Entity> entities);
	void ApplyComponentSnapshots(EditorScene scene, IReadOnlyList<SceneComponentSnapshot> snapshots);
	void RemoveComponents(EditorScene scene, IReadOnlyList<SceneComponentSnapshot> snapshots);
	void RestoreDeletedEntities(EditorScene scene, IReadOnlyList<DeletedEntitySnapshot> deletedEntities);
	void DeleteEntitiesByPersistentIds(EditorScene scene, IReadOnlyList<Guid> entityIds);
	Guid EnsurePersistentEntityId(EditorScene scene, Entity entity);
}

internal sealed class EditorSceneSnapshotService : IEditorSceneSnapshotService
{
	private readonly IProjectTypeResolver _typeResolver;

	public EditorSceneSnapshotService(IProjectTypeResolver typeResolver)
	{
		_typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
	}

	public SceneComponentSnapshot CaptureComponent(EditorScene scene, Entity entity, Type componentType)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(componentType);
		var entityId = EnsurePersistentEntityId(scene, entity);
		var data = componentType == typeof(LocalTransform)
			? JsonSerializer.SerializeToElement(scene.World.GetComponent<LocalTransform>(entity).GetTransform(), AssetJson.SerializerOptions)
			: EditorEntityReferenceUtility.SerializeComponentData(
				scene,
				componentType,
				RuntimeComponentAccessor.ReadBoxed(scene.World, entity, componentType));

		return new SceneComponentSnapshot(
			entityId,
			_typeResolver.GetTypeName(componentType),
			_typeResolver.GetStableTypeId(componentType),
			data.Clone(),
			scene.World.IsComponentEnabled(entity, componentType));
	}

	public IReadOnlyList<DeletedEntitySnapshot> CaptureDeletedEntities(EditorScene scene, IReadOnlyList<Entity> entities)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(entities);

		var snapshots = new List<DeletedEntitySnapshot>(entities.Count);
		for (var i = 0; i < entities.Count; i++)
		{
			var entity = entities[i];
			if (scene.World.IsAlive(entity) == false)
			{
				continue;
			}

			var entityId = EnsurePersistentEntityId(scene, entity);
			var cellKey = scene.EntityCellKeys.TryGetValue(entity, out var storedCellKey)
				? storedCellKey
				: SceneCellKey.Global;
			snapshots.Add(new DeletedEntitySnapshot(cellKey, SerializeEntity(scene, entity, entityId)));
		}

		return snapshots;
	}

	public void ApplyComponentSnapshots(EditorScene scene, IReadOnlyList<SceneComponentSnapshot> snapshots)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(snapshots);

		for (var i = 0; i < snapshots.Count; i++)
		{
			var snapshot = snapshots[i];
			if (TryFindEntity(scene, snapshot.EntityId, out var entity) == false ||
			    TryResolveComponentType(snapshot, out var componentType) == false)
			{
				continue;
			}

			if (componentType == typeof(LocalTransform))
			{
				var transform = snapshot.Data.Deserialize<Matrix4x4>(AssetJson.SerializerOptions);
				ApplyLocalTransform(scene.World, entity, transform);
				continue;
			}

			var componentValue = EditorEntityReferenceUtility.DeserializeComponentData(scene, snapshot.Data, componentType)
			                   ?? ProjectTypeStateTransferUtility.CreateDefaultValue(componentType);
			RuntimeComponentAccessor.WriteBoxed(scene.World, entity, componentType, componentValue);
			scene.World.SetComponentEnabled(entity, componentType, snapshot.Enabled);
		}
	}

	public void RemoveComponents(EditorScene scene, IReadOnlyList<SceneComponentSnapshot> snapshots)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(snapshots);

		for (var i = 0; i < snapshots.Count; i++)
		{
			var snapshot = snapshots[i];
			if (TryFindEntity(scene, snapshot.EntityId, out var entity) == false ||
			    TryResolveComponentType(snapshot, out var componentType) == false)
			{
				continue;
			}

			RuntimeComponentAccessor.Remove(scene.World, entity, componentType);
		}
	}

	public void RestoreDeletedEntities(EditorScene scene, IReadOnlyList<DeletedEntitySnapshot> deletedEntities)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(deletedEntities);

		var entitiesById = new Dictionary<Guid, Entity>(deletedEntities.Count);
		// Parents outside the restored batch remain in the scene. Index them once so
		// restoring a subtree can reconnect its root without scanning the scene per entity.
		foreach (var (entity, entityId) in scene.EntityIds)
		{
			if (entityId != Guid.Empty && scene.World.IsAlive(entity))
			{
				entitiesById[entityId] = entity;
			}
		}

		var restoredEntities = new List<(Entity Entity, SavedEntity Saved)>(deletedEntities.Count);

		// Create and register every entity before restoring any component, so entity
		// references between entities in the same batch can resolve their persistent ids.
		for (var i = 0; i < deletedEntities.Count; i++)
		{
			var snapshot = deletedEntities[i];
			if (snapshot.Entity.EntityId == Guid.Empty)
			{
				continue;
			}

			if (entitiesById.ContainsKey(snapshot.Entity.EntityId))
			{
				continue;
			}

			var entity = CreateEntity(scene.World, snapshot.Entity);
			scene.EntityIds[entity] = snapshot.Entity.EntityId;
			scene.EntityCellKeys[entity] = snapshot.CellKey;
			if (snapshot.Entity.PrefabSourcePath.Count > 0)
			{
				scene.EntityPrefabSourcePaths[entity] = EditorPrefabUtility.ClonePrefabSourcePath(snapshot.Entity.PrefabSourcePath);
			}

			if (string.IsNullOrWhiteSpace(snapshot.Entity.Icon) == false)
			{
				scene.EntityIcons[entity] = snapshot.Entity.Icon;
			}

			scene.World.SetEnabled(entity, snapshot.Entity.Enabled);
			entitiesById[snapshot.Entity.EntityId] = entity;
			restoredEntities.Add((entity, snapshot.Entity));
		}

		for (var i = 0; i < restoredEntities.Count; i++)
		{
			var (entity, saved) = restoredEntities[i];
			for (var componentIndex = 0; componentIndex < saved.Components.Count; componentIndex++)
			{
				ApplySavedComponent(scene, entity, saved.Components[componentIndex]);
			}
		}

		for (var i = 0; i < deletedEntities.Count; i++)
		{
			var snapshot = deletedEntities[i];
			if (snapshot.Entity.ParentEntityId is not { } parentEntityId ||
			    entitiesById.TryGetValue(snapshot.Entity.EntityId, out var entity) == false ||
			    entitiesById.TryGetValue(parentEntityId, out var parent) == false)
			{
				continue;
			}

			scene.World.SetParent(entity, parent);
		}
	}

	public void DeleteEntitiesByPersistentIds(EditorScene scene, IReadOnlyList<Guid> entityIds)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(entityIds);

		for (var i = 0; i < entityIds.Count; i++)
		{
			if (TryFindEntity(scene, entityIds[i], out var entity) == false)
			{
				continue;
			}

			DeleteEntity(scene, entity);
		}
	}

	public Guid EnsurePersistentEntityId(EditorScene scene, Entity entity)
	{
		ArgumentNullException.ThrowIfNull(scene);
		if (scene.EntityIds.TryGetValue(entity, out var entityId) && entityId != Guid.Empty)
		{
			return entityId;
		}

		entityId = Guid.NewGuid();
		scene.EntityIds[entity] = entityId;
		return entityId;
	}

	private SavedEntity SerializeEntity(EditorScene scene, Entity entity, Guid entityId)
	{
		var world = scene.World;
		var hasName = world.HasComponent<NameComponent>(entity);
		var savedEntity = new SavedEntity
		{
			EntityId = entityId,
			ParentEntityId = TryGetParentEntityId(scene, entity),
			HasName = hasName,
			Name = hasName ? world.GetComponent<NameComponent>(entity).Name ?? string.Empty : string.Empty,
			Enabled = world.IsEnabled(entity),
				Icon = scene.EntityIcons.TryGetValue(entity, out var iconName) ? iconName : string.Empty,
				LocalTransform = world.HasComponent<LocalTransform>(entity)
					? world.GetComponent<LocalTransform>(entity).GetTransform()
					: null,
				PrefabSourcePath = scene.EntityPrefabSourcePaths.TryGetValue(entity, out var prefabSourcePath)
					? EditorPrefabUtility.ClonePrefabSourcePath(prefabSourcePath)
					: [],
				Components = []
			};

		var componentTypes = new List<Type>();
		world.GetComponentTypes(entity, componentTypes);
		for (var i = 0; i < componentTypes.Count; i++)
		{
			var componentType = componentTypes[i];
			if (IsPersistableComponentType(componentType) == false)
			{
				continue;
			}

			savedEntity.Components.Add(new SavedComponent
			{
				Type = _typeResolver.GetTypeName(componentType),
				TypeId = _typeResolver.GetStableTypeId(componentType),
				Enabled = world.IsComponentEnabled(entity, componentType),
				Data = EditorEntityReferenceUtility.SerializeComponentData(
					scene,
					componentType,
					RuntimeComponentAccessor.ReadBoxed(world, entity, componentType))
			});
		}

		return CloneEntity(savedEntity);
	}

	private void ApplySavedComponent(EditorScene scene, Entity entity, SavedComponent component)
	{
		if (TryResolveComponentType(component.Type, component.TypeId, out var componentType) == false ||
		    IsPersistableComponentType(componentType) == false)
		{
			return;
		}

		var componentValue = EditorEntityReferenceUtility.DeserializeComponentData(scene, component.Data, componentType)
		                   ?? ProjectTypeStateTransferUtility.CreateDefaultValue(componentType);
		RuntimeComponentAccessor.WriteBoxed(scene.World, entity, componentType, componentValue);
		scene.World.SetComponentEnabled(entity, componentType, component.Enabled);
	}

	private bool TryResolveComponentType(SceneComponentSnapshot snapshot, out Type componentType)
	{
		return TryResolveComponentType(snapshot.ComponentType, snapshot.ComponentTypeId, out componentType);
	}

	private bool TryResolveComponentType(string typeName, string typeId, out Type componentType)
	{
		if (_typeResolver.TryResolveStableTypeId(typeId, out componentType))
		{
			return true;
		}

		if (_typeResolver.TryResolveType(typeName, out componentType))
		{
			return true;
		}

		return ProjectTypeResolverUtility.TryResolveFromLoadedAssemblies(typeName, out componentType);
	}

	private static bool TryFindEntity(EditorScene scene, Guid entityId, out Entity entity)
	{
		foreach (var entry in scene.EntityIds)
		{
			if (entry.Value == entityId && scene.World.IsAlive(entry.Key))
			{
				entity = entry.Key;
				return true;
			}
		}

		entity = default;
		return false;
	}

	private Guid? TryGetParentEntityId(EditorScene scene, Entity entity)
	{
		if (scene.World.HasComponent<Parent>(entity) == false)
		{
			return null;
		}

		var parent = scene.World.GetComponent<Parent>(entity).Value;
		return scene.World.IsAlive(parent)
			? EnsurePersistentEntityId(scene, parent)
			: null;
	}

	private static void ApplyLocalTransform(World world, Entity entity, Matrix4x4 transform)
	{
		if (world.HasComponent<LocalTransform>(entity) == false)
		{
			world.AddTransform(entity, transform);
			return;
		}

		Matrix4x4.Decompose(transform, out var scale, out var rotation, out var position);
		world.SetLocalPosition(entity, position);
		world.SetLocalRotation(entity, rotation);
		world.SetLocalScale(entity, scale);
	}

	private static bool IsPersistableComponentType(Type componentType)
	{
		return componentType == typeof(NameComponent) == false
		       && componentType.IsValueType
		       && typeof(IEntityComponent).IsAssignableFrom(componentType)
		       && Attribute.IsDefined(componentType, typeof(NotSerializedAttribute)) == false
		       && Attribute.IsDefined(componentType, typeof(ExcludeFromEditorAttribute)) == false
		       && Attribute.IsDefined(componentType, typeof(EditorOnlyAttribute)) == false;
	}

	private static Entity CreateEntity(World world, SavedEntity savedEntity)
	{
		if (savedEntity.HasName && savedEntity.LocalTransform is { } transformWithName)
		{
			return world.CreateEntity(savedEntity.Name, transformWithName);
		}

		if (savedEntity.HasName)
		{
			return world.CreateEntity(savedEntity.Name);
		}

		var entity = world.CreateEntity();
		if (savedEntity.LocalTransform is { } transform)
		{
			world.AddTransform(entity, transform);
		}

		return entity;
	}

	private static void DeleteEntity(EditorScene scene, Entity entity)
	{
		if (scene.World.IsAlive(entity) == false)
		{
			return;
		}

		var entities = new List<Entity>();
		CollectEntitySubtree(entity, scene.World, entities);
		scene.World.DestroyEntity(entity);
		for (var i = 0; i < entities.Count; i++)
		{
				var deletedEntity = entities[i];
				scene.EntityIcons.Remove(deletedEntity);
				scene.EntityCellKeys.Remove(deletedEntity);
				scene.EntityIds.Remove(deletedEntity);
				scene.EntityPrefabSourcePaths.Remove(deletedEntity);
			}

		if (EditorGui.HasSelectedEntity && entities.Contains(EditorGui.SelectedEntity))
		{
			EditorGui.ClearEntitySelection();
		}
	}

	private static void CollectEntitySubtree(Entity entity, World world, List<Entity> entities)
	{
		entities.Add(entity);
		if (world.HasComponent<Children>(entity) == false)
		{
			return;
		}

		var child = world.GetComponent<Children>(entity).First;
		while (child.IsValid)
		{
			var next = world.HasComponent<Sibling>(child)
				? world.GetComponent<Sibling>(child).Next
				: default;
			CollectEntitySubtree(child, world, entities);
			child = next;
		}
	}

	private static SavedEntity CloneEntity(SavedEntity source)
	{
		return EditorPrefabUtility.CloneEntity(source);
	}
}
