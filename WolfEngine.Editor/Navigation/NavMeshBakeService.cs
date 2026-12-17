using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Navigation;

namespace WolfEngine.Editor;

/// <summary>What a navmesh bake did.</summary>
/// <param name="AssetId">The node id of the navmesh asset the surface now points at.</param>
/// <param name="AssetPath">The asset's project-relative path.</param>
internal sealed record NavMeshBakeResult(
	Guid AssetId,
	string AssetPath,
	Guid SurfaceEntityId,
	NavMeshBuildStats Stats,
	int ColliderCount,
	int TerrainCount,
	int FoliageShapeCount,
	int TriangleCount,
	Vector3 BoundsMin,
	Vector3 BoundsMax);

/// <summary>
/// Bakes the authoring scene's navmesh: finds its <see cref="NavMeshSurface"/>, adding one when it has none, builds the
/// navmesh from the scene with the surface's settings, writes it as a data asset beside the scene, and points the surface
/// at it as one undo step. The scene still has to be saved to keep the reference.
/// </summary>
internal sealed class NavMeshBakeService
{
	private const string SurfaceEntityName = "Navigation";

	private readonly IEditorSceneWorkspace _sceneWorkspace;
	private readonly ISceneAuthoringService _sceneAuthoring;
	private readonly IDataAssetCreator _dataAssetCreator;
	private readonly IEditorAssetSnapshotService _assetSnapshots;
	private readonly IEditorProjectService _projectService;
	private readonly IEditorOperationService _operations;
	private readonly IEditorNotificationService _notifications;

	public NavMeshBakeService(
		IEditorSceneWorkspace sceneWorkspace,
		ISceneAuthoringService sceneAuthoring,
		IDataAssetCreator dataAssetCreator,
		IEditorAssetSnapshotService assetSnapshots,
		IEditorProjectService projectService,
		IEditorOperationService operations,
		IEditorNotificationService notifications)
	{
		_sceneWorkspace = sceneWorkspace ?? throw new ArgumentNullException(nameof(sceneWorkspace));
		_sceneAuthoring = sceneAuthoring ?? throw new ArgumentNullException(nameof(sceneAuthoring));
		_dataAssetCreator = dataAssetCreator ?? throw new ArgumentNullException(nameof(dataAssetCreator));
		_assetSnapshots = assetSnapshots ?? throw new ArgumentNullException(nameof(assetSnapshots));
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_operations = operations ?? throw new ArgumentNullException(nameof(operations));
		_notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
	}

	/// <summary>The result of the last bake, for the Navigation window.</summary>
	public NavMeshBakeResult? LastResult { get; private set; }

	/// <summary>The surface of the authoring scene, or an invalid entity when it has none.</summary>
	public Entity FindSurface(EditorScene scene)
	{
		foreach (var entry in scene.World.View<NavMeshSurface>())
		{
			return entry.Entity;
		}

		return default;
	}

	/// <summary>Bakes on the calling thread, which must be the editor thread. <paramref name="settings"/> replaces the surface's.</summary>
	public NavMeshBakeResult Bake(NavMeshBuildSettings? settings = null, CancellationToken cancellationToken = default)
	{
		var scene = _sceneWorkspace.CurrentScene;
		var surfaceEntity = EnsureSurface(scene);
		var buildSettings = settings ?? scene.World.GetComponent<NavMeshSurface>(surfaceEntity).Build;
		var input = NavMeshBuildInput.Collect(scene.World, buildSettings);
		var data = NavMeshBuilder.Build(input, null, cancellationToken, out var stats);

		return Store(scene, surfaceEntity, settings, input, data, stats);
	}

	/// <summary>Bakes as a background editor operation with progress, then stores the result on the editor thread.</summary>
	public bool BeginBake()
	{
		var scene = _sceneWorkspace.CurrentScene;
		Entity surfaceEntity;
		NavMeshBuildInput input;
		try
		{
			surfaceEntity = EnsureSurface(scene);
			input = NavMeshBuildInput.Collect(scene.World, scene.World.GetComponent<NavMeshSurface>(surfaceEntity).Build);
		}
		catch (Exception exception)
		{
			_notifications.ReportError($"Navmesh bake failed: {exception.Message}");
			return false;
		}

		NavMeshData? data = null;
		NavMeshBuildStats stats = default;

		return _operations.TryStart(
			"Baking navmesh",
			progress =>
			{
				var tiles = new Progress<NavMeshBuildProgress>(value => progress.Report($"{value.TilesBuilt} of {value.TileCount} tiles"));
				data = NavMeshBuilder.Build(input, tiles, CancellationToken.None, out stats);
			},
			completed: () =>
			{
				if (data is null || ReferenceEquals(_sceneWorkspace.CurrentScene, scene) == false)
				{
					return;
				}

				Store(scene, surfaceEntity, null, input, data, stats);
			},
			failed: exception => _notifications.ReportError($"Navmesh bake failed: {exception.Message}"));
	}

