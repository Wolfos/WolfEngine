using System.Diagnostics;
using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Editor.UI;
using WolfEngine.Input;
using WolfEngine.Logging;
using WolfEngine.Profiling;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Features;
using WolfEngine.Rendering.UI;
using WolfEngine.Rendering.Passes;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Physics;
using WolfEngine.Editor.Automation;
using WolfEngine.Audio;
using WolfEngine.Vfx;

namespace WolfEngine.Editor;

internal class WolfEngineEditor
{
	private const float EditorCameraFov = 70.0f;
	private const float PhysicsFixedDeltaTime = 1.0f / 60.0f;
	private const int PhysicsMaxStepsPerFrame = 4;
	private static readonly Vector3 EditorCameraPosition = new(0.0f, 1.0f, -5.0f);

	private readonly IWorldManager _worldManager;
	private readonly IRenderPipeline _renderPipeline;
	private readonly IUiFrameProvider _uiFrameProvider;
	private readonly IRenderer _renderer;
	private readonly RenderGraph _renderGraph;
	private readonly IInputFeed _inputFeed;
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly EditorFrameCoordinator _editorFrameCoordinator;
	private readonly EditorCameraContext _cameraContext;
	// One submission per rendered view, reused every frame.
	private readonly List<RenderViewSubmission> _viewSubmissions = new(2);
	// Secondary views — previews, prefab documents — published alongside the scene view. Null when the host
	// registered none, as in tests that construct the editor directly.
	private readonly EditorRenderViews? _editorRenderViews;
	private readonly EditorGui _editorGui;
	private readonly IEditorSceneWorkspace _sceneWorkspace;
	private readonly TerrainModifiers _terrainModifiers;
	private readonly IEditorPlaySession _playSession;
	private readonly PlayModeCursorLock _playModeCursorLock;
	private readonly IGameplayAssemblyHost _gameplayAssemblyHost;
	private readonly IEditorSceneReloadService _sceneReloadService;
	private readonly IAssetInstanceRegistry _assetInstanceRegistry;
	private readonly IEditorNotificationService _notificationService;
	private readonly IEditorUndoRedoService _undoRedoService;
	private readonly IEditorOperationService _operationService;
	private readonly BoxColliderGizmoDrawer _boxColliderGizmoDrawer;
	private readonly SphereColliderGizmoDrawer _sphereColliderGizmoDrawer;
	private readonly CapsuleColliderGizmoDrawer _capsuleColliderGizmoDrawer;
	private readonly LightGizmoDrawer _lightGizmoDrawer;
	private readonly CameraGizmoDrawer _cameraGizmoDrawer;
	private readonly IProjectTypeCatalog _typeCatalog;
	private readonly List<ISystem> _registeredGameplaySystems = new();
	private readonly FixedStepAccumulator _physicsAccumulator = new(PhysicsFixedDeltaTime, PhysicsMaxStepsPerFrame);
	private readonly IServiceProvider _serviceProvider;
	private readonly RenderFeatureRegistry? _renderFeatures;
	private readonly RigidbodySystem _rigidbodySystem;
	private readonly IAudioRuntime _audioRuntime;
	private readonly GameplayExceptionReporter _gameplayExceptionReporter;
	private readonly EditorGameplayServices _gameplayServices;
	private EditorPlayState _lastAudioPlayState = EditorPlayState.Edit;
	private readonly ViewportFrameLimiter _viewportFrameLimiter = new();
	// Time the editor has advanced since it last published a scene snapshot, which is what preview views advance by.
	private float _unpublishedSceneTime;
	// The world the last scene snapshot showed. A new one is drawn at once rather than when the limit next allows.
	private World? _lastPublishedSceneWorld;

	private EditorScene _currentScene = null!;

	private World _editorWorld = null!;
	private Entity _editorCamera;
	private volatile bool _running;
	private long _boundGameplayGeneration;
	private World? _boundGameplayWorld;
	private IGameplayModule? _boundGameplayModule;
	private EditorAutomationController? _automationController;
	private EditorRemoteAutomationController? _remoteAutomationController;
	private EditorCameraSystem _editorCameraSystem = null!;
	private EditorCameraPoseMemory _editorCameraPoseMemory = null!;

