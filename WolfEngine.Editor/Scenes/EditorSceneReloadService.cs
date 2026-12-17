using System.Runtime.CompilerServices;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Gameplay;
using WolfEngine.Mathematics;

namespace WolfEngine.Editor;

internal sealed class EditorSceneReloadSnapshot
{
	public required Guid AssetId { get; init; }
	public required string Name { get; init; }
	public required string RelativeAssetPath { get; init; }
	public required Guid GlobalCellId { get; init; }
	public required Cell GlobalCell { get; init; }
	public required Dictionary<Int2, Guid> SpatialCellIds { get; init; }
	public required Dictionary<Int2, Cell> SpatialCells { get; init; }
	public float SpatialCellSizeMeters { get; init; }
	public bool StreamCells { get; init; }
	public int CellStreamingRadius { get; init; }

	/// <summary>
	/// Whether each entity holds its whole state, as Play mode captures it, rather than its prefab overrides. A resolved
	/// snapshot is restored as it is, without reading or merging prefab files, and can't be saved.
	/// </summary>
	public bool IsResolved { get; init; }
}

internal sealed class EditorSceneGameplayReloadSnapshot
{
	public required List<EditorSceneGameplayEntitySnapshot> Entities { get; init; }
}

internal sealed class EditorSceneGameplayEntitySnapshot
{
	public required Guid EntityId { get; init; }
	public required List<SavedComponent> Components { get; init; }
}

internal interface IEditorSceneReloadService
{
	EditorSceneReloadSnapshot Capture(EditorScene scene);

	/// <summary>
	/// Captures <paramref name="scene"/> to start Play mode from: every entity as it is in the world, without working out
	/// how prefab instances differ from their prefabs. Restoring it copies the world rather than rebuilding it from
	/// prefabs. Not for saving, since it records no prefab overrides.
	/// </summary>
	EditorSceneReloadSnapshot CaptureForPlay(EditorScene scene);