	private Entity EnsureSurface(EditorScene scene)
	{
		if (_projectService.HasOpenProject == false)
		{
			throw new InvalidOperationException("Open a project before baking a navmesh.");
		}

		var surface = FindSurface(scene);
		if (surface.IsValid)
		{
			return surface;
		}

		var created = _sceneAuthoring.CreateEntity(scene, EntityCreationPreset.Empty, Vector3.Zero, SurfaceEntityName);
		if (created.Succeeded == false)
		{
			throw new InvalidOperationException(created.RefusalReason ?? "The navigation entity could not be created.");
		}

		var added = _sceneAuthoring.AddComponent(scene, created.Value, typeof(NavMeshSurface));
		if (added.Succeeded == false)
		{
			throw new InvalidOperationException(added.RefusalReason ?? "The navmesh surface could not be added.");
		}

		return created.Value;
	}

	private NavMeshBakeResult Store(
		EditorScene scene,
		Entity surfaceEntity,
		NavMeshBuildSettings? settings,
		NavMeshBuildInput input,
		NavMeshData data,
		NavMeshBuildStats stats)
	{
		var surface = scene.World.GetComponent<NavMeshSurface>(surfaceEntity);
		Guid assetId;
		string assetPath;
		if (surface.NavMesh.IsValid && _projectService.TryGetAsset(surface.NavMesh.NodeId, out var existing))
		{
			_assetSnapshots.SaveDataAsset(existing, typeof(NavMeshData), data);
			assetId = existing.Id;
			assetPath = existing.RelativeAssetPath;
		}
		else
		{
			var folder = GetSceneFolder(scene);
			var name = string.IsNullOrWhiteSpace(scene.Name) ? "Scene NavMesh" : $"{scene.Name} NavMesh";
			var created = _dataAssetCreator.CreateDataAsset(typeof(NavMeshData), folder, name, data);
			if (created.Success == false || created.AssetId is not { } nodeId)
			{
				throw new InvalidOperationException(created.ErrorMessage ?? "The navmesh asset could not be written.");
			}

			assetId = nodeId;
			assetPath = _projectService.TryGetAsset(nodeId, out var entry) ? entry.RelativeAssetPath : folder;
		}

		var edit = _sceneAuthoring.BeginComponentEdit(scene, [surfaceEntity], typeof(NavMeshSurface), "Bake Navmesh");
		edit.Apply(entity =>
		{
			ref var component = ref scene.World.GetComponent<NavMeshSurface>(entity);
			component.NavMesh = new AssetPipeline.AssetRef<NavMeshData> { NodeId = assetId };
			if (settings is { } replaced)
			{
				component.Build = replaced;
			}
		});
		edit.Commit();

		NavigationWorldRegistry.Remove(scene.World);
		var entityId = scene.EntityIds.TryGetValue(surfaceEntity, out var id) ? id : Guid.Empty;
		LastResult = new NavMeshBakeResult(
			assetId,
			assetPath,
			entityId,
			stats,
			input.ColliderCount,
			input.TerrainCount,
			input.FoliageShapeCount,
			input.TriangleCount,
			input.BoundsMin,
			input.BoundsMax);

		return LastResult;
	}

	private static string GetSceneFolder(EditorScene scene)
	{
		if (string.IsNullOrWhiteSpace(scene.RelativeAssetPath))
		{
			return AssetPipeline.AssetPipelinePaths.AssetsFolderName;
		}

		var folder = Path.GetDirectoryName(scene.RelativeAssetPath.Replace('\\', '/'))?.Replace('\\', '/');

		return string.IsNullOrWhiteSpace(folder) ? AssetPipeline.AssetPipelinePaths.AssetsFolderName : folder;
	}
}