	public WolfEngineEditor(
		IWorldManager worldManager,
		IRenderPipeline renderPipeline,
		IUiFrameProvider uiFrameProvider,
		IRenderer renderer,
		RenderGraph renderGraph,
		IInputFeed inputFeed,
		EditorViewportStateBus viewportStateBus,
		EditorFrameCoordinator editorFrameCoordinator,
		EditorCameraContext cameraContext,
		EditorGui editorGui,
		IEditorSceneWorkspace sceneWorkspace,
		IEditorPlaySession playSession,
		TerrainModifiers terrainModifiers,
		IProjectTypeCatalog typeCatalog,
		IGameplayAssemblyHost gameplayAssemblyHost,
		IEditorSceneReloadService sceneReloadService,
		IAssetInstanceRegistry assetInstanceRegistry,
		IEditorNotificationService notificationService,
		IEditorUndoRedoService undoRedoService,
		IEditorOperationService operationService,
		BoxColliderGizmoDrawer boxColliderGizmoDrawer,
		SphereColliderGizmoDrawer sphereColliderGizmoDrawer,
		CapsuleColliderGizmoDrawer capsuleColliderGizmoDrawer,
		LightGizmoDrawer lightGizmoDrawer,
		CameraGizmoDrawer cameraGizmoDrawer,
		IAudioRuntime audioRuntime,
		ILogService logService,
		IServiceProvider serviceProvider)
	{
		_worldManager = worldManager ?? throw new ArgumentNullException(nameof(worldManager));
		_renderPipeline = renderPipeline ?? throw new ArgumentNullException(nameof(renderPipeline));
		_uiFrameProvider = uiFrameProvider ?? throw new ArgumentNullException(nameof(uiFrameProvider));
		_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
		_renderGraph = renderGraph ?? throw new ArgumentNullException(nameof(renderGraph));
		_inputFeed = inputFeed ?? throw new ArgumentNullException(nameof(inputFeed));
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		_editorFrameCoordinator = editorFrameCoordinator ?? throw new ArgumentNullException(nameof(editorFrameCoordinator));
		_cameraContext = cameraContext ?? throw new ArgumentNullException(nameof(cameraContext));
		_editorGui = editorGui ?? throw new ArgumentNullException(nameof(editorGui));
		_sceneWorkspace = sceneWorkspace ?? throw new ArgumentNullException(nameof(sceneWorkspace));
		_terrainModifiers = terrainModifiers ?? throw new ArgumentNullException(nameof(terrainModifiers));
		_playSession = playSession ?? throw new ArgumentNullException(nameof(playSession));
		_playSession.RuntimeSceneUnloading += world =>
		{
			// Stop rendering the outgoing world before its removal listeners retire private GPU geometry.
			if (_renderGraph.TryGetViewForWorld(world, out var view) && view == RenderViewId.Primary)
				_renderGraph.RebindView(view, _playSession.AuthoringScene.World);
			if (ReferenceEquals(_boundGameplayWorld, world)) UnbindGameplayModule();
		};
		_typeCatalog = typeCatalog ?? throw new ArgumentNullException(nameof(typeCatalog));
		_gameplayAssemblyHost = gameplayAssemblyHost ?? throw new ArgumentNullException(nameof(gameplayAssemblyHost));
		_sceneReloadService = sceneReloadService ?? throw new ArgumentNullException(nameof(sceneReloadService));
		_assetInstanceRegistry = assetInstanceRegistry ?? throw new ArgumentNullException(nameof(assetInstanceRegistry));
		_notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
		_undoRedoService = undoRedoService ?? throw new ArgumentNullException(nameof(undoRedoService));
		_operationService = operationService ?? throw new ArgumentNullException(nameof(operationService));
		_boxColliderGizmoDrawer = boxColliderGizmoDrawer ?? throw new ArgumentNullException(nameof(boxColliderGizmoDrawer));
		_sphereColliderGizmoDrawer = sphereColliderGizmoDrawer ?? throw new ArgumentNullException(nameof(sphereColliderGizmoDrawer));
		_capsuleColliderGizmoDrawer = capsuleColliderGizmoDrawer ?? throw new ArgumentNullException(nameof(capsuleColliderGizmoDrawer));
		_lightGizmoDrawer = lightGizmoDrawer ?? throw new ArgumentNullException(nameof(lightGizmoDrawer));
		_cameraGizmoDrawer = cameraGizmoDrawer ?? throw new ArgumentNullException(nameof(cameraGizmoDrawer));
		_audioRuntime = audioRuntime ?? throw new ArgumentNullException(nameof(audioRuntime));
		_gameplayExceptionReporter = new GameplayExceptionReporter(logService);
		_worldManager.SetExceptionHandler(SystemExecutionGroup.Gameplay, _gameplayExceptionReporter.ReportSystem);
		_worldManager.SetCoroutineExceptionHandler(_gameplayExceptionReporter.ReportCoroutine);
		ArgumentNullException.ThrowIfNull(serviceProvider);
		_editorRenderViews = serviceProvider.GetService(typeof(EditorRenderViews)) as EditorRenderViews;
		_renderFeatures = serviceProvider.GetService(typeof(RenderFeatureRegistry)) as RenderFeatureRegistry;
		_serviceProvider = serviceProvider;
		_rigidbodySystem = serviceProvider.GetRequiredService<RigidbodySystem>();
		_gameplayServices = serviceProvider.GetRequiredService<EditorGameplayServices>();
		_playModeCursorLock = ActivatorUtilities.CreateInstance<PlayModeCursorLock>(serviceProvider);
		// After RuntimeSceneUnloading has detached the gameplay systems, so none still uses a disposed service.
		_playSession.Stopped += ReleaseGameplayServices;
	}

