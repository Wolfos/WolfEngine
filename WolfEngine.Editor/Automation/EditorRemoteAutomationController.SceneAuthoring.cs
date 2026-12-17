using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Editor.Automation;

/// <param name="ChangedEntityNames">Names of the entities whose enabled state changed.</param>
/// <param name="UnchangedEntityNames">Names of the matched entities that already had the requested state.</param>
/// <param name="MissingChildNames">Requested child names that matched no descendant.</param>
internal sealed record EntityEnabledResult(
	IReadOnlyList<string> ChangedEntityNames,
	IReadOnlyList<string> UnchangedEntityNames,
	IReadOnlyList<string> MissingChildNames,
	long EditorFrameSequence);

internal sealed record ComponentEnabledResult(
	string ComponentType,
	IReadOnlyList<string> ChangedEntityNames,
	IReadOnlyList<string> UnchangedEntityNames,
	long EditorFrameSequence);

internal sealed record SceneSaveResult(
	string ScenePath,
	Guid SceneAssetId,
	long EditorFrameSequence);

/// <summary>
/// Scene building through the same scene-authoring paths as the editor's hierarchy, inspector and File menu: place
/// prefabs, move entities, switch them on and off, add components and save the scene.
/// </summary>
internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>
	/// Places a prefab from the project's asset catalog, mounted assets included, through scene authoring, the way
	/// dragging it from the Assets window does.
	/// </summary>
	public Task<InstantiatedModelResult> InstantiatePrefabAsync(
		string prefabPath,
		Vector3? spawnPosition,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var prefab = ResolveCatalogAsset(prefabPath, AssetType.Prefab, "prefab_path");
			var scene = _playSession.ActiveScene;
			var placed = _sceneAuthoring.Instantiate(scene, prefab.Id, spawnPosition);
			ThrowIfRefused(placed.RefusalReason);

			return SummarizePlacement(scene, prefab, placed.Value, uniformScale: 1.0f);
		}, cancellationToken);

	/// <summary>
	/// Enables or disables an entity, or, given <paramref name="childNames"/>, the descendants of the entity with
	/// those names, as one scene-authoring edit each. Modular characters keep every part as a disabled child, so
	/// this is how a set of parts is switched on by name.
	/// </summary>
	public Task<EntityEnabledResult> SetEntityEnabledAsync(
		Guid entityId,
		bool enabled,
		IReadOnlyList<string>? childNames,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _playSession.ActiveScene;
			var world = scene.World;
			var root = GetActiveSceneEntity(scene, entityId);
			var targets = new List<Entity>();
			var missing = new List<string>();
			if (childNames is null || childNames.Count == 0)
			{
				targets.Add(root);
			}
			else
			{
				var descendants = new List<Entity>();
				CollectDescendants(world, root, descendants);
				foreach (var childName in childNames)
				{
					var matches = descendants
						.Where(descendant => GetEntityName(world, descendant) == childName)
						.ToList();
					if (matches.Count == 0)
					{
						missing.Add(childName);
						continue;
					}

					targets.AddRange(matches);
				}
			}

			var changed = new List<string>();
			var unchanged = new List<string>();
			foreach (var target in targets)
			{
				if (world.IsEnabled(target) == enabled)
				{
					unchanged.Add(GetEntityName(world, target));
					continue;
				}

				ThrowIfRefused(_sceneAuthoring.SetEnabled(scene, target, enabled).RefusalReason);
				changed.Add(GetEntityName(world, target));
			}

			return new EntityEnabledResult(changed, unchanged, missing, _editorFrameCoordinator.CompletedSequence);
		}, cancellationToken);

	/// <summary>
	/// Switches a component on or off through scene authoring, the way the checkbox in the Components window's
	/// component header does: one undo step in the authoring scene, unrecorded in Play mode. The component is
	/// matched among the entity's own components by type name or full type name. With
	/// <paramref name="includeDescendants"/> every descendant that has the component changes too, such as the
	/// renderers under a prefab instance.
	/// </summary>
	public Task<ComponentEnabledResult> SetComponentEnabledAsync(
		Guid entityId,
		string component,
		bool enabled,
		bool includeDescendants,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (string.IsNullOrWhiteSpace(component))
			{
				throw new InvalidOperationException("component is required.");
			}

			var scene = _playSession.ActiveScene;
			var world = scene.World;
			var root = GetActiveSceneEntity(scene, entityId);
			var candidates = new List<Entity> { root };
			if (includeDescendants)
			{
				CollectDescendants(world, root, candidates);
			}

			Type? componentType = null;
			var componentTypes = new List<Type>();
			var targets = new List<Entity>();
			foreach (var candidate in candidates)
			{
				componentTypes.Clear();
				world.GetComponentTypes(candidate, componentTypes);
				var match = componentTypes.FirstOrDefault(type =>
					string.Equals(type.Name, component, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(type.FullName, component, StringComparison.Ordinal));
				if (match is null)
				{
					continue;
				}

				componentType ??= match;
				if (match == componentType)
				{
					targets.Add(candidate);
				}
			}

			if (componentType is null)
			{
				componentTypes.Clear();
				world.GetComponentTypes(root, componentTypes);
				var available = string.Join(", ", componentTypes.Select(type => type.Name));
				throw new InvalidOperationException(
					$"No {component} found on '{GetEntityName(world, root)}'{(includeDescendants ? " or its descendants" : string.Empty)}. Its components: {available}");
			}

			var changed = new List<string>();
			var unchanged = new List<string>();
			var toChange = new List<Entity>();
			foreach (var target in targets)
			{
				if (world.IsComponentEnabled(target, componentType) == enabled)
				{
					unchanged.Add(GetEntityName(world, target));
					continue;
				}

				toChange.Add(target);
				changed.Add(GetEntityName(world, target));
			}

			if (toChange.Count > 0)
			{
				ThrowIfRefused(_sceneAuthoring.SetComponentEnabled(scene, toChange, componentType, enabled).RefusalReason);
			}

			return new ComponentEnabledResult(
				componentType.FullName ?? componentType.Name,
				changed,
				unchanged,
				_editorFrameCoordinator.CompletedSequence);
		}, cancellationToken);

	/// <inheritdoc cref="SetEntityRotationAsync"/>
	public Task SetEntityPositionAsync(Guid entityId, Vector3 worldPosition, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _playSession.ActiveScene;
			var entity = GetActiveSceneEntity(scene, entityId);
			var edit = _sceneAuthoring.BeginTransformEdit(scene, [entity]);
			edit.SetWorldPosition(entity, worldPosition);
			edit.Commit();
		}, cancellationToken);

	/// <summary>
	/// Adds a component with its default values through scene authoring, the way the Components window's Add
	/// Component menu does. The type is found among the same addable component types, by display name, qualified
	/// display name or full type name.
	/// </summary>
	public Task<string> AddComponentAsync(Guid entityId, string componentType, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (string.IsNullOrWhiteSpace(componentType))
			{
				throw new InvalidOperationException("component_type is required.");
			}

			var componentTypes = _projectTypeCatalog.GetComponentTypes();
			var matches = componentTypes
				.Where(descriptor =>
					string.Equals(descriptor.DisplayName, componentType, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(descriptor.QualifiedDisplayName, componentType, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(descriptor.Type.FullName, componentType, StringComparison.Ordinal))
				.ToList();
			if (matches.Count == 0)
			{
				var available = string.Join(", ", componentTypes.Select(descriptor => descriptor.QualifiedDisplayName));
				throw new InvalidOperationException(
					$"No component type matches '{componentType}'. Available component types: {available}");
			}

			if (matches.Count > 1)
			{
				var candidates = string.Join(", ", matches.Select(descriptor => descriptor.Type.FullName));
				throw new InvalidOperationException(
					$"'{componentType}' matches several component types; use a full type name: {candidates}");
			}

			var scene = _playSession.ActiveScene;
			var entity = GetActiveSceneEntity(scene, entityId);
			var type = matches[0].Type;
			ThrowIfRefused(_sceneAuthoring.AddComponent(scene, entity, type).RefusalReason);

			return type.FullName ?? type.Name;
		}, cancellationToken);

	/// <summary>
	/// Saves the authoring scene through the File menu's Save Scene path. A scene that has never been saved needs
	/// <paramref name="scenePath"/>, which stands in for the Save New Scene dialog; a saved scene keeps its path.
	/// </summary>
	public Task<SceneSaveResult> SaveSceneAsync(string? scenePath, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.IsActive)
			{
				throw new InvalidOperationException("Stop Play mode before saving the scene.");
			}

			var scene = _sceneWorkspace.CurrentScene;
			if (string.IsNullOrWhiteSpace(scenePath) == false)
			{
				AssignNewScenePath(scene, scenePath);
			}
			else if (string.IsNullOrWhiteSpace(scene.RelativeAssetPath))
			{
				throw new InvalidOperationException("The scene has never been saved; scene_path is required.");
			}

			if (_commandService.SaveScene() == false)
			{
				throw new InvalidOperationException(
					"The editor did not save the scene; see its notifications for the reason.");
			}

			return new SceneSaveResult(
				_sceneWorkspace.CurrentScene.RelativeAssetPath,
				_sceneWorkspace.CurrentScene.AssetId,
				_editorFrameCoordinator.CompletedSequence);
		}, cancellationToken);

	private void AssignNewScenePath(EditorScene scene, string scenePath)
	{
		if (string.IsNullOrWhiteSpace(scene.RelativeAssetPath) == false)
		{
			throw new InvalidOperationException(
				$"The scene is already saved as '{scene.RelativeAssetPath}'; omit scene_path to save it there.");
		}

		var relativeScenePath = GetProjectRelativePath(scenePath, "scene_path");
		if (relativeScenePath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new InvalidOperationException("scene_path must be inside the project's Assets folder.");
		}

		if (relativeScenePath.EndsWith(EditorSceneAssetFile.FileExtension, StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new InvalidOperationException($"scene_path must end with '{EditorSceneAssetFile.FileExtension}'.");
		}

		var fileName = Path.GetFileName(relativeScenePath);
		scene.RelativeAssetPath = relativeScenePath;
		scene.Name = fileName[..^EditorSceneAssetFile.FileExtension.Length];
	}

	private AssetDatabaseEntry ResolveCatalogAsset(string assetPath, AssetType type, string parameterName)
	{
		if (string.IsNullOrWhiteSpace(assetPath))
		{
			throw new InvalidOperationException($"{parameterName} is required.");
		}

		var relativePath = Normalize(assetPath);
		if (Path.IsPathRooted(assetPath))
		{
			relativePath = GetProjectRelativePath(assetPath, parameterName);
		}

		var asset = _projectService.CurrentAssetCatalog.Assets
			.Select(mountedAsset => mountedAsset.Asset)
			.FirstOrDefault(candidate =>
				candidate.Type == type &&
				(string.Equals(Normalize(candidate.RelativeSourcePath), relativePath, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(Normalize(candidate.RelativeAssetPath), relativePath, StringComparison.OrdinalIgnoreCase)));
		return asset ?? throw new InvalidOperationException(
			$"No {type} asset at '{assetPath}' in the open project's asset catalog.");
	}

	private string GetProjectRelativePath(string path, string parameterName)
	{
		var fullProjectPath = Path.GetFullPath(_projectPath);
		var fullPath = Path.GetFullPath(Path.IsPathRooted(path)
			? path
			: Path.Combine(fullProjectPath, path));
		var relativePath = Normalize(Path.GetRelativePath(fullProjectPath, fullPath));
		if (relativePath.Equals("..", StringComparison.Ordinal) ||
			relativePath.StartsWith("../", StringComparison.Ordinal) ||
			Path.IsPathRooted(relativePath))
		{
			throw new InvalidOperationException($"{parameterName} must be inside the open project.");
		}

		return relativePath;
	}

	private InstantiatedModelResult SummarizePlacement(
		EditorScene scene,
		AssetDatabaseEntry asset,
		InstantiatedEntities placed,
		float uniformScale)
	{
		var world = scene.World;
		var rootEntity = placed.Root;
		if (Math.Abs(uniformScale - 1.0f) > float.Epsilon)
		{
			var edit = _sceneAuthoring.BeginTransformEdit(scene, [rootEntity]);
			edit.SetLocalScale(rootEntity, new Vector3(uniformScale, uniformScale, uniformScale));
			edit.Commit();
		}

		var skinnedMeshRendererCount = 0;
		var animatorCount = 0;
		var meshLodLevelCounts = new List<int>();
		foreach (var entity in placed.Entities)
		{
			if (world.HasComponent<SkinnedMeshRenderer>(entity))
			{
				skinnedMeshRendererCount++;
			}

			if (world.HasComponent<Animator>(entity))
			{
				animatorCount++;
			}

			if (world.HasComponent<MeshRenderer>(entity))
			{
				var meshRenderer = world.GetComponent<MeshRenderer>(entity);
				meshRenderer.TryValidate();
				meshLodLevelCounts.Add(meshRenderer.Mesh?.LodLevelCount ?? 0);
			}
		}

		return new InstantiatedModelResult(
			asset.Name,
			asset.Id,
			scene.EntityIds[rootEntity],
			skinnedMeshRendererCount,
			animatorCount,
			_editorFrameCoordinator.CompletedSequence,
			meshLodLevelCounts.Count,
			meshLodLevelCounts);
	}

	private static void CollectDescendants(World world, Entity entity, List<Entity> descendants)
	{
		if (world.HasComponent<Children>(entity) == false)
		{
			return;
		}

		var child = world.GetComponent<Children>(entity).First;
		while (child.IsValid)
		{
			descendants.Add(child);
			CollectDescendants(world, child, descendants);
			child = world.HasComponent<Sibling>(child)
				? world.GetComponent<Sibling>(child).Next
				: default;
		}
	}

	private static string GetEntityName(World world, Entity entity) =>
		world.HasComponent<NameComponent>(entity)
			? world.GetComponent<NameComponent>(entity).Name
			: string.Empty;
}
