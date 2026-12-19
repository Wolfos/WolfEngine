using WolfEngine.Editor.Projects;
using WolfEngine.ECS;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Editor;

internal interface IEditorSceneWorkspace
{
	EditorScene CurrentScene { get; }

	/// <summary>Render settings for a scene whose WorldSettings names no render config.</summary>
	RenderConfig DefaultRenderConfig { get; }

	void Initialize(EditorScene scene);
	void ReplaceCurrentScene(EditorScene scene);
	void ResetToNewScene();
	void SaveCurrentScene();
	EditorScene LoadSceneAsset(Guid assetId);
	void LoadScene(Guid assetId);
}

internal sealed class EditorSceneWorkspace : IEditorSceneWorkspace
{
	private readonly IEditorSceneFactory _sceneFactory;
	private readonly ITerrainAssetPersistenceService _terrainAssetPersistenceService;
	private readonly IWorldManager _worldManager;
	private readonly TerrainFoliageAssetService? _terrainFoliageAssets;
	private EditorScene _currentScene = new();

	public EditorSceneWorkspace(IEditorSceneFactory sceneFactory, IWorldManager worldManager)
		: this(sceneFactory, NoOpTerrainAssetPersistenceService.Instance, worldManager)
	{
	}

	/// <param name="terrainFoliageAssets">
	/// Migrates terrains' foliage out of old foliage assets when the scene is saved; null skips that.
	/// </param>
	public EditorSceneWorkspace(
		IEditorSceneFactory sceneFactory,
		ITerrainAssetPersistenceService terrainAssetPersistenceService,
		IWorldManager worldManager,
		TerrainFoliageAssetService? terrainFoliageAssets = null)
	{
		_sceneFactory = sceneFactory ?? throw new ArgumentNullException(nameof(sceneFactory));
		_terrainAssetPersistenceService = terrainAssetPersistenceService ?? throw new ArgumentNullException(nameof(terrainAssetPersistenceService));
		_worldManager = worldManager ?? throw new ArgumentNullException(nameof(worldManager));
		_terrainFoliageAssets = terrainFoliageAssets;
	}

	public EditorScene CurrentScene => _currentScene;

	public RenderConfig DefaultRenderConfig { get; } = new();

	public void Initialize(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(scene.World);
		_currentScene = scene;
	}

	public void ReplaceCurrentScene(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(scene.World);
		SwapWorld(scene.World);
		_currentScene = scene;
	}

	public void ResetToNewScene()
	{
		ReplaceCurrentScene(_sceneFactory.New());
	}

	public void SaveCurrentScene()
	{
		_terrainFoliageAssets?.MigrateLegacyFoliage(_currentScene);
		_terrainAssetPersistenceService.SaveDirtyTerrainAssets();
		_sceneFactory.Save(_currentScene);
	}

	public void LoadScene(Guid assetId)
	{
		ReplaceCurrentScene(LoadSceneAsset(assetId));
	}

	/// <summary>
	/// Loads a scene into a world of its own. Scene loads call this on a worker, so the world's terrains are built here
	/// too, before the editor thread first draws them.
	/// </summary>
	public EditorScene LoadSceneAsset(Guid assetId)
	{
		var scene = _sceneFactory.Load(assetId);
		if (scene.World is { } world)
		{
			TerrainRuntimeRegistry.PrepareWorld(world);
		}

		return scene;
	}

	private void SwapWorld(World nextWorld)
	{
		ArgumentNullException.ThrowIfNull(nextWorld);

		if (_currentScene.World is not null)
		{
			_worldManager.RemoveWorld(_currentScene.World);
		}

		_worldManager.RegisterWorld(nextWorld);
	}

	private sealed class NoOpTerrainAssetPersistenceService : ITerrainAssetPersistenceService
	{
		public static readonly NoOpTerrainAssetPersistenceService Instance = new();

		public void RecordPendingTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
		{
		}

		public void ApplyTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
		{
		}

		public void RecordPendingTerrainHeader(Guid assetId)
		{
		}

		public void SaveDirtyTerrainAssets()
		{
		}
	}
}