	public void Run()
	{
		_running = true;
		CreateWorlds();
		_automationController?.Initialize();
		_remoteAutomationController?.Initialize();
		EditorLoop();
		PersistEditorCameraPose();
		ReleaseGameplayServices();
	}

	public void SetAutomationController(EditorAutomationController automationController)
	{
		_automationController = automationController ?? throw new ArgumentNullException(nameof(automationController));
	}

	public void SetRemoteAutomationController(EditorRemoteAutomationController automationController)
	{
		_remoteAutomationController = automationController ?? throw new ArgumentNullException(nameof(automationController));
	}

	public void Stop()
	{
		_running = false;
		_editorFrameCoordinator.RequestShutdown();
	}

	private void CreateWorlds()
	{
		_editorWorld = _worldManager.CreateWorld(WorldTag.Editor);
		var authoringWorld = _worldManager.CreateWorld(WorldTag.Authoring);
		
		var authoringScene = new EditorScene
		{
			World = authoringWorld,
			EntityIcons = new()
		};
		_sceneWorkspace.Initialize(authoringScene);

		// First, so every other system sees the cells that came and went this frame.
		_worldManager.AddSystem(
			new Gameplay.CellStreamingSystem(_serviceProvider.GetRequiredService<Gameplay.CellStreamingService>()),
			SystemExecutionGroup.Gameplay);
		// Before gameplay, so each world's first terrain query of the frame checks its terrains, in Edit mode too.
		_worldManager.AddSystem(new TerrainQuerySystem(_serviceProvider.GetRequiredService<TerrainQueries>()));
		_worldManager.AddSystem<CameraResolutionUpdater>();
        _worldManager.AddSystem(new AnimationRenderResourceLifecycle(_serviceProvider.GetRequiredService<RenderGraph>()));
		_worldManager.AddSystem(new RemovedWorldTextureCollection(_serviceProvider.GetRequiredService<RenderGraph>()));
        // Authoring renders skeletons at rest without advancing or compiling animation graphs.
        // Keep this before TransformSystem so newly added bind-pose sockets propagate immediately.
        _worldManager.AddSystem(new BindPoseAnimationSystem(), SystemExecutionGroup.Shared);
		_worldManager.AddSystem(
			new AnimationSystem(WorldTag.Game, _serviceProvider.GetRequiredService<ILogService>()),
			SystemExecutionGroup.Gameplay);
		// Right after animation, so root motion moves characters by the pose just evaluated.
		_worldManager.AddSystem(new RootMotionSystem(_serviceProvider.GetRequiredService<CharacterControllerSystem>()), SystemExecutionGroup.Gameplay);
		_worldManager.AddSystem<TransformSystem>();
		// After transforms, so attached effects follow this frame's poses; gameplay group, so they pause with Play.
		_worldManager.AddSystem(
			new VfxSystem(_serviceProvider.GetRequiredService<VfxService>()),
			SystemExecutionGroup.Gameplay);
		_worldManager.AddSystem(
			new SpatialAudioSystem(_serviceProvider.GetRequiredService<IAudioService>(), _audioRuntime),
			SystemExecutionGroup.Gameplay);
		if (_serviceProvider.GetService<MusicPlayer>() is { } musicPlayer)
		{
			_worldManager.AddSystem(new MusicPlayerSystem(musicPlayer), SystemExecutionGroup.Gameplay);
			_serviceProvider.GetService<ConsoleCommands.ConsoleCommandRegistry>()?.Register(new MusicConsoleCommand(musicPlayer));
		}

		// The water clock: the authoring scene's waves move in Edit mode, and Play mode's stop with Play mode's pause.
		_worldManager.AddSystem(new WaterSystem(WorldTag.Authoring), SystemExecutionGroup.Shared);
		_worldManager.AddSystem(new WaterSystem(WorldTag.Game), SystemExecutionGroup.Gameplay);
		_editorCameraSystem = _serviceProvider.GetRequiredService<EditorCameraSystem>();
		_worldManager.AddSystem(_editorCameraSystem);
		_worldManager.AddSystem(_boxColliderGizmoDrawer);
		_worldManager.AddSystem(_sphereColliderGizmoDrawer);
		_worldManager.AddSystem(_capsuleColliderGizmoDrawer);
		_worldManager.AddSystem(_lightGizmoDrawer);
		_worldManager.AddSystem(_cameraGizmoDrawer);
		
		var sun = authoringWorld.CreateEntity("Sun");
		var light = new Light
		{
			Color = ColorRGBA.White, Intensity = SceneAuthoringService.DefaultSunIntensity, Range = 25.0f,
			Type = LightType.Directional, HorizonFade = true
		};
		// Pitched down like a new directional light: an unrotated sun shines along the horizon, where it fades.
		authoringWorld.AddTransform(sun, Matrix4x4.CreateFromQuaternion(SceneAuthoringService.DirectionalLightRotation));
		authoringWorld.AddComponent(sun, light);
		
		authoringScene.EntityIcons.Add(sun, "light");

		_editorCamera = CreateEditorCamera(_editorWorld);
		_editorCameraPoseMemory = new EditorCameraPoseMemory(
			_serviceProvider.GetRequiredService<IEditorProjectService>(),
			_editorWorld,
			_editorCamera);
		_currentScene = _playSession.ActiveScene;
		BindSceneView();
	}