	EditorScene Restore(EditorSceneReloadSnapshot snapshot, WorldTag worldTag = WorldTag.Authoring);
	EditorSceneGameplayReloadSnapshot CaptureGameplayComponents(EditorScene scene);
	void RestoreGameplayComponents(EditorScene scene, EditorSceneGameplayReloadSnapshot snapshot);
}

	internal sealed class EditorSceneReloadService : IEditorSceneReloadService
	{
		/// <summary>
		/// Whether each component type is saved with a scene, asked for every component of every entity a capture writes.
		/// Weak, so a gameplay assembly that was rebuilt can still unload.
		/// </summary>
		private static readonly ConditionalWeakTable<Type, StrongBox<bool>> PersistableTypes = new();

		private static readonly IReadOnlyDictionary<Guid, EditorPrefabUtility.PrefabInstanceEntityIdMap> NoPrefabInstanceMaps =
			new Dictionary<Guid, EditorPrefabUtility.PrefabInstanceEntityIdMap>();

		private readonly IProjectTypeResolver _typeResolver;
		private readonly IEditorProjectService? _projectService;
		private readonly CellStreamingService? _streaming;

		/// <param name="streaming">Streams runtime scenes that ask for it. Without it, every cell is restored at once.</param>
		public EditorSceneReloadService(
			IProjectTypeResolver typeResolver,
			IEditorProjectService? projectService = null,
			CellStreamingService? streaming = null)
		{
			_streaming = streaming;
			_typeResolver = typeResolver ?? throw new ArgumentNullException(nameof(typeResolver));
			_projectService = projectService;
		}

	public EditorSceneReloadSnapshot Capture(EditorScene scene)
	{
		return Capture(scene, resolved: false);
	}

	public EditorSceneReloadSnapshot CaptureForPlay(EditorScene scene)
	{
		return Capture(scene, resolved: true);
	}

	private EditorSceneReloadSnapshot Capture(EditorScene scene, bool resolved)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(scene.World);

		var serializedGlobalCell = new Cell
		{
			Entities = []
		};
		var serializedSpatialCells = scene.SpatialCells.ToDictionary(
			entry => entry.Key,
			entry => new Cell
			{
				Entities = []
			});

		var entities = new List<Entity>();
		scene.World.GetAllEntities(entities);
		for (var i = 0; i < entities.Count; i++)
		{
			EnsureEntityId(scene, entities[i]);
		}

		var prefabInstanceMaps = resolved
			? NoPrefabInstanceMaps
			: EditorPrefabUtility.BuildPrefabInstanceEntityIdMaps(scene);
		var prefabSources = new PrefabSourceCache();
		for (var i = 0; i < entities.Count; i++)
		{
			var entity = entities[i];
			var cellKey = scene.EntityCellKeys.TryGetValue(entity, out var storedCellKey)
				? storedCellKey
				: SceneCellKey.Global;
			if (cellKey.IsGlobal == false && serializedSpatialCells.ContainsKey(cellKey.Coordinates) == false)
			{
				cellKey = SceneCellKey.Global;
			}

			var serializedEntity = SerializeEntity(
				scene,
				entity,
				scene.EntityIds[entity],
				resolved ? null : prefabInstanceMaps,
				prefabSources);
			if (cellKey.IsGlobal)
			{
				serializedGlobalCell.Entities.Add(serializedEntity);
			}
			else
			{
				serializedSpatialCells[cellKey.Coordinates].Entities.Add(serializedEntity);
			}
		}

		return new EditorSceneReloadSnapshot
		{
			AssetId = scene.AssetId,
			Name = scene.Name,
			RelativeAssetPath = scene.RelativeAssetPath,
			GlobalCellId = scene.GlobalCellId,
			GlobalCell = serializedGlobalCell,
			SpatialCellIds = new Dictionary<Int2, Guid>(scene.SpatialCellIds),
			SpatialCells = serializedSpatialCells,
			SpatialCellSizeMeters = scene.SpatialCellSizeMeters,
			StreamCells = scene.StreamCells,
			CellStreamingRadius = scene.CellStreamingRadius,
			IsResolved = resolved
		};
	}

	public EditorScene Restore(EditorSceneReloadSnapshot snapshot, WorldTag worldTag = WorldTag.Authoring)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		var scene = new EditorScene
		{
			AssetId = snapshot.AssetId,
			Name = snapshot.Name,
			RelativeAssetPath = snapshot.RelativeAssetPath,
			World = new World(worldTag),
				EntityIcons = new Dictionary<Entity, string>(),
				GlobalCellId = snapshot.GlobalCellId,
				GlobalCell = CloneCell(snapshot.GlobalCell),
				SpatialCellIds = new Dictionary<Int2, Guid>(snapshot.SpatialCellIds),
				SpatialCells = snapshot.SpatialCells.ToDictionary(entry => entry.Key, entry => CloneCell(entry.Value)),
				SpatialCellSizeMeters = snapshot.SpatialCellSizeMeters,
				StreamCells = snapshot.StreamCells,
				CellStreamingRadius = snapshot.CellStreamingRadius,
				EntityCellKeys = new Dictionary<Entity, SceneCellKey>(),
				EntityIds = new Dictionary<Entity, Guid>(),
				EntityPrefabSourcePaths = new Dictionary<Entity, List<SavedPrefabLink>>()
			};

		var loadedCells = new List<(SceneCellKey CellKey, Cell Cell)>
		{
			(SceneCellKey.Global, scene.GlobalCell)
		};

		// Only the game's world streams; the authoring scene always has every cell.
		var streams = _streaming is not null &&
		              worldTag == WorldTag.Game &&
		              SceneManifestDocument.StreamsCells(scene.StreamCells, scene.CellStreamingRadius, scene.SpatialCellSizeMeters);
		if (streams == false)
		{
			foreach (var spatialCell in scene.SpatialCells)
			{
				loadedCells.Add((SceneCellKey.Spatial(spatialCell.Key), spatialCell.Value));
			}
		}

		// A resolved snapshot already holds what merging would give.
		Func<SavedEntity, SavedEntity> merge = static savedEntity => savedEntity;
		if (snapshot.IsResolved == false)
		{
			var prefabInstanceMaps = EditorPrefabUtility.BuildPrefabInstanceEntityIdMaps(
				scene.SpatialCells.Values.Prepend(scene.GlobalCell).SelectMany(cell => cell.Entities));
			var prefabSources = new PrefabSourceCache();
			merge = savedEntity => MergePrefabSourceEntity(savedEntity, prefabInstanceMaps, prefabSources);
		}

		// Creating an entity and applying its state both need it merged; merge each loaded entity once.
		var merged = new Dictionary<Guid, SavedEntity>();
		SavedEntity MergeOnce(SavedEntity savedEntity)
		{
			if (merged.TryGetValue(savedEntity.EntityId, out var mergedEntity) == false)
			{
				mergedEntity = merge(savedEntity);
				merged.Add(savedEntity.EntityId, mergedEntity);
			}

			return mergedEntity;
		}

		var entitiesById = CreateEntities(scene, loadedCells, MergeOnce);

		ApplyEntityState(scene, loadedCells, entitiesById, MergeOnce);
		RestoreHierarchy(scene.World, loadedCells, entitiesById);
		scene.World.SceneId = scene.AssetId;
		EditorSceneEntityTargets.Register(scene);
		if (streams)
		{
			AttachStreamer(scene, entitiesById, merge);
		}

		return scene;
	}

	public EditorSceneGameplayReloadSnapshot CaptureGameplayComponents(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(scene.World);

		var entities = new List<Entity>();
		scene.World.GetAllEntities(entities);
		for (var i = 0; i < entities.Count; i++)
		{
			EnsureEntityId(scene, entities[i]);
		}

		var entitySnapshots = new List<EditorSceneGameplayEntitySnapshot>();
		var gameplayComponentTypes = new HashSet<Type>();
		var componentTypes = new List<Type>();
		for (var i = 0; i < entities.Count; i++)
		{
			var entity = entities[i];
			scene.World.GetComponentTypes(entity, componentTypes);

			List<SavedComponent>? components = null;
			for (var componentIndex = 0; componentIndex < componentTypes.Count; componentIndex++)
			{
				var componentType = componentTypes[componentIndex];
				if (IsGameplayReloadComponentType(componentType) == false)
				{
					continue;
				}

				components ??= [];
				components.Add(SerializeComponent(scene, entity, componentType));
				RuntimeComponentAccessor.Remove(scene.World, entity, componentType);
				gameplayComponentTypes.Add(componentType);
			}

			if (components is null)
			{
				continue;
			}

			entitySnapshots.Add(new EditorSceneGameplayEntitySnapshot
			{
				EntityId = scene.EntityIds[entity],
				Components = components
			});
		}

		foreach (var componentType in gameplayComponentTypes)
		{
			scene.World.RemoveComponentPool(componentType);
		}

		return new EditorSceneGameplayReloadSnapshot
		{
			Entities = entitySnapshots
		};
	}

	public void RestoreGameplayComponents(EditorScene scene, EditorSceneGameplayReloadSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(scene.World);
		ArgumentNullException.ThrowIfNull(snapshot);

		var entitiesById = CreateEntitiesById(scene);
		for (var i = 0; i < snapshot.Entities.Count; i++)
		{
			var entitySnapshot = snapshot.Entities[i];
			if (entitiesById.TryGetValue(entitySnapshot.EntityId, out var entity) == false)
			{
				continue;
			}

			for (var componentIndex = 0; componentIndex < entitySnapshot.Components.Count; componentIndex++)
			{
				ApplyGameplayComponent(scene, entity, entitySnapshot.Components[componentIndex]);
			}
		}
	}

	/// <param name="prefabInstanceMaps">
	/// The scene's prefab instances, to work out the entity's prefab overrides; null to record none, as Play mode does.
	/// </param>
	private SavedEntity SerializeEntity(
		EditorScene scene,
		Entity entity,
		Guid entityId,
		IReadOnlyDictionary<Guid, EditorPrefabUtility.PrefabInstanceEntityIdMap>? prefabInstanceMaps,
		PrefabSourceCache prefabSources)
	{
		var world = scene.World;
		var hasName = world.HasComponent<NameComponent>(entity);
		var savedEntity = new SavedEntity
		{
			EntityId = entityId,
			ParentEntityId = TryGetParentEntityId(scene, entity),
			HasName = hasName,
			Name = hasName
				? world.GetComponent<NameComponent>(entity).Name ?? string.Empty
				: string.Empty,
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

			savedEntity.Components.Add(SerializeComponent(scene, entity, componentType));
		}

			if (prefabInstanceMaps is not null &&
			    _projectService is not null &&
			    EditorPrefabUtility.TryResolvePrefabSourceEntity(_projectService, savedEntity, prefabSources, out var sourceEntity))
			{
				// Both sides have to speak scene ids, or every component holding a reference into the prefab
				// would read as an override.
				if (prefabInstanceMaps.TryGetValue(entityId, out var entityIdMap))
				{
					sourceEntity = EditorPrefabUtility.RemapPrefabSourceEntityReferences(sourceEntity, entityIdMap);
				}

				savedEntity.PrefabOverrides = EditorPrefabUtility.ComputePrefabOverrides(savedEntity, sourceEntity);
				if (EditorPrefabUtility.IsPrefabInstanceRoot(scene, entity))
				{
					savedEntity.PrefabOverrides.LocalTransform = true;
				}
			}

			return savedEntity;
	}

	private SavedComponent SerializeComponent(EditorScene scene, Entity entity, Type componentType)
	{
		return new SavedComponent
		{
			Type = _typeResolver.GetTypeName(componentType),
			TypeId = _typeResolver.GetStableTypeId(componentType),
			Enabled = scene.World.IsComponentEnabled(entity, componentType),
			Data = EditorEntityReferenceUtility.SerializeComponentData(
				scene,
				componentType,
				RuntimeComponentAccessor.ReadBoxed(scene.World, entity, componentType))
		};
	}

	private void ApplyEntityState(
		EditorScene scene,
		List<(SceneCellKey CellKey, Cell Cell)> loadedCells,
		Dictionary<Guid, Entity> entitiesById,
		Func<SavedEntity, SavedEntity> merge)
	{
		for (var i = 0; i < loadedCells.Count; i++)
		{
			var cell = loadedCells[i].Cell;
			for (var entityIndex = 0; entityIndex < cell.Entities.Count; entityIndex++)
			{
					var savedEntity = cell.Entities[entityIndex];
					var entity = entitiesById[savedEntity.EntityId];
					var mergedEntity = merge(savedEntity);
					scene.World.SetEnabled(entity, mergedEntity.Enabled);
					for (var componentIndex = 0; componentIndex < mergedEntity.Components.Count; componentIndex++)
					{
						ApplyComponent(
							scene.World,
							entity,
							mergedEntity.Components[componentIndex],
							id => entitiesById.TryGetValue(id, out var reference) ? reference : null);
					}
				}
			}
	}

	private void AttachStreamer(
		EditorScene scene,
		IReadOnlyDictionary<Guid, Entity> globalEntities,
		Func<SavedEntity, SavedEntity> merge)
	{
		var source = new EditorCellSource(
			this,
			scene,
			globalEntities,
			merge);
		var cells = new List<StreamingCell>();
		foreach (var coordinates in scene.SpatialCells.Keys)
		{
			// A cell that was never saved has no id yet, and the streamer forgets targets by their cell's id.
			var cellId = scene.SpatialCellIds.TryGetValue(coordinates, out var savedId) && savedId != Guid.Empty
				? savedId
				: Guid.NewGuid();
			cells.Add(new StreamingCell(coordinates.X, coordinates.Y, cellId));
		}

		var streamer = new CellStreamer(
			scene.World,
			scene.AssetId,
			cells,
			scene.SpatialCellSizeMeters,
			scene.CellStreamingRadius,
			source);
		_streaming!.Attach(scene.World, streamer);
	}

	internal void ApplyComponent(
		World world,
		Entity entity,
		SavedComponent component,
		Func<Guid, Entity?> entityResolver)
	{
		if (TryResolveComponentType(component, out var componentType) == false || IsPersistableComponentType(componentType) == false)
		{
			return;
		}

		var deserialized = EditorEntityReferenceUtility.DeserializeValue(component.Data, componentType, entityResolver)
		                   ?? ProjectTypeStateTransferUtility.CreateDefaultValue(componentType);
		RuntimeComponentAccessor.WriteBoxed(world, entity, componentType, deserialized);
		world.SetComponentEnabled(entity, componentType, component.Enabled);
	}

	private void ApplyGameplayComponent(EditorScene scene, Entity entity, SavedComponent component)
	{
		if (TryResolveComponentType(component, out var componentType) == false ||
		    IsGameplayReloadComponentType(componentType) == false)
		{
			return;
		}

		var deserialized = EditorEntityReferenceUtility.DeserializeComponentData(scene, component.Data, componentType)
		                   ?? ProjectTypeStateTransferUtility.CreateDefaultValue(componentType);
		RuntimeComponentAccessor.WriteBoxed(scene.World, entity, componentType, deserialized);
		scene.World.SetComponentEnabled(entity, componentType, component.Enabled);
	}

	private bool TryResolveComponentType(SavedComponent component, out Type componentType)
	{
		if (_typeResolver.TryResolveStableTypeId(component.TypeId, out componentType))
		{
			return true;
		}

		if (_typeResolver.TryResolveType(component.Type, out componentType))
		{
			return true;
		}

		return ProjectTypeResolverUtility.TryResolveFromLoadedAssemblies(component.Type, out componentType);
	}

	private static Dictionary<Guid, Entity> CreateEntities(
		EditorScene scene,
		List<(SceneCellKey CellKey, Cell Cell)> loadedCells,
		Func<SavedEntity, SavedEntity> merge)
	{
		var entitiesById = new Dictionary<Guid, Entity>();
		for (var i = 0; i < loadedCells.Count; i++)
		{
			var (cellKey, cell) = loadedCells[i];
			for (var entityIndex = 0; entityIndex < cell.Entities.Count; entityIndex++)
			{
				var savedEntity = cell.Entities[entityIndex];
					var mergedEntity = merge(savedEntity);
					var entity = CreateEntity(scene.World, mergedEntity);
					entitiesById[savedEntity.EntityId] = entity;
					RecordEntity(scene, entity, savedEntity, cellKey);
			}
		}

		return entitiesById;
	}

	/// <summary>Records what the editor knows about an entity besides its components.</summary>
	internal static void RecordEntity(EditorScene scene, Entity entity, SavedEntity savedEntity, SceneCellKey cellKey)
	{
		scene.EntityIds[entity] = savedEntity.EntityId;
		scene.EntityCellKeys[entity] = cellKey;
		if (savedEntity.PrefabSourcePath.Count > 0)
		{
			scene.EntityPrefabSourcePaths[entity] = EditorPrefabUtility.ClonePrefabSourcePath(savedEntity.PrefabSourcePath);
		}

		if (string.IsNullOrWhiteSpace(savedEntity.Icon) == false)
		{
			scene.EntityIcons[entity] = savedEntity.Icon;
		}
	}

	private static Dictionary<Guid, Entity> CreateEntitiesById(EditorScene scene)
	{
		var entitiesById = new Dictionary<Guid, Entity>(scene.EntityIds.Count);
		foreach (var entry in scene.EntityIds)
		{
			if (entry.Value == Guid.Empty || scene.World.IsAlive(entry.Key) == false)
			{
				continue;
			}

			entitiesById[entry.Value] = entry.Key;
		}

		return entitiesById;
	}

	private static void RestoreHierarchy(World world, List<(SceneCellKey CellKey, Cell Cell)> loadedCells, Dictionary<Guid, Entity> entitiesById)
	{
		for (var i = 0; i < loadedCells.Count; i++)
		{
			var cell = loadedCells[i].Cell;
			for (var entityIndex = 0; entityIndex < cell.Entities.Count; entityIndex++)
			{
				var savedEntity = cell.Entities[entityIndex];
				if (savedEntity.ParentEntityId is not { } parentEntityId || entitiesById.TryGetValue(parentEntityId, out var parent) == false)
				{
					continue;
				}

				world.SetParent(entitiesById[savedEntity.EntityId], parent);
			}
		}
	}

	private static Guid? TryGetParentEntityId(EditorScene scene, Entity entity)
	{
		if (scene.World.HasComponent<Parent>(entity) == false)
		{
			return null;
		}

		var parent = scene.World.GetComponent<Parent>(entity).Value;
		return scene.EntityIds.TryGetValue(parent, out var parentId) && parentId != Guid.Empty
			? parentId
			: null;
	}

	private static bool IsPersistableComponentType(Type componentType)
	{
		return PersistableTypes.GetValue(
			componentType,
			static type => new StrongBox<bool>(ComputeIsPersistableComponentType(type))).Value;
	}

	private static bool ComputeIsPersistableComponentType(Type componentType)
	{
		return componentType == typeof(NameComponent) == false
		       && componentType.IsValueType
		       && typeof(IEntityComponent).IsAssignableFrom(componentType)
		       && Attribute.IsDefined(componentType, typeof(NotSerializedAttribute)) == false
		       && Attribute.IsDefined(componentType, typeof(ExcludeFromEditorAttribute)) == false
		       && Attribute.IsDefined(componentType, typeof(EditorOnlyAttribute)) == false;
	}

	private static bool IsGameplayReloadComponentType(Type componentType)
	{
		return IsPersistableComponentType(componentType) &&
		       ProjectTypeResolverUtility.IsGameplayType(componentType);
	}

	private static void EnsureEntityId(EditorScene scene, Entity entity)
	{
		if (scene.EntityIds.TryGetValue(entity, out var entityId) && entityId != Guid.Empty)
		{
			return;
		}

		scene.EntityIds[entity] = Guid.NewGuid();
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

	/// <summary>Gives <paramref name="entity"/> the name and transform <paramref name="savedEntity"/> has.</summary>
	internal static void InitializeEntity(World world, Entity entity, SavedEntity savedEntity)
	{
		if (savedEntity.HasName)
		{
			world.AddComponent(entity, new NameComponent { Name = savedEntity.Name });
		}

		if (savedEntity.LocalTransform is { } transform)
		{
			world.AddTransform(entity, transform);
		}
	}

	private static Cell CloneCell(Cell source)
	{
		return new Cell
		{
			Entities = source.Entities.Select(CloneEntity).ToList()
		};
	}

	private static SavedEntity CloneEntity(SavedEntity source)
	{
		return EditorPrefabUtility.CloneEntity(source);
	}

	private SavedEntity MergePrefabSourceEntity(
		SavedEntity savedEntity,
		IReadOnlyDictionary<Guid, EditorPrefabUtility.PrefabInstanceEntityIdMap> prefabInstanceMaps,
		PrefabSourceCache prefabSources)
	{
		if (_projectService is null ||
		    EditorPrefabUtility.TryResolvePrefabSourceEntity(_projectService, savedEntity, prefabSources, out var sourceEntity) == false)
		{
			return savedEntity;
		}

		// The prefab addresses its own entities; this instance knows them by its own persistent ids.
		if (prefabInstanceMaps.TryGetValue(savedEntity.EntityId, out var entityIdMap))
		{
			sourceEntity = EditorPrefabUtility.RemapPrefabSourceEntityReferences(sourceEntity, entityIdMap);
		}

		return EditorPrefabUtility.MergePrefabSourceEntity(savedEntity, sourceEntity);
	}
}
