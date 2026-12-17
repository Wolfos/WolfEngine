using WolfEngine.ECS;

namespace WolfEngine.Editor;

internal enum EditorPlayState
{
	Edit,
	Playing,
	Paused
}

internal interface IEditorPlaySession
{
	event Action<World>? RuntimeSceneUnloading;

	/// <summary>
	/// Raised when Play mode has stopped and its runtime scene is gone, after <see cref="RuntimeSceneUnloading"/>. Not
	/// raised when a scene load replaces the runtime scene, so it marks the end of a play session.
	/// </summary>
	event Action? Stopped;

	EditorPlayState State { get; }
	bool IsActive { get; }
	EditorScene AuthoringScene { get; }
	EditorScene ActiveScene { get; }
	EditorScene? RuntimeScene { get; }
	bool EnterPlay();
	bool Pause();
	bool Resume();
	bool Stop();
	EditorScene PrepareSceneLoad(Guid sceneId);
	void ReplaceRuntimeScene(EditorScene scene);
	void Restart(EditorPlayState targetState);
}

internal sealed class EditorPlaySession : IEditorPlaySession
{
	private readonly IEditorSceneWorkspace _sceneWorkspace;
	private readonly IEditorSceneReloadService _sceneReloadService;
	private readonly IWorldManager _worldManager;
	private EditorScene? _runtimeScene;

	public EditorPlaySession(
		IEditorSceneWorkspace sceneWorkspace,
		IEditorSceneReloadService sceneReloadService,
		IWorldManager worldManager)
	{
		_sceneWorkspace = sceneWorkspace ?? throw new ArgumentNullException(nameof(sceneWorkspace));
		_sceneReloadService = sceneReloadService ?? throw new ArgumentNullException(nameof(sceneReloadService));
		_worldManager = worldManager ?? throw new ArgumentNullException(nameof(worldManager));
	}

	public event Action<World>? RuntimeSceneUnloading;

	public event Action? Stopped;

	public EditorPlayState State { get; private set; } = EditorPlayState.Edit;

	public bool IsActive => State != EditorPlayState.Edit;

	public EditorScene AuthoringScene => _sceneWorkspace.CurrentScene;

	public EditorScene ActiveScene => _runtimeScene ?? AuthoringScene;

	public EditorScene? RuntimeScene => _runtimeScene;

	public bool EnterPlay()
	{
		if (State != EditorPlayState.Edit)
		{
			return false;
		}

		var snapshot = _sceneReloadService.CaptureForPlay(AuthoringScene);
		_runtimeScene = _sceneReloadService.Restore(snapshot, WorldTag.Game);
		_worldManager.RegisterWorld(_runtimeScene.World);
		State = EditorPlayState.Playing;
		return true;
	}

	public bool Pause()
	{
		if (State != EditorPlayState.Playing)
		{
			return false;
		}

		State = EditorPlayState.Paused;
		return true;
	}

	public bool Resume()
	{
		if (State != EditorPlayState.Paused)
		{
			return false;
		}

		State = EditorPlayState.Playing;
		return true;
	}

	public EditorScene PrepareSceneLoad(Guid sceneId)
	{
		if (!IsActive) throw new InvalidOperationException("Scene loads require Play mode.");
		var source = _sceneWorkspace.LoadSceneAsset(sceneId);
		return _sceneReloadService.Restore(_sceneReloadService.CaptureForPlay(source), WorldTag.Game);
	}

	public void ReplaceRuntimeScene(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);
		if (!IsActive || _runtimeScene is null) throw new InvalidOperationException("Scene loads require Play mode.");
		if (scene.World.Tag != WorldTag.Game || ReferenceEquals(scene.World, _runtimeScene.World))
			throw new ArgumentException("Replacement requires a new runtime world.", nameof(scene));
		RuntimeSceneUnloading?.Invoke(_runtimeScene.World);
		_worldManager.RemoveWorld(_runtimeScene.World);
		_worldManager.RegisterWorld(scene.World);
		_runtimeScene = scene;
	}

	public bool Stop()
	{
		if (_runtimeScene is null)
		{
			State = EditorPlayState.Edit;
			return false;
		}

		RuntimeSceneUnloading?.Invoke(_runtimeScene.World);
		_worldManager.RemoveWorld(_runtimeScene.World);
		_runtimeScene = null;
		State = EditorPlayState.Edit;
		Stopped?.Invoke();

		return true;
	}

	public void Restart(EditorPlayState targetState)
	{
		Stop();
		if (targetState == EditorPlayState.Edit)
		{
			return;
		}

		EnterPlay();
		if (targetState == EditorPlayState.Paused)
		{
			Pause();
		}
	}
}