	private void EditorLoop()
	{
		var stopwatch = Stopwatch.StartNew();
		var last = stopwatch.Elapsed;

		while (_running)
		{
			_operationService.Update();
			_remoteAutomationController?.ProcessPendingCommands();
			if (_remoteAutomationController?.ShouldStop == true)
			{
				Stop();
				continue;
			}

			FrameProfiler.Instance.BeginFrame("Editor Frame");
			using (FrameProfiler.Instance.Measure("Wait for Renderer"))
			{
				// Stay one frame ahead of the renderer. A snapshot write waits for its slot, but that slot is freed
				// by the last scene frame, not by a UI-only frame published since, so it is not enough on its own.
				// Waiting before the frame's time is taken makes frame times follow the rate frames are shown at. Taken
				// earlier, they would also vary with how long the editor took, and motion would look uneven.
				_editorFrameCoordinator.WaitUntilObserved();
			}

			var frameStart = stopwatch.Elapsed;
			var deltaTime = _automationController?.DeltaTime ?? (float)(frameStart - last).TotalSeconds;
			last = frameStart;
			var pointerViewport = _viewportStateBus.GetUiState(RenderViewId.Primary);
			var pointerRouter = _serviceProvider.GetService(typeof(IPointerInputRouter)) as IPointerInputRouter ?? NullPointerInputRouter.Instance;
			_inputFeed.ProcessPointerInput(
				pointerRouter,
				_playModeCursorLock.CreatePointerContext(
					_playSession.State == EditorPlayState.Playing && !_operationService.Current.IsActive,
					pointerViewport));
			_playModeCursorLock.Update();
			UpdateAudioLifecycle(deltaTime);

			// A loading operation owns editor state. Keep publishing frames, but do not let
			// input-driven systems mutate the scene while it is being rebuilt or cooked.
			if (_operationService.Current.IsActive == false)
			{
				HandleGameplayBuildAndReload();
				_serviceProvider.GetRequiredService<IEditorCommandService>().ProcessDeferredSceneLoad();
				// Before scene loads: stopping Play mode cancels a load requested in the same frame.
				ProcessQuitRequest();
				ProcessSceneLoadRequest();
				SyncCurrentScene();
				SyncEditorCameraPose();
				ValidateSelection();
				EnsureGameplayModuleBound();

				using (FrameProfiler.Instance.Measure("World Update"))
				{
					_editorCameraSystem.BeginFrame(deltaTime);
					UpdatePhysics(deltaTime);
					UpdateGameplay(deltaTime);
					var (worldMask, groupMask) = GetExecutionMask();
					_worldManager.Update(deltaTime, worldMask, groupMask);
				}

				using (FrameProfiler.Instance.Measure("Pre-Render"))
				{
					var (worldMask, groupMask) = GetExecutionMask();
					_worldManager.OnPreRender(deltaTime, worldMask, groupMask);
					_terrainModifiers.Update(_playSession.ActiveScene);
				}
			}

			using (FrameProfiler.Instance.Measure("Publish Snapshot"))
			{
				PublishCamera();
				_unpublishedSceneTime += deltaTime;
				if (IsSceneFrameDue(frameStart))
				{
					PublishSnapshot(_unpublishedSceneTime);
					_unpublishedSceneTime = 0.0f;
				}
			}

			using (FrameProfiler.Instance.Measure("UI"))
			{
				_uiFrameProvider.NewFrame(deltaTime, _renderer.GetWindowSize(), _renderGraph.GetFrameBufferSize());
				_uiFrameProvider.RunGui(() =>
				{
					if (_automationController is null)
					{
						_editorGui.Draw(_currentScene);
					}
				});
				_editorFrameCoordinator.PublishCompletedFrame();
			}

			_automationController?.OnFrameCompleted();
			if (_automationController?.IsComplete == true)
			{
				Stop();
			}

			FrameProfiler.Instance.EndFrame();
			Thread.Sleep(0);
		}
	}

	/// <summary>
	/// Whether this frame draws the 3D views. The editor UI is drawn every frame; the views only as often as the
	/// viewport frame limit allows, and the renderer shows their last image in between.
	/// </summary>
	private bool IsSceneFrameDue(TimeSpan now)
	{
		// A new world is drawn at once, so a scene load or Play-mode switch never shows the old one for a frame.
		var worldChanged = ReferenceEquals(_lastPublishedSceneWorld, _currentScene.World) == false;
		// A debug view samples a texture that lives only for the frame that drew it, so it cannot be held.
		var showsDebugView = string.Equals(
			_viewportStateBus.GetUiState(RenderViewId.Primary).RequestedDebugViewId,
			SceneDebugViewIds.FinalColor,
			StringComparison.Ordinal) == false;
		if (EditorPreferences.GetLimitFPS() == false ||
		    worldChanged ||
		    showsDebugView)
		{
			_viewportFrameLimiter.Reset();
			return true;
		}

		return _viewportFrameLimiter.TryBeginFrame(now, EditorPreferences.GetMaxFPS());
	}

	/// <summary>Publishes the viewport camera for editor tools. Every frame, including frames that draw no scene.</summary>
	private void PublishCamera()
	{
		var (camera, cameraWorldTransform) = GetCurrentViewportCamera();
		_cameraContext.Publish(camera, cameraWorldTransform);
	}

	private void PublishSnapshot(float sceneDeltaTime)
	{
		var (camera, cameraWorldTransform) = GetCurrentViewportCamera();
		// The scene view renders the current scene's world only; the editor camera lives in the editor world and is
		// passed here explicitly, so that world contributes no draws and needs no view of its own.
		_viewSubmissions.Clear();
		_viewSubmissions.Add(new RenderViewSubmission(RenderViewId.Primary, camera, cameraWorldTransform, GetConfig()));
		_editorRenderViews?.AppendSubmissions(sceneDeltaTime, _viewSubmissions);
		_renderPipeline.PublishSnapshot(_viewSubmissions);
		_lastPublishedSceneWorld = _currentScene.World;
	}

	private (Camera Camera, WorldTransform CameraWorldTransform) GetCurrentViewportCamera()
	{
		ref var editorCamera = ref _editorWorld.GetComponent<Camera>(_editorCamera);
		ref var editorCameraWorldTransform = ref _editorWorld.GetComponent<WorldTransform>(_editorCamera);
		return GetViewportCamera(
			_playSession.State,
			_currentScene,
			editorCamera,
			editorCameraWorldTransform);
	}

	/// <summary>
	/// Gameplay quitting from Play mode, such as from its main menu, stops Play mode. The editor itself stays open.
	/// </summary>
	private void ProcessQuitRequest()
	{
		var requests = _serviceProvider.GetRequiredService<ApplicationQuitRequests>();
		if (requests.TryTake(_playSession.RuntimeScene?.World) == false)
		{
			return;
		}

		UnbindGameplayModule();
		_playSession.Stop();
	}

	private void ProcessSceneLoadRequest()
	{
		var requests = _serviceProvider.GetRequiredService<SceneLoadRequests>();
		if (!requests.TryTake(_playSession.RuntimeScene?.World, out var request)) return;
		try
		{
			// Deserialize before touching the live scene, so a missing or invalid asset leaves Play running.
			var next = _playSession.PrepareSceneLoad(request.SceneId);
			if (!_renderGraph.RebindView(RenderViewId.Primary, next.World))
				throw new InvalidOperationException("Scene render view is unavailable.");
			UnbindGameplayModule();
			_playSession.ReplaceRuntimeScene(next);
			_physicsAccumulator.Reset();
			SyncCurrentScene();
			EnsureGameplayModuleBound();
			if (_playSession.State == EditorPlayState.Paused) _audioRuntime.PauseAll();
			request.Complete();
		}
		catch (Exception exception)
		{
			request.Fail(exception);
			_notificationService.ReportError($"Scene load failed:{Environment.NewLine}{exception}");
		}
	}

	private void SyncCurrentScene()
	{
		var nextScene = _playSession.ActiveScene;
		if (ReferenceEquals(_currentScene, nextScene))
		{
			return;
		}

		var selectedEntityIds = GetSelectedEntityIds(_currentScene);
		_currentScene = nextScene;
		BindSceneView();
		RestoreSelectedEntities(_currentScene, selectedEntityIds);
	}

	/// <summary>Moves the editor camera to where it was left when the authoring scene becomes another scene.</summary>
	private void SyncEditorCameraPose()
	{
		try
		{
			_editorCameraPoseMemory.Update(_playSession.AuthoringScene);
		}
		catch (Exception exception)
		{
			_notificationService.ReportError($"Failed to save the editor camera position preference: {exception.Message}");
		}
	}

	private void PersistEditorCameraPose()
	{
		try
		{
			_editorCameraPoseMemory.Persist();
		}
		catch (Exception exception)
		{
			_notificationService.ReportError($"Failed to save the editor camera position preference: {exception.Message}");
		}
	}

	private void UpdateGameplay(float deltaTime)
	{
		if (_playSession.State != EditorPlayState.Playing ||
		    _playSession.RuntimeScene is not { } runtimeScene ||
		    ReferenceEquals(_boundGameplayWorld, runtimeScene.World) == false)
		{
			return;
		}

		// The gameplay module's own update is game logic, so it stops with the world; menus that must run while
		// paused are systems tagged WorldTag.AnyGame.
		if (runtimeScene.World.IsPaused)
		{
			return;
		}

		_gameplayExceptionReporter.Run(
			nameof(IGameplayModule.Update),
			() => _boundGameplayModule?.Update(deltaTime, runtimeScene.World));
	}

	private void UpdateAudioLifecycle(float deltaTime)
	{
		var state = _playSession.State;
		if (state != _lastAudioPlayState)
		{
			if (state == EditorPlayState.Edit) _audioRuntime.StopAll();
			else if (state == EditorPlayState.Paused) _audioRuntime.PauseAll();
			else if (_lastAudioPlayState == EditorPlayState.Paused) _audioRuntime.ResumeAll();
			_lastAudioPlayState = state;
		}
		_audioRuntime.Update(deltaTime);
	}

	private void UpdatePhysics(float deltaTime)
	{
		if (CanAdvancePhysics(_playSession.State, _playSession.RuntimeScene?.World, _boundGameplayWorld) == false ||
		    _playSession.RuntimeScene is not { } runtimeScene)
		{
			_physicsAccumulator.Reset();
			return;
		}

		// A paused world doesn't advance physics time. Unlike the editor's own Pause, the accumulator keeps its
		// value, so interpolated poses hold still and resuming continues from the same step.
		if (runtimeScene.World.IsPaused)
		{
			return;
		}

		_physicsAccumulator.Execute(deltaTime, fixedDeltaTime =>
		{
			// Gameplay can pause during a step; the rest of this frame's steps are dropped rather than run paused.
			if (runtimeScene.World.IsPaused)
			{
				return;
			}

			_gameplayExceptionReporter.Run(
				nameof(IGameplayModule.PhysicsUpdate),
				() => _boundGameplayModule?.PhysicsUpdate(fixedDeltaTime, runtimeScene.World));
			_worldManager.PhysicsUpdate(fixedDeltaTime, WorldTag.Game, SystemExecutionGroup.All);
		});

		// The accumulator left over after this frame's steps is how far the frame being rendered has
		// advanced past the last one, which is what rigidbody interpolation blends by.
		_rigidbodySystem.PublishFixedStepAccumulator(
			runtimeScene.World,
			_physicsAccumulator.AccumulatedTime,
			PhysicsFixedDeltaTime);
	}

	internal static bool CanAdvancePhysics(EditorPlayState state, World? runtimeWorld, World? boundGameplayWorld)
	{
		return state == EditorPlayState.Playing &&
		       runtimeWorld is not null &&
		       ReferenceEquals(runtimeWorld, boundGameplayWorld);
	}

	private void EnsureGameplayModuleBound()
	{
		if (_playSession.RuntimeScene is not { } runtimeScene)
		{
			UnbindGameplayModule();
			return;
		}

		if (_gameplayExceptionReporter.TryRun(
				nameof(IGameplayAssemblyHost.EnsureLoaded),
				_gameplayAssemblyHost.EnsureLoaded,
				out GameplayLoadResult loadResult) == false)
		{
			UnbindGameplayModule();
			return;
		}

		if (loadResult.Generation == 0)
		{
			UnbindGameplayModule();
			return;
		}

		if (loadResult.Generation == _boundGameplayGeneration &&
		    ReferenceEquals(_boundGameplayWorld, runtimeScene.World))
		{
			return;
		}

		UnbindGameplayModule();

		// The systems that held the pause reasons are gone with the old module, and the new ones start with no
		// record of them, so nothing could resume the world.
		runtimeScene.World.ClearPauseReasons();

		var gameplayServices = AcquireGameplayServices(loadResult);
		_serviceProvider.GetService<CoroutineService>()?.Bind(runtimeScene.World);
		_gameplayExceptionReporter.Run(
			nameof(IGameplayModule.CreateSystems),
			() => RegisterGameplaySystems(loadResult.Module?.CreateSystems(gameplayServices)));
		_gameplayExceptionReporter.Run(
			nameof(IGameplayModule.OnLoaded),
			() => loadResult.Module?.OnLoaded(runtimeScene.World));
		_boundGameplayGeneration = loadResult.Generation;
		_boundGameplayWorld = runtimeScene.World;
		_boundGameplayModule = loadResult.Module;
	}

	/// <summary>
	/// The module's services for this Play session, kept across scene loads. The engine's alone when there is no module
	/// or its <see cref="IGameplayModule.ConfigureServices"/> failed; the systems that needed gameplay services then
	/// report the failure as they are created.
	/// </summary>
	private IServiceProvider AcquireGameplayServices(GameplayLoadResult loadResult)
	{
		if (loadResult.Module is not { } module)
		{
			return _serviceProvider;
		}

		if (_gameplayExceptionReporter.TryRun(
			    nameof(IGameplayModule.ConfigureServices),
			    () => _gameplayServices.Acquire(module, loadResult.Generation),
			    out IServiceProvider services))
		{
			return services;
		}

		return _serviceProvider;
	}

	private void ReleaseGameplayServices()
	{
		_gameplayExceptionReporter.Run("gameplay service disposal", _gameplayServices.Release);
	}

	private void HandleGameplayBuildAndReload()
	{
		if (_gameplayAssemblyHost.TryConsumeBuildResult(out var buildResult) == false)
		{
			return;
		}

		if (buildResult.Succeeded == false)
		{
			_notificationService.ReportError(string.IsNullOrWhiteSpace(buildResult.Output)
				? "Gameplay build failed."
				: buildResult.Output);
			return;
		}

		try
		{
			ApplyGameplayReload(buildResult);
		}
		catch (Exception exception)
		{
			_notificationService.ReportError($"Gameplay reload failed:{Environment.NewLine}{exception}");
		}
	}

	private void ApplyGameplayReload(GameplayBuildResult buildResult)
	{
		var previousState = _playSession.State;
		var selectedEntityIds = GetSelectedEntityIds(_playSession.ActiveScene);

		var snapshot = _sceneReloadService.CaptureGameplayComponents(_playSession.AuthoringScene);

		UnbindGameplayModule();
		_playSession.Stop();
		// Play restarts within this frame, so UpdateAudioLifecycle never sees it stop. The old module's music goes too,
		// and a Play mode restarted paused pauses audio again.
		_audioRuntime.StopAll();
		_lastAudioPlayState = EditorPlayState.Edit;
		// Stopping Play released them, but they must not keep the old gameplay assembly loaded in any case.
		ReleaseGameplayServices();
		_editorGui.PrepareForGameplayReload();

		_assetInstanceRegistry.ClearCachedInstances();
		_typeCatalog.ClearCaches();
		RuntimeComponentAccessor.ClearCachedDelegates();
		RuntimeComponentFieldEditor.ClearCachedFields();
		RuntimeAssetDescriptor.ClearCache();
		ProjectTypeResolverUtility.ClearCaches();

		_gameplayAssemblyHost.ApplyPreparedBuild(buildResult);

		_sceneReloadService.RestoreGameplayComponents(_playSession.AuthoringScene, snapshot);
		RefreshAssetBackedComponents(_playSession.AuthoringScene);

		_undoRedoService.Clear();
		_playSession.Restart(previousState);
		_currentScene = _playSession.ActiveScene;
		RefreshAssetBackedComponents(_currentScene);
		BindSceneView();
		RestoreSelectedEntities(_currentScene, selectedEntityIds);
	}

	private void RefreshAssetBackedComponents(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);

		foreach (var entry in scene.World.ViewIncludingDisabled<MeshRenderer>())
		{
			ref var meshRenderer = ref entry.First;
			meshRenderer.RefreshResolvedAssets();
			scene.World.MarkWorldTransformChanged(entry.Entity);
		}
	}

	private IReadOnlyList<Guid> GetSelectedEntityIds(EditorScene scene)
	{
		var ids = new List<Guid>();
		foreach (var entity in EditorGui.SelectedEntities)
		{
			if (scene.World.IsAlive(entity) && scene.EntityIds.TryGetValue(entity, out var id) && id != Guid.Empty) ids.Add(id);
		}
		return ids;
	}

	private void RestoreSelectedEntities(EditorScene scene, IReadOnlyList<Guid> selectedEntityIds)
	{
		EditorGui.RestoreEntitySelection(scene, selectedEntityIds);
	}

	private RenderConfig GetConfig()
	{
		RenderConfig? config = null;
		foreach (var entry in _currentScene.World.View<WorldSettings>())
		{
			config = entry.First.RenderConfigAsset.Asset;
		}

		return config ?? _sceneWorkspace.DefaultRenderConfig;
	}

	private void ValidateSelection()
	{
		if (EditorGui.HasSelectedEntity == false)
		{
			return;
		}

		if (_currentScene.World.IsAlive(EditorGui.SelectedEntity))
		{
			return;
		}

		EditorGui.ClearEntitySelection();
	}

	/// <summary>
	/// Points the scene view at the current scene's world. The view keeps its id and output across a scene load or
	/// a play-mode switch; rebinding drops the draws and temporal history that belonged to the previous world.
	/// </summary>
	private void BindSceneView()
	{
		if (_renderGraph.TryGetViewForWorld(_currentScene.World, out var bound) && bound == RenderViewId.Primary)
		{
			return;
		}

		if (_renderGraph.RebindView(RenderViewId.Primary, _currentScene.World) == false)
		{
			var created = _renderGraph.CreateView(
				new RenderViewDescriptor(_currentScene.World, "scene", RenderViewOutput.Texture));
			if (created != RenderViewId.Primary)
			{
				throw new InvalidOperationException(
					$"The scene view must be the primary render view, but it was created as {created}.");
			}
		}
	}

	private (WorldTag WorldMask, SystemExecutionGroup GroupMask) GetExecutionMask()
	{
		return GetExecutionMask(_playSession.State);
	}

	internal static (WorldTag WorldMask, SystemExecutionGroup GroupMask) GetExecutionMask(EditorPlayState playState)
	{
		return playState switch
		{
			EditorPlayState.Edit => (WorldTag.Editor | WorldTag.Authoring, SystemExecutionGroup.Shared),
			EditorPlayState.Playing => (WorldTag.Game, SystemExecutionGroup.All),
			EditorPlayState.Paused => (WorldTag.Editor | WorldTag.Game, SystemExecutionGroup.Shared),
			_ => (WorldTag.Editor | WorldTag.Authoring, SystemExecutionGroup.Shared)
		};
	}

	internal static (Camera Camera, WorldTransform CameraWorldTransform) GetViewportCamera(
		EditorPlayState playState,
		EditorScene scene,
		in Camera editorCamera,
		in WorldTransform editorCameraWorldTransform)
	{
		if (playState == EditorPlayState.Playing &&
		    TryGetFirstActiveCamera(scene.World, out var runtimeCamera, out var runtimeCameraWorldTransform))
		{
			return (runtimeCamera, runtimeCameraWorldTransform);
		}

		return (editorCamera, editorCameraWorldTransform);
	}

	private static bool TryGetFirstActiveCamera(
		World world,
		out Camera camera,
		out WorldTransform cameraWorldTransform)
	{
		foreach (var entry in world.View<Camera, WorldTransform>())
		{
			camera = entry.First;
			cameraWorldTransform = entry.Second;
			return true;
		}

		camera = default;
		cameraWorldTransform = default;
		return false;
	}

	private void RegisterGameplaySystems(IEnumerable<ISystem>? systems)
	{
		if (systems is null)
		{
			return;
		}

		foreach (var system in systems)
		{
			if (system is null)
			{
				continue;
			}

			_worldManager.AddSystem(system, SystemExecutionGroup.Gameplay);
			_registeredGameplaySystems.Add(system);
		}
	}

	private void UnbindGameplayModule()
	{
		if (_boundGameplayWorld is null)
		{
			return;
		}

		// Before OnUnloading, so coroutines' finally blocks run while the module and its systems are still there.
		_gameplayExceptionReporter.Run("coroutine cancellation", _boundGameplayWorld.Coroutines.CancelAll);
		_serviceProvider.GetService<CoroutineService>()?.Bind(null);
		_gameplayExceptionReporter.Run(
			nameof(IGameplayModule.OnUnloading),
			() => _boundGameplayModule?.OnUnloading(_boundGameplayWorld));
		// Features the module forgot to unregister must not outlive it: they hold its types.
		_renderFeatures?.UnregisterWorld(_boundGameplayWorld);
		// Only the world's own sounds: music plays on through a scene load. Stopping Play mode stops everything, in
		// UpdateAudioLifecycle.
		_audioRuntime.StopSceneAudio();
		for (var index = _registeredGameplaySystems.Count - 1; index >= 0; index--)
		{
			var system = _registeredGameplaySystems[index];
			if (system is IWorldRemovedListener listener)
				_gameplayExceptionReporter.Run(nameof(IWorldRemovedListener.OnWorldRemoved), () => listener.OnWorldRemoved(_boundGameplayWorld));
			_worldManager.RemoveSystem(system);
		}

		_registeredGameplaySystems.Clear();
		_boundGameplayWorld = null;
		_boundGameplayModule = null;
		_boundGameplayGeneration = 0;
	}

	private static Entity CreateEditorCamera(World world)
	{
		var camera = new Camera
		{
			ScreenResolution = Screen.CurrentResolution
		};
		camera.SetPerspective(EditorCameraFov);

		var target = Vector3.Zero;
		var up = Vector3.UnitY;
		var view = CreateLookAtLeftHanded(EditorCameraPosition, target, up);
		Matrix4x4.Invert(view, out var worldTransform);

		var entity = world.CreateEntity("Editor Camera", worldTransform);
		world.AddComponent(entity, camera);
		world.AddComponent(entity, new EditorCameraMover { View = RenderViewId.Primary });
		return entity;
	}

	private static Matrix4x4 CreateLookAtLeftHanded(Vector3 position, Vector3 target, Vector3 up)
	{
		var zAxis = Vector3.Normalize(target - position);
		var xAxis = Vector3.Normalize(Vector3.Cross(up, zAxis));
		var yAxis = Vector3.Cross(zAxis, xAxis);

		return new Matrix4x4(
			xAxis.X, yAxis.X, zAxis.X, 0.0f,
			xAxis.Y, yAxis.Y, zAxis.Y, 0.0f,
			xAxis.Z, yAxis.Z, zAxis.Z, 0.0f,
			-Vector3.Dot(xAxis, position),
			-Vector3.Dot(yAxis, position),
			-Vector3.Dot(zAxis, position),
			1.0f);
	}
}
