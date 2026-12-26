using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using WolfEngine.ECS;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Features;
using WolfEngine.Rendering.Passes;
using WolfEngine.Rendering.Splash;
using WolfEngine.Rendering.UI;
using WolfEngine.Mathematics;
using WolfEngine.Profiling;
using WolfEngine.Utility;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering;

/// <summary>
/// Entry point for recording and executing passes in the renderer's frame graph.
/// Responsible for owning pass order, compiling transient resources, and dispatching execution.
/// </summary>
internal sealed class RenderGraph : IRenderResourceScheduler, IRenderViewHost
{
	/// <summary>The game thread's render features; the snapshot carries them to this graph.</summary>
	internal RenderFeatureRegistry RenderFeatures { get; }

	private readonly RenderGraphResourceRegistry _resourceRegistry;
	// Pass names are close to a fixed set, so their profiler labels are built once rather than every frame.
	private const int MaxPassProfileLabels = 1024;
	private readonly Dictionary<string, string> _passProfileLabels = new(StringComparer.Ordinal);
	// Handed to every pass in turn rather than one allocated per pass per frame.
	private RenderGraphContext? _passContext;
	private readonly RenderGraphFrameBuilder _frameBuilder;
	private readonly AutoExposurePass _autoExposurePass;
	private readonly IRenderer _renderer;
	private readonly IArenaAllocator _arenaAllocator;
	private readonly List<RenderGraphPass> _passes = new();
	private readonly Queue<RenderGraphPass> _passPool = new();
	private readonly RenderGraphCompiler _compiler;
	private readonly FrameSnapshotBuffer _snapshotBuffer = new();
	private const double WindClockWrapSeconds = 16384.0;
	private readonly System.Diagnostics.Stopwatch _windClock = System.Diagnostics.Stopwatch.StartNew();
	private float _windTimeOverrideSeconds = float.NaN;
	// Views the current Execute runs, and the scene data built for each.
	private readonly List<RenderViewId> _executedViews = new();
	// Which view's encoded scene colour a scene-colour frame capture reads back. Written by automation on the game
	// thread, read once per frame on the render thread.
	private int _sceneCaptureViewValue = RenderViewId.Primary.Value;

	// Views OnRender records this frame, and the imported output target of each.
	private readonly List<RenderViewId> _recordedViews = new();
	private readonly Dictionary<RenderViewId, RenderGraphResourceHandle> _sceneColorHandles = new();
	private readonly Dictionary<RenderViewId, SceneDrawData?> _sceneDataByView = new();
	private readonly IUiFrameProvider _uiFrameProvider;
	private readonly HeldUiFrame _uiFrame = new();
	private readonly IGameplayUiFrameProvider _gameplayUiFrameProvider;
	private GameplayUiRenderFrame _gameplayUiFrame = GameplayUiRenderFrame.Empty;
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly RenderPresentationOptions _presentationOptions;
	private readonly IMainThreadDispatcher _mainThreadDispatcher;
	private readonly EditorFrameCoordinator _editorFrameCoordinator;
	private readonly RenderFrameCoordinator _renderFrameCoordinator;
	private readonly GpuDrawResources _gpuDrawResources;
	private readonly GpuDrawHardeningStats _hardeningStats;
	private readonly GpuProfiler _gpuProfiler;
	private readonly GameplayUiGpuRenderer _gameplayUiRenderer;
	private readonly UiCompositor _uiCompositor;
	private readonly SplashScreen _splashScreen;
	private readonly SplashScreenRenderer _splashScreenRenderer;
	private readonly ShaderSource _shaderSource;
	private long _pendingShaderRevision;
	private readonly RenderViewRegistry _viewRegistry = new();
	private RenderViewState _view = null!;
	// The view whose passes are being recorded, or None while recording shared passes.
	private RenderViewId _recordingView;
	private readonly int _gpuHardeningLogInterval;
	// Populated from the snapshot buffer at the top of every frame, before anything reads them.
	// Execute() still null-checks _activeSnapshot defensively for the pre-first-frame case.
	private FrameSnapshot _currentSnapshot = null!;
	private FrameSnapshot _activeSnapshot = null!;
	private long _lastObservedEditorFrameSequence;
	// Counts frames that ran the graph. Temporal jitter and GPU profiling advance with it, so it does not move on
	// frames that only present the UI.
	private int _frameIndex;
	private GpuProfileFrameCapture? _gpuFrameCapture;
	private int _gpuCaptureRequested;
	private bool _gpuCaptureActive;
	private RayTracingSceneState _latestRayTracingSceneState = RayTracingSceneState.Empty;
	private FoliageDrawStatsBox _latestFoliageStats = new(default);

	private readonly object _resourceSync = new();
	private readonly HashSet<Texture> _pendingTextures = new(new ReferenceComparer<Texture>());
	private readonly MaterialUploadQueue _materialUploads = new();
	private readonly MaterialUploadTarget _materialUploadTarget;
	// The materials the last upload built, kept to avoid allocating a list every frame.
	private readonly List<Material> _uploadedMaterials = new();
	// Weak, so that an unloaded texture goes.
	private readonly WeaklyOwnedResources<Texture, ITextureResources> _textureResources = new();
	private int _lastObservedFullCollection;
	// Render frames until a requested full collection; 0 when none is requested. See CollectAfterWorldRemoved.
	private int _framesUntilCollection;
	// A removed world stays reachable a few frames longer, through the snapshots in flight.
	private const int RemovedWorldCollectionDelayFrames = 8;

	// New textures upload at most this much per frame, so that loading a cell's textures doesn't hold a frame up.
	private const long TextureUploadBytesPerFrame = 16L * 1024 * 1024;

	// Of a larger backlog, such as a whole scene's textures, one part in this many uploads per frame.
	private const int TextureBacklogParts = 16;
	private readonly ConcurrentQueue<Mesh> _ensureMeshQueue = new();
	// Materials uploaded since the last frame that ran the graph, which the snapshot databases have yet to hear about.
	private readonly HashSet<Material> _materialsChangedSinceScene = new(new ReferenceComparer<Material>());

	public RenderGraph(
		RenderGraphResourceRegistry resourceRegistry,
		IRenderer renderer,
		IArenaAllocator arenaAllocator,
		GpuDrawResources gpuDrawResources,
		GpuDrawHardeningStats hardeningStats,
		GpuProfiler gpuProfiler,
		IUiFrameProvider uiFrameProvider,
		IGameplayUiFrameProvider gameplayUiFrameProvider,
		EditorViewportStateBus viewportStateBus,
		EditorFrameCoordinator editorFrameCoordinator,
		RenderFrameCoordinator renderFrameCoordinator,
		IMainThreadDispatcher mainThreadDispatcher,
		IImGuiRenderer imGuiRenderer,
		GameplayUiGpuRenderer gameplayUiRenderer,
		ShaderSource shaderSource,
		BindlessResourceRegistry bindlessResourceRegistry,
		IDrawRecordEncoder drawRecordEncoder,
		IGpuDrawDiagnosticsSampler gpuDrawDiagnosticsSampler,
		RenderPresentationOptions? presentationOptions = null,
		RenderFeatureRegistry? renderFeatures = null,
		SplashScreen? splashScreen = null)
	{
		RenderFeatures = renderFeatures ?? new RenderFeatureRegistry();
		_resourceRegistry = resourceRegistry;
		_renderer = renderer;
		_arenaAllocator = arenaAllocator;
		_shaderSource = shaderSource ?? throw new ArgumentNullException(nameof(shaderSource));
		_pendingShaderRevision = shaderSource.AppliedRevision;
		var passSet = new RenderGraphPassSet(
			renderer,
			shaderSource,
			bindlessResourceRegistry,
			gpuDrawResources,
			hardeningStats,
			drawRecordEncoder,
			gpuDrawDiagnosticsSampler);
		_autoExposurePass = passSet.AutoExposurePass;
		_frameBuilder = new(
			resourceRegistry,
			renderer,
			passSet,
			gpuDrawResources,
			gameplayUiRenderer,
			shaderSource,
			_viewRegistry);
		_gpuDrawResources = gpuDrawResources;
		_hardeningStats = hardeningStats ?? throw new ArgumentNullException(nameof(hardeningStats));
		_gpuProfiler = gpuProfiler ?? throw new ArgumentNullException(nameof(gpuProfiler));
		_uiCompositor = new UiCompositor(imGuiRenderer ?? throw new ArgumentNullException(nameof(imGuiRenderer)));
		_splashScreen = splashScreen ?? new SplashScreen();
		_splashScreenRenderer = new SplashScreenRenderer(shaderSource, bindlessResourceRegistry, renderer);
		_gameplayUiRenderer = gameplayUiRenderer ?? throw new ArgumentNullException(nameof(gameplayUiRenderer));
		_uiFrameProvider = uiFrameProvider;
		_gameplayUiFrameProvider = gameplayUiFrameProvider ?? throw new ArgumentNullException(nameof(gameplayUiFrameProvider));
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		_presentationOptions = presentationOptions ?? new RenderPresentationOptions();
		// The process-wide presentation mode describes the primary view; further views choose their own.
		_viewRegistry.GetOrCreate(RenderViewId.Primary).Output =
			_presentationOptions.OutputMode == RenderOutputMode.FullWindow
				? RenderViewOutput.Backbuffer
				: RenderViewOutput.Texture;
		_editorFrameCoordinator =
			editorFrameCoordinator ?? throw new ArgumentNullException(nameof(editorFrameCoordinator));
		_renderFrameCoordinator =
			renderFrameCoordinator ?? throw new ArgumentNullException(nameof(renderFrameCoordinator));
		_mainThreadDispatcher = mainThreadDispatcher;
		_mainThreadDispatcher.WorkQueued += _editorFrameCoordinator.WakeRenderThread;
		_compiler = new(resourceRegistry);
		_gpuHardeningLogInterval = GraphicsConfig.GpuHardeningLogIntervalFrames;
		_materialUploadTarget = new MaterialUploadTarget(this);
		shaderSource.Provider.RevisionChanged += revision => Interlocked.Exchange(ref _pendingShaderRevision, revision);
	}


	public RenderGraphBuilder AddPass(string name, PassKind kind)
	{
		var pass = _passPool.Count > 0 ? _passPool.Dequeue() : new RenderGraphPass();
		var passName = _recordingView.IsValid ? _viewRegistry.GetOrCreate(_recordingView).QualifyPassName(name) : name;
		pass.Configure(passName, kind, _recordingView);
		_passes.Add(pass);
		return new(pass, _resourceRegistry);
	}

	/// <summary>
	/// Tags every pass added until <see cref="EndViewRecording"/> as belonging to <paramref name="view"/>.
	/// Passes added outside a view recording are shared by every view.
	/// </summary>
	internal void BeginViewRecording(RenderViewId view)
	{
		if (_recordingView.IsValid)
		{
			throw new InvalidOperationException($"Already recording {_recordingView}; view recordings do not nest.");
		}

		_recordingView = view;
	}

	internal void EndViewRecording() => _recordingView = RenderViewId.None;

	internal IReadOnlyList<RenderGraphPass> Passes => _passes;

	/// <summary>The frame's resources, for a pass that creates its own transient intermediates as it adds its nodes.</summary>
	internal RenderGraphResourceRegistry Resources => _resourceRegistry;

	/// <summary>The view state shared with the frame builder; exposed so tests can build a builder over it.</summary>
	internal RenderViewRegistry ViewRegistry => _viewRegistry;

	public void Execute()
	{
		ApplyPendingShaderReload();
		// Compile barriers before execution. Viewport resolution below already materializes transient textures,
		// so alias slots have to be assigned first; the final states are only committed once nothing can abandon
		// the frame.
		_compiler.Compile(_passes);

		// Every view this graph executes: the bound one, which runs the shared passes and publishes state even
		// when it recorded nothing, then any other view whose passes were recorded, in recording order.
		var boundView = _view.View;
		_executedViews.Clear();
		_executedViews.Add(boundView);
		for (var i = 0; i < _passes.Count; i++)
		{
			var passView = _passes[i].View;
			if (passView.IsValid && _executedViews.Contains(passView) == false)
			{
				_executedViews.Add(passView);
			}
		}

		_frameBuilder.BeginViewportResolve();
		for (var i = 0; i < _executedViews.Count; i++)
		{
			SelectView(_executedViews[i]);
			ResolveViewProjection();
			var viewProjection = default(ViewProjection);
			var renderView = _activeSnapshot?.GetOrCreateView(_view.View);
			if (renderView is not null &&
			    renderView.Camera.ScreenResolution.X > 0 && renderView.Camera.ScreenResolution.Y > 0 &&
			    Matrix4x4.Invert(renderView.CameraWorldTransform.LocalToWorld, out var view))
			{
				ViewProjection.TryCreate(view, _view.ResolvedProjection, out viewProjection);
			}
			_frameBuilder.PrepareSceneViewport(viewProjection);
		}

		SelectView(boundView);

		var device = _renderer.GetGfxDevice();
		var profilerBackend = (device as IGpuProfilerDevice)?.GpuProfilerBackend;

		var frameSnapshot = _activeSnapshot;
		if (frameSnapshot is null)
		{
			ReleasePasses();
			return;
		}

		// Scene data per executed view, each against its own camera, lights and history.
		_sceneDataByView.Clear();
		for (var i = 0; i < _executedViews.Count; i++)
		{
			SelectView(_executedViews[i]);
			if (TryBuildSceneData(frameSnapshot.GetOrCreateView(_view.View), out var viewSceneData) == false)
			{
				SelectView(boundView);
				ReleasePasses();
				return;
			}

			_sceneDataByView[_view.View] = viewSceneData;
		}

		SelectView(boundView);
		var snapshot = frameSnapshot.GetOrCreateView(boundView);
		var sceneData = _sceneDataByView[boundView];

		// Shared preparation and presentation passes do not need a scene camera. In particular, the
		// procedural sky may be prepared while the editor shows only its loading UI. A view pass does
		// need scene data, so abandon the frame if that view's camera is invalid.
		if (_passes.Any(p => p.View.IsValid && _sceneDataByView[p.View] is null))
		{
			ReleasePasses();
			return;
		}

		// The passes are recorded and submitted from here on, so the states they leave resources in become the
		// tracked ones. An abandoned frame submits nothing and must leave them as they were.
		_compiler.CommitFinalStates();

		// Sealed by OnRender once the UI submission that follows the graph has joined it.
		_gpuFrameCapture = _gpuProfiler.BeginFrame((ulong)_frameIndex);
		var gpuFrameCapture = _gpuFrameCapture;
		var commandList = _passes.Count == 0
			? null
			: _passes[0].Kind == PassKind.Graphics
				? device.BeginGraphics()
				: device.BeginCompute();
		commandList?.SetBindlessTable(device.GlobalTable);
		foreach (var pass in _passes)
		{
			using (FrameProfiler.Instance.Measure(GetPassProfileLabel(pass.Name)))
			{
				// Materialize resources used by this pass
				for (var i = 0; i < pass.Reads.Count; i++)
				{
					_resourceRegistry.GetResource(pass.Reads[i]);
				}

				for (var i = 0; i < pass.Writes.Count; i++)
				{
					_resourceRegistry.GetResource(pass.Writes[i]);
				}

				if (commandList is null)
				{
					throw new InvalidOperationException("The render graph command list was not created.");
				}
				if (gpuFrameCapture is not null && profilerBackend is IGpuProfilerCaptureBackend captureBackend)
				{
					captureBackend.Attach(commandList, gpuFrameCapture.AddPass(pass.Name));
				}

				commandList.BeginEvent(pass.Name);

				// Inject barriers before the pass executes, as one batch so the backend can collapse a
				// pass's transitions into a single flush rather than one per resource.
				commandList.Barriers(pass.BarrierSpan);

				// A view pass runs against its own view's state, because pass callbacks read it when they execute.
				// Shared passes run against the bound view, not whichever view happened to execute last.
				var passView = pass.View.IsValid ? pass.View : boundView;
				var passSnapshot = snapshot;
				var passSceneData = sceneData;
				if (pass.View.IsValid)
				{
					passSnapshot = frameSnapshot.GetOrCreateView(pass.View);
					passSceneData = _sceneDataByView[pass.View];
				}

				_frameBuilder.BindView(passView);

				// The buffers the CPU fills for this pass are the pass's own view's.
				_gpuDrawResources.ActiveViewIndex = passSnapshot.View.Index;

				// Execute the pass with the command list and scene data
				var context = _passContext ??= new RenderGraphContext(_resourceRegistry, pass);
				context.BeginPass(pass);
				context.CommandList = commandList;
				// Null on frames with no valid scene camera; the guard above excludes view passes,
				// and RenderGraphContext.SceneData throws if a shared pass reads it unexpectedly.
				context.SceneData = passSceneData!;
				context.GpuDrawDatabase = passSnapshot.GpuDrawDatabase;
				context.FrameSnapshot = frameSnapshot;
				context.ViewSnapshot = passSnapshot;
				context.ViewState = _viewRegistry.GetOrCreate(passView);
				context.Device = device;
				context.SharedResources = _frameBuilder.SharedResources;
				pass.Execute(context);
				commandList.EndEvent();
			}
		}
		if (commandList is not null)
		{
			device.Submit(commandList);
		}

		SelectView(boundView);
		_gpuDrawResources.ActiveViewIndex = boundView.Index;
		ReleasePasses();
	}

	private void ApplyPendingShaderReload()
	{
		var revision = Interlocked.Read(ref _pendingShaderRevision);
		if (revision == _shaderSource.AppliedRevision) return;
		var device = _renderer.GetGfxDevice();
		device.WaitForIdle();
		device.ClearPipelineCache();
		_materialUploads.InvalidateAll();

		// Last: kernels, graphics shaders and shader variant sets rebuild from the new shaders on their next use,
		// which can only be after this point, so none of them can hold a pipeline the cache clear just disposed.
		_shaderSource.ApplyRevision(revision);
	}

	/// <summary>
	/// Builds scene data for the selected view. Returns false when the frame has to be abandoned; true with
	/// null scene data when the view's camera cannot be inverted, which callers treat as no scene this frame.
	/// </summary>
	private bool TryBuildSceneData(RenderViewSnapshot snapshot, out SceneDrawData? sceneData)
	{
		// Build scene data from snapshot
		sceneData = null;
		var world = snapshot.CameraWorldTransform.LocalToWorld;
		var taaEnabled = snapshot.Config.AntiAliasing.Enabled;
		// FSR3 owns the sequence length: eight phases at native resolution, growing with the square of the
		// upscale ratio so each display pixel still receives the same number of jittered samples.
		var phaseCount = snapshot.Config.AntiAliasing.Mode == AntiAliasingMode.Fsr3
			? Fsr3Constants.GetJitterPhaseCount(_view.SceneRenderSize.X, _view.SceneDisplaySize.X)
			: Math.Max(1, snapshot.Config.AntiAliasing.Taa.PhaseCount);
		var jitterPixels = taaEnabled
			? TemporalJitter.GetHaltonJitterPixels(
				(ulong)_frameIndex,
				phaseCount)
			: Vector2.Zero;
		var previousJitterPixels = taaEnabled && _frameIndex > 0
			? TemporalJitter.GetHaltonJitterPixels(
				(ulong)(_frameIndex - 1),
				phaseCount)
			: jitterPixels;
		var jitterNdc = TemporalJitter.GetJitterNdc(jitterPixels, _view.SceneRenderSize);
		var jitteredProjection = taaEnabled
			? TemporalJitter.ApplyProjectionJitter(_view.RenderProjection, jitterNdc)
			: _view.RenderProjection;
		if (Matrix4x4.Invert(world, out var view) &&
		    Matrix4x4.Decompose(world, out _, out _, out var cameraPosition) &&
		    Matrix4x4.Invert(jitteredProjection, out var invProjection))
		{
			_view.RenderLights.Clear();
			for (var i = 0; i < snapshot.LightPackets.Count; i++)
			{
				var lightPacket = snapshot.LightPackets[i];
				var lightTransform = lightPacket.Transform;
				lightTransform.Translation -= cameraPosition;
				_view.RenderLights.Add(new LightPacket(lightPacket.Light, lightTransform));
			}

			// Remove camera translation from the view matrix since objects are camera-relative
			view.Translation = Vector3.Zero;
			var viewProjection = view * jitteredProjection;
			var unjitteredViewProjection = view * _view.RenderProjection;
			if (Matrix4x4.Invert(viewProjection, out var invViewProjection) == false)
			{
				return false;
			}

			var hasPreviousCameraState = TryCreatePreviousCameraState(
				snapshot,
				unjitteredViewProjection,
				_view.RenderProjection,
				_view.HasPreviousRenderProjection ? _view.PreviousRenderProjection : _view.RenderProjection,
				cameraPosition,
				out var previousProjection,
				out var previousViewProjection,
				out var previousCameraOrigin);
			var projectionChanged = hasPreviousCameraState &&
			                        TemporalJitter.HasProjectionChanged(
				                        _view.RenderProjection,
				                        previousProjection);

			var wind = WindFrameState.FromConfig(snapshot.Config.Wind, GetWindTimeSeconds());
			sceneData = new(
				view,
				viewProjection,
				_view.RenderProjection,
				unjitteredViewProjection,
				previousProjection,
				previousViewProjection,
				invProjection,
				invViewProjection,
				cameraPosition,
				previousCameraOrigin,
				_view.SceneRenderSize,
				snapshot.Camera.EffectiveNearPlane,
				snapshot.Camera.EffectiveFarPlane,
				jitterPixels,
				previousJitterPixels,
				jitterNdc,
				hasPreviousCameraState == false ||
				projectionChanged ||
				(taaEnabled && (!_view.SceneDataPreviousTaaEnabled ||
				 _view.SceneDataPreviousAntiAliasingMode != snapshot.Config.AntiAliasing.Mode ||
				 _view.PreviousJitterPhaseCount != phaseCount)),
				_view.RenderLights,
				snapshot.DecalPackets,
				snapshot.FogVolumePackets,
				snapshot.OutlinePackets)
			{
				// TAA with a reduced render scale is a spatial upscale, so it keeps the render resolution's mips.
				MaterialMipBias = snapshot.Config.AntiAliasing.UsesFsr3
					? Fsr3Constants.GetMaterialMipBias(_view.SceneRenderSize.X, _view.SceneDisplaySize.X)
					: 0.0f,
				SunLightAttenuation = SunLightAttenuation.ForSky(snapshot.Config.Sky, cameraPosition.Y),
				Wind = wind,
				PreviousWind = _view.HasPreviousWind ? _view.PreviousWind : wind,
				Water = snapshot.Water,
				WaterTimeSeconds = GetWindTimeSeconds()
			};

			_view.PreviousWind = wind;
			_view.HasPreviousWind = true;

			_view.PreviousRenderProjection = _view.RenderProjection;
			_view.HasPreviousRenderProjection = true;
			_view.SceneDataPreviousTaaEnabled = taaEnabled;
			_view.SceneDataPreviousAntiAliasingMode = snapshot.Config.AntiAliasing.Mode;
			_view.PreviousJitterPhaseCount = phaseCount;
		}

		return true;
	}

	/// <summary>
	/// Holds the wind clock at <paramref name="seconds"/>, or releases it with null, so captures and timings can
	/// compare the same wind pose. In memory only.
	/// </summary>
	public void SetWindTimeOverride(float? seconds)
	{
		var value = seconds.HasValue && float.IsFinite(seconds.Value) ? seconds.Value : float.NaN;
		Volatile.Write(ref _windTimeOverrideSeconds, value);
	}

	/// <summary>The held wind time, or null while the wind clock runs.</summary>
	public float? WindTimeOverride
	{
		get
		{
			var value = Volatile.Read(ref _windTimeOverrideSeconds);

			return float.IsNaN(value) ? null : value;
		}
	}

	/// <summary>
	/// Seconds on the wind clock, shared by every view so they agree. Wrapped well before float precision suffers.
	/// </summary>
	private float GetWindTimeSeconds()
	{
		var held = Volatile.Read(ref _windTimeOverrideSeconds);
		if (float.IsNaN(held) == false)
		{
			return held;
		}

		return (float)(_windClock.Elapsed.TotalSeconds % WindClockWrapSeconds);
	}

	/// <summary>
	/// Makes scene-colour frame captures read <paramref name="view"/>'s image instead of the primary view's. A view
	/// that did not record in the captured frame falls back to the primary, so a capture never reads a stale image.
	/// </summary>
	public RenderViewId SceneCaptureView => new(Volatile.Read(ref _sceneCaptureViewValue));

	public void SetSceneCaptureView(RenderViewId view)
	{
		if (view.IsValid == false)
		{
			throw new ArgumentException("A capture needs a valid view.", nameof(view));
		}

		Volatile.Write(ref _sceneCaptureViewValue, view.Value);
	}

	private RenderGraphResourceHandle ResolveSceneCaptureHandle()
	{
		var captureView = new RenderViewId(Volatile.Read(ref _sceneCaptureViewValue));
		if (captureView != RenderViewId.Primary &&
		    _recordedViews.Contains(captureView) &&
		    _viewRegistry.TryGet(captureView, out var state))
		{
			return state.FrameResources.EncodedSceneColor;
		}

		return _frameBuilder.GetCaptureColorHandle();
	}

	/// <summary>
	/// The image a scene-colour capture reads on a frame that runs no graph: the capture view's last presented
	/// image, which is what the UI is showing for it. Falls back to the primary view, as on a frame that does.
	/// </summary>
	private RenderGraphResourceHandle ResolveHeldSceneCaptureHandle()
	{
		var captureView = new RenderViewId(Volatile.Read(ref _sceneCaptureViewValue));
		if (_viewRegistry.TryGet(captureView, out var state) == false)
		{
			state = _viewRegistry.GetOrCreate(RenderViewId.Primary);
		}

		if (state.PresentedSceneTarget.TryGetCurrent(out var texture, out _, out _) == false)
		{
			return default;
		}

		return _resourceRegistry.ImportTexture(
			texture,
			takeOwnership: false,
			initialState: state.PresentedSceneTarget.CurrentState);
	}

	/// <summary>The snapshot's existing entry for <paramref name="view"/>, without creating one.</summary>
	private static RenderViewSnapshot FindView(FrameSnapshot snapshot, RenderViewId view)
	{
		for (var i = 0; i < snapshot.Views.Count; i++)
		{
			if (snapshot.Views[i].View == view)
			{
				return snapshot.Views[i];
			}
		}

		throw new InvalidOperationException($"The frame snapshot has no entry for {view}.");
	}

	/// <summary>Points both the graph and the frame builder at <paramref name="view"/>'s state.</summary>
	private void SelectView(RenderViewId view)
	{
		_view = _viewRegistry.GetOrCreate(view);
		_frameBuilder.BindView(view);
	}

	private static bool TryCreatePreviousCameraState(
		RenderViewSnapshot snapshot,
		in Matrix4x4 fallbackViewProjection,
		in Matrix4x4 fallbackProjection,
		in Matrix4x4 previousRenderProjection,
		in Vector3 fallbackCameraOrigin,
		out Matrix4x4 previousProjection,
		out Matrix4x4 previousViewProjection,
		out Vector3 previousCameraOrigin)
	{
		if (snapshot.HasPreviousCameraState == false ||
		    Matrix4x4.Invert(snapshot.PreviousCameraWorldTransform.LocalToWorld, out var previousView) == false ||
		    Matrix4x4.Decompose(snapshot.PreviousCameraWorldTransform.LocalToWorld, out _, out _,
			    out previousCameraOrigin) == false)
		{
			previousProjection = fallbackProjection;
			previousViewProjection = fallbackViewProjection;
			previousCameraOrigin = fallbackCameraOrigin;
			return false;
		}

		previousView.Translation = Vector3.Zero;
		previousProjection = previousRenderProjection;
		previousViewProjection = previousView * previousProjection;
		return true;
	}

	/// <summary>
	/// Resolves the projection for the view being recorded from its own render size. The camera component's
	/// baked projection carries whatever aspect was last written into it by a global, which is only right for
	/// one view; a degenerate render size means the scene is not being drawn, so the baked value stands in.
	/// </summary>
	private void ResolveViewProjection()
	{
		if (_activeSnapshot is not { } frameSnapshot)
		{
			return;
		}
		var snapshot = frameSnapshot.GetOrCreateView(_view.View);

		_view.ResolvedProjection = _view.SceneRenderSize.X > 0 && _view.SceneRenderSize.Y > 0
			? snapshot.Camera.GetPerspective(_view.SceneRenderSize)
			: snapshot.Camera.Perspective;
		_view.RenderProjection = snapshot.Camera.GetRenderProjection(
			_view.SceneRenderSize.X > 0 && _view.SceneRenderSize.Y > 0
				? _view.SceneRenderSize
				: snapshot.Camera.ScreenResolution);
	}

	// View lifecycle runs on the render thread, between frames, because it creates and retires render-thread state
	// — history, targets, command sets, per-view buffers — that passes use while they execute. Invoke runs inline
	// when already on the render thread, as when the standalone runtime creates its view before rendering starts.
	public RenderViewId CreateView(in RenderViewDescriptor descriptor)
	{
		var world = descriptor.World;
		var name = descriptor.Name;
		var output = descriptor.Output;
		return _mainThreadDispatcher.Invoke(() => _viewRegistry.Create(world, name, output).View);
	}

	internal static bool IsViewSnapshotCurrent(RenderViewState state, RenderViewSnapshot snapshot) =>
		state.World is null ||
		(ReferenceEquals(state.World, snapshot.BoundWorld) && state.BindingGeneration == snapshot.BindingGeneration);

	public bool RebindView(RenderViewId view, World world)
	{
		ArgumentNullException.ThrowIfNull(world);
		return _mainThreadDispatcher.Invoke(() =>
		{
			var changed = _viewRegistry.TryGetBinding(view, out var previous, out _) && !ReferenceEquals(previous, world);
			var rebound = _viewRegistry.Rebind(view, world);
			if (rebound && changed && view == RenderViewId.Primary) _frameBuilder.ResetRayTracingScene();
			return rebound;
		});
	}

	public bool DestroyView(RenderViewId view)
	{
		if (view == RenderViewId.Primary)
		{
			return false;
		}

		return _mainThreadDispatcher.Invoke(() => DestroyViewOnRenderThread(view));
	}

	private bool DestroyViewOnRenderThread(RenderViewId view)
	{

		var released = _viewRegistry.Release(view, _renderer.GetGfxDevice());
		if (released)
		{
			_frameBuilder.ReleaseViewDrawResources(view);
			_gpuDrawResources.ReleaseView(_renderer.GetGfxDevice(), view.Index);
			_viewportStateBus.RemoveView(view);
		}

		return released;
	}

	public bool TryGetViewTexture(RenderViewId view, out nint textureId, out Int2 size)
	{
		if (_viewRegistry.TryGet(view, out var state) == false)
		{
			textureId = 0;
			size = Int2.Zero;
			return false;
		}

		var resolved = state.ResolvedSceneViewportState;
		textureId = resolved.TextureId;
		size = resolved.RenderSizePixels;
		return textureId != 0;
	}

	public bool TryGetViewForWorld(World world, out RenderViewId view) =>
		_viewRegistry.TryGetViewForWorld(world, out view);

	internal bool TryGetViewBinding(RenderViewId view, out World world, out long bindingGeneration) =>
		_viewRegistry.TryGetBinding(view, out world, out bindingGeneration);

	public IReadOnlyList<RenderViewId> Views => _viewRegistry.ViewIds;

	public void Startup(Action startup, Action<float> update)
	{
		try
		{
			// The renderer may render on a thread of its own; work queued for the main thread runs on that one.
			_renderer.Run(
				() =>
				{
					_mainThreadDispatcher.BindToCurrentThread();
					PipelinePrewarm.Start(_renderer.GetGfxDevice(), _shaderSource.GetRegisteredKernels());
					startup();
				},
				update,
				OnRender);
		}
		finally
		{
			// Rendering stopped; teardown that queues main-thread work runs it on this thread, as before rendering.
			_mainThreadDispatcher.BindToCurrentThread();
			_mainThreadDispatcher.ExecutePending();
		}
	}

	/// <summary>Starts rendering on the calling thread without taking it over. See <see cref="IRenderer.Start"/>.</summary>
	public void Start(Action startup, Action<float> update)
	{
		_mainThreadDispatcher.BindToCurrentThread();
		_renderer.Start(startup, update, OnRender);
	}

	public bool RenderFrame()
	{
		return _renderer.RunFrame();
	}

	public void Stop()
	{
		_renderer.Stop();
	}

	public bool TryBeginSnapshotWrite(out FrameSnapshot snapshot)
	{
		return _snapshotBuffer.TryBeginWrite(out snapshot);
	}

	public bool TryPublishSnapshot()
	{
		return _snapshotBuffer.TryPublishWrite();
	}

	public void CompleteSnapshotPublishing()
	{
		_snapshotBuffer.Complete();
	}

	public void OnRender(float deltaTime)
	{
		FrameProfiler.Instance.BeginFrame("Render Frame");
		if (_renderer.GetGfxDevice() is IGpuSubmissionTimeline submissionTimeline)
		{
			submissionTimeline.PumpCompleted();
		}

		var gpuProfilerBackend = (_renderer.GetGfxDevice() as IGpuProfilerDevice)?.GpuProfilerBackend;
		_gpuProfiler.SetBackendAvailability(
			gpuProfilerBackend?.IsSupported == true,
			gpuProfilerBackend?.UnsupportedReason ?? "The active graphics backend does not support GPU profiling.");
		using (FrameProfiler.Instance.Measure("Upload resources"))
		{
			ReleaseCollectedResources();
			var changedTextures = new List<Texture>();
			ProcessPendingTextures(changedTextures);
			if (changedTextures.Count > 0)
			{
				_materialUploads.InvalidateDependents(changedTextures);
			}

			_uploadedMaterials.Clear();
			_materialUploads.Upload(_materialUploadTarget, _uploadedMaterials);
			for (var i = 0; i < _uploadedMaterials.Count; i++)
			{
				_materialsChangedSinceScene.Add(_uploadedMaterials[i]);
			}

			_uploadedMaterials.Clear();

			while (_ensureMeshQueue.TryDequeue(out var mesh))
			{
				if (mesh is null)
				{
					continue;
				}

				_renderer.EnsureMeshResources(mesh);
			}
		}

		_mainThreadDispatcher.ExecutePending();

		// While the splash owns the window the game is still loading and publishes no frames, so the splash is drawn
		// without waiting for one. Loading keeps queueing uploads and main-thread work, which run above every frame.
		var splashFrame = _splashScreen.BeginFrame(Stopwatch.GetTimestamp());
		if (splashFrame.Exclusive)
		{
			// Whoever publishes frames meanwhile (the editor under a held splash) waits for the renderer to take each
			// frame and its snapshot, so take them without drawing them; the scene resumes from the latest.
			_lastObservedEditorFrameSequence = _editorFrameCoordinator.ObservePublished();
			if (_snapshotBuffer.TryConsumeLatest(out var heldSnapshot))
			{
				_currentSnapshot = heldSnapshot;
			}

			PresentSplashScreen(splashFrame);
			FrameProfiler.Instance.EndFrame();
			return;
		}

		bool framePublished;
		using (FrameProfiler.Instance.Measure("Wait For Editor Frame"))
		{
			framePublished = _editorFrameCoordinator.TryWaitForNextFrame(
				_lastObservedEditorFrameSequence,
				_mainThreadDispatcher.ExecutePending,
				out _lastObservedEditorFrameSequence);
		}

		if (framePublished == false)
		{
			FrameProfiler.Instance.EndFrame();
			return;
		}

		// A frame runs the graph only for a snapshot it has not drawn. Without one it presents the UI over each view's
		// last image: the editor publishes a snapshot only when the scene is due, so the UI can update more often
		// than the scene is drawn.
		var sceneFrame = _snapshotBuffer.TryConsumeLatest(out var snapshot);
		if (sceneFrame == false)
		{
			snapshot = _currentSnapshot;
		}
		_currentSnapshot = snapshot;
		_activeSnapshot = snapshot;
		var primarySnapshot = snapshot.GetOrCreateView(RenderViewId.Primary);
		var primaryView = _viewRegistry.GetOrCreate(RenderViewId.Primary);
		if (!IsViewSnapshotCurrent(primaryView, primarySnapshot))
		{
			// Play can end in the UI after snapshot publication. Keep the last presented image until
			// the new binding has a snapshot; presenting an empty viewport exposes ImGui's fallback texture.
			FrameProfiler.Instance.EndFrame();
			return;
		}

		// A backbuffer view draws the scene into the window target and the UI goes over it, so that target cannot
		// keep last frame's scene without also keeping last frame's UI. Such a view draws every frame it presents.
		if (primaryView.Output == RenderViewOutput.Backbuffer)
		{
			sceneFrame = true;
		}

		_resourceRegistry.SetDevice(_renderer.GetGfxDevice());
		_gpuDrawResources.EnsureCreated(_renderer.GetGfxDevice());
		_view = _viewRegistry.GetOrCreate(RenderViewId.Primary);
		_view.SceneRenderTarget.Advance(_renderer.GetGfxDevice());

		using (FrameProfiler.Instance.Measure("Begin Frame"))
		{
			_renderer.BeginFrame();
		}

		if (sceneFrame)
		{
			BeginGpuCaptureIfRequested();
		}

		using (FrameProfiler.Instance.Measure("Build Frame"))
		{
			_resourceRegistry.BeginFrame();
			ReleasePasses();

			// The window is cleared under the UI whenever no backbuffer view drew into it, so drawing no UI would
			// present an empty window. Without a new UI frame the last one is drawn again.
			var uiFrame = _uiFrame.Advance(_uiFrameProvider);

			var frameBufferSize = _renderer.GetFrameBufferSize();
			RenderGraphResourceHandle windowColor;
			RenderGraphResourceHandle sceneCaptureColor;
			bool sceneInWindow;
			if (sceneFrame)
			{
				RenderScene(snapshot, primarySnapshot, primaryView, frameBufferSize);
				windowColor = _frameBuilder.GetFinalColorHandle();
				sceneCaptureColor = ResolveSceneCaptureHandle();
				sceneInWindow = primaryView.Output == RenderViewOutput.Backbuffer &&
				                primaryView.FrameResources.SceneEnabled;
			}
			else
			{
				_frameBuilder.KeepPersistentViewportOutputs();
				windowColor = _resourceRegistry.ImportTexture(
					_frameBuilder.WindowColorTarget.EnsureTarget(_renderer.GetGfxDevice(), frameBufferSize),
					takeOwnership: false,
					initialState: _frameBuilder.WindowColorTarget.CurrentState);
				sceneCaptureColor = ResolveHeldSceneCaptureHandle();
				sceneInWindow = false;
			}

			SelectView(RenderViewId.Primary);
			using (FrameProfiler.Instance.Measure("UI"))
			{
				_frameBuilder.ResolveUiViewportTextures(uiFrame);
				_uiCompositor.Compose(
					_renderer.GetGfxDevice(),
					uiFrame,
					_resourceRegistry.GetTexture(windowColor),
					clearTarget: sceneInWindow == false,
					_gpuFrameCapture);
			}

			// The splash fades out over the game's first frames; with nothing showing this releases its textures.
			_splashScreenRenderer.Compose(
				_renderer.GetGfxDevice(),
				_resourceRegistry.GetTexture(windowColor),
				splashFrame,
				clearTarget: false);
			if (splashFrame.IsVisible && sceneFrame)
			{
				_splashScreen.MarkDrawnOverGame(Stopwatch.GetTimestamp());
			}

			_gpuFrameCapture?.Seal();
			_gpuFrameCapture = null;
			if (sceneCaptureColor.IsValid || windowColor.IsValid)
			{
				_renderer.CompletePendingFrameCapture(_resourceRegistry, sceneCaptureColor, windowColor);
			}

			_renderer.Render(_resourceRegistry, windowColor);
			_resourceRegistry.EndFrame();
		}

		if (sceneFrame)
		{
			EndGpuCaptureIfActive();
		}

		// Clear for next frame
		_arenaAllocator.Reset();
		if (sceneFrame)
		{
			_frameIndex++;
		}

		var retirementStats = _renderer.GetGfxDevice().RetirementStats;
		_hardeningStats.SetDeferredReleaseBacklog(retirementStats.UnsealedCount + retirementStats.PendingCount);
		LogGpuHardeningStatsIfNeeded();
		PublishRayTracingSceneState();
		Volatile.Write(ref _latestFoliageStats, new FoliageDrawStatsBox(_frameBuilder.GetFoliageStats()));
		_renderFrameCoordinator.PublishCompletedFrame(sceneFrame);
		FrameProfiler.Instance.EndFrame();
	}

	/// <summary>
	/// Presents a frame of the splash screen alone, in place of the scene and UI. No graph runs: the window image is
	/// cleared to the splash background and the splash is drawn over it.
	/// </summary>
	private void PresentSplashScreen(in SplashScreenFrame splashFrame)
	{
		var device = _renderer.GetGfxDevice();
		var frameBufferSize = _renderer.GetFrameBufferSize();
		if (frameBufferSize.X <= 0 || frameBufferSize.Y <= 0)
		{
			return;
		}

		_resourceRegistry.SetDevice(device);
		using (FrameProfiler.Instance.Measure("Begin Frame"))
		{
			_renderer.BeginFrame();
		}

		using (FrameProfiler.Instance.Measure("Splash Screen"))
		{
			_resourceRegistry.BeginFrame();
			try
			{
				var windowColor = _resourceRegistry.ImportTexture(
					_frameBuilder.WindowColorTarget.EnsureTarget(device, frameBufferSize),
					takeOwnership: false,
					initialState: _frameBuilder.WindowColorTarget.CurrentState);
				_splashScreenRenderer.Compose(device, _resourceRegistry.GetTexture(windowColor), splashFrame, clearTarget: true);

				// The splash is the whole picture, so a scene capture taken now reads it too.
				_renderer.CompletePendingFrameCapture(_resourceRegistry, windowColor, windowColor);
				_renderer.Render(_resourceRegistry, windowColor);
			}
			finally
			{
				_resourceRegistry.EndFrame();
			}
		}

		_renderFrameCoordinator.PublishCompletedFrame(false);
	}

	/// <summary>
	/// Records and executes the graph for <paramref name="snapshot"/>: every view it carries, then the shared passes
	/// that hand the views' outputs and the window target to the UI. Publishes what each view now shows.
	/// </summary>
	private void RenderScene(
		FrameSnapshot snapshot,
		RenderViewSnapshot primarySnapshot,
		RenderViewState primaryView,
		Int2 frameBufferSize)
	{
		// Materials can change on frames that draw no scene; the databases hear about them on the next one that does.
		for (var viewIndex = 0; viewIndex < snapshot.Views.Count; viewIndex++)
		{
			var database = snapshot.Views[viewIndex].GpuDrawDatabase;
			foreach (var material in _materialsChangedSinceScene)
			{
				database.NotifyMaterialChanged(material);
			}
		}

		_materialsChangedSinceScene.Clear();

		// Screen UI uses the displayed game view, not the editor window or the scene's
		// downscaled internal rendering resolution. DPI remains a single uniform scale.
		var gameplayDisplaySize = ResolveViewDisplaySize(primaryView.Output, frameBufferSize,
			_viewportStateBus.GetUiState(RenderViewId.Primary), frameBufferSize);
		_gameplayUiFrameProvider.SetViewportSize(gameplayDisplaySize, ComputeDisplayScale(frameBufferSize));
		if (_gameplayUiFrameProvider.TryConsumeLatest(out var latestGameplayUi))
		{
			_gameplayUiFrame.Release();
			_gameplayUiFrame = latestGameplayUi;
		}

		RequestGameplayUiImages(_gameplayUiFrame);

		// The primary view always records, as it did when it was the only one; any other view records
		// when the published snapshot carries an entry for it. The render thread must not create
		// entries: the snapshot has been published and belongs to the game thread's view list.
		_recordedViews.Clear();
		_recordedViews.Add(RenderViewId.Primary);
		for (var i = 0; i < snapshot.Views.Count; i++)
		{
			var candidate = snapshot.Views[i].View;
			if (candidate != RenderViewId.Primary && _viewRegistry.TryGet(candidate, out _))
			{
				_recordedViews.Add(candidate);
			}
		}

		_frameBuilder.SetGameplayUiFrame(_gameplayUiFrame);
		_frameBuilder.BeginRenderFeatures(RenderFeatures);
		_frameBuilder.BeginSharedFrame(frameBufferSize);

		var now = Stopwatch.GetTimestamp();
		_sceneColorHandles.Clear();
		for (var viewIndex = 0; viewIndex < _recordedViews.Count; viewIndex++)
		{
			var recordedView = _recordedViews[viewIndex];
			SelectView(recordedView);
			var viewSnapshot = recordedView == RenderViewId.Primary
				? primarySnapshot
				: FindView(snapshot, recordedView);
			if (!IsViewSnapshotCurrent(_view, viewSnapshot))
			{
				// A rebind can precede publication. Never draw or bootstrap RT from the outgoing world's snapshot.
				_view.FrameResources = new RenderViewResources { FramebufferSize = frameBufferSize, Config = viewSnapshot.Config };
				_view.SceneDebugViews.Clear();
				_view.SceneDebugViewOptions = [];
				_view.ResolvedSceneViewportState = SceneViewportRenderState.Empty;
				_recordedViews.RemoveAt(viewIndex--);
				continue;
			}
			if (_view.HistoryBindingGeneration != _view.BindingGeneration)
			{
				_view.ResetHistoryForNewBinding();
			}
			var sceneViewportState = _viewportStateBus.GetUiState(recordedView);
			var renderSceneToWindow = _view.Output == RenderViewOutput.Backbuffer;
			var renderScale = viewSnapshot.Config.RenderScale;
			var sceneEnabled = renderSceneToWindow
				? TryComputeFullWindowSceneRenderSize(frameBufferSize, renderScale, out var sceneRenderSize)
				: TryComputeSceneRenderSize(sceneViewportState, renderScale, out sceneRenderSize);
			if (recordedView == RenderViewId.Primary)
			{
				var currentResolution = sceneEnabled ? sceneRenderSize : frameBufferSize;
				if (currentResolution.X > 0 && currentResolution.Y > 0)
				{
					Screen.CurrentResolution = currentResolution;
				}
			}
			else if (sceneEnabled == false)
			{
				// A hidden secondary view records nothing this frame and keeps its history for when it returns.
				_recordedViews.RemoveAt(viewIndex);
				viewIndex--;
				continue;
			}

			_view.SceneFrameDeltaSeconds = _view.LastSceneFrameTimestamp == 0
				? 0.0f
				: (float)Stopwatch.GetElapsedTime(_view.LastSceneFrameTimestamp, now).TotalSeconds;
			_view.LastSceneFrameTimestamp = now;
			var viewDisplaySize = ResolveViewDisplaySize(_view.Output, frameBufferSize, sceneViewportState, sceneRenderSize);
			_view.SceneRenderSize = sceneRenderSize;
			_view.SceneDisplaySize = viewDisplaySize;
			var renderSceneToViewport = sceneEnabled && !renderSceneToWindow;
			var sceneColorHandle = default(RenderGraphResourceHandle);
			if (renderSceneToViewport)
			{
				// This target receives the temporally resolved colour, which an upscaler produces at display size.
				var resolvedSceneColorSize = RenderGraphFrameBuilder.GetResolvedSceneColorSize(
					viewSnapshot.Config.AntiAliasing,
					viewDisplaySize,
					sceneRenderSize);
				var sceneTarget = _view.SceneRenderTarget.EnsureTarget(_renderer.GetGfxDevice(), resolvedSceneColorSize);
				sceneColorHandle = _resourceRegistry.ImportTexture(
					sceneTarget,
					takeOwnership: false,
					initialState: _view.SceneRenderTarget.CurrentState);
			}

			_sceneColorHandles[recordedView] = sceneColorHandle;
			if (!Matrix4x4.Decompose(
				    viewSnapshot.CameraWorldTransform.LocalToWorld,
				    out _,
				    out _,
				    out var viewCameraPosition))
			{
				viewCameraPosition = viewSnapshot.Config.DiffuseGlobalIllumination.Origin;
			}

			_frameBuilder.SetSceneViewportSelection(sceneViewportState.RequestedDebugViewId);
			_frameBuilder.BeginViewFrame(
				recordedView,
				viewDisplaySize,
				sceneRenderSize,
				sceneColorHandle,
				renderSceneToViewport || renderSceneToWindow,
				viewSnapshot.DecalPackets.Count > 0,
				viewSnapshot.Config,
				viewCameraPosition,
				viewSnapshot.SunDirection,
				viewSnapshot.SunIlluminance,
				viewSnapshot.SkyHdri);
			_frameBuilder.SetViewRenderFeatures(viewSnapshot.RenderFeatureFrames);
			_frameBuilder.SetViewVfx(viewSnapshot.VfxFrame);
			_frameBuilder.SetViewWater(viewSnapshot.Water, viewCameraPosition);
			_frameBuilder.SetViewTransparentReflections();
		}

		// Every view is set up before anything is recorded: the shared draw update records first and
		// has to know which views draw this frame. View state is per view, so setting up the next view
		// does not disturb one already set up.
		_frameBuilder.RecordSharedPreparation(this);
		for (var viewIndex = 0; viewIndex < _recordedViews.Count; viewIndex++)
		{
			SelectView(_recordedViews[viewIndex]);
			_frameBuilder.RecordBoundView(this);
		}

		// The primary view is bound for execution: it runs the shared passes and owns presentation.
		SelectView(RenderViewId.Primary);
		_frameBuilder.RecordSharedPresentation(this);
		Execute();
		_frameBuilder.WindowColorTarget.SetCurrentState(
			_resourceRegistry.GetResourceState(_frameBuilder.GetFinalColorHandle()));

		for (var viewIndex = 0; viewIndex < _recordedViews.Count; viewIndex++)
		{
			SelectView(_recordedViews[viewIndex]);
			_frameBuilder.CompleteFrame();
			var viewSceneColor = _sceneColorHandles[_recordedViews[viewIndex]];
			if (viewSceneColor.IsValid)
			{
				_view.SceneRenderTarget.SetCurrentState(_resourceRegistry.GetResourceState(viewSceneColor));
			}
		}

		_frameBuilder.CompleteRenderFeatures();

		foreach (var liveView in _viewRegistry.Views)
		{
			// A view that did not record this frame publishes nothing, so the UI cannot sample a texture
			// resolved on an earlier frame.
			if (_recordedViews.Contains(liveView.View) == false)
			{
				liveView.ResolvedSceneViewportState = SceneViewportRenderState.Empty;
			}

			_viewportStateBus.PublishRenderState(liveView.View, liveView.ResolvedSceneViewportState);
		}
	}

	/// <summary>
	/// Arms a programmatic GPU capture of the next rendered frame. Safe to call from any thread; the
	/// capture is taken on the render thread at the next frame boundary.
	/// </summary>
	public void RequestGpuCapture() => Volatile.Write(ref _gpuCaptureRequested, 1);

	private void BeginGpuCaptureIfRequested()
	{
		var requestedFrame = GraphicsConfig.GpuCaptureFrameIndex;
		var requested = Interlocked.Exchange(ref _gpuCaptureRequested, 0) != 0 ||
		                (requestedFrame > 0 && _frameIndex + 1 == requestedFrame);
		if (requested == false || _renderer.IsGpuCaptureActive)
		{
			return;
		}

		if (_renderer.TryStartGpuCapture($"frame{_frameIndex + 1}", out var error) == false)
		{
			Console.WriteLine($"[gpu capture] frame {_frameIndex + 1} could not be captured: {error}");
			return;
		}

		_gpuCaptureActive = true;
	}

	private void EndGpuCaptureIfActive()
	{
		if (_gpuCaptureActive == false)
		{
			return;
		}

		_gpuCaptureActive = false;
		if (_renderer.TryStopGpuCapture(out var error) == false)
		{
			Console.WriteLine($"[gpu capture] failed to stop the capture: {error}");
		}
	}

	private float ComputeDisplayScale(Int2 frameBufferSize)
	{
		var windowSize = _renderer.GetWindowSize();
		if (windowSize.X <= 0 || windowSize.Y <= 0) return 1.0f;

		return (frameBufferSize.X / (float)windowSize.X + frameBufferSize.Y / (float)windowSize.Y) * 0.5f;
	}

	internal static Int2 ResolveViewDisplaySize(RenderViewOutput output, Int2 windowFramebufferSize,
		SceneViewportUiState viewport, Int2 fallbackSize) =>
		output == RenderViewOutput.Backbuffer ? windowFramebufferSize :
		viewport.Visible && viewport.ContentSizePixels.X > 0 && viewport.ContentSizePixels.Y > 0
			? viewport.ContentSizePixels : fallbackSize;

	public Int2 GetFrameBufferSize() => _renderer.GetFrameBufferSize();

	/// <summary>Returns the most recent renderer-thread RTAS snapshot without synchronizing the GPU.</summary>
	public RayTracingSceneState GetRayTracingSceneState() => Volatile.Read(ref _latestRayTracingSceneState);

	/// <summary>
	/// Asks the next frame to copy the primary view's exposure back to the CPU, for diagnostics. The frame after it
	/// waits for the GPU once. See docs/auto-exposure.md.
	/// </summary>
	public void RequestExposureReadback() => _autoExposurePass.RequestReadback();

	/// <summary>The primary view's exposure from the last completed readback, or null before one completed.</summary>
	public ExposureReadback? GetExposureReadback() => _autoExposurePass.LatestReadback;

	/// <summary>Returns the placed foliage in the most recent frame's draw tables. See docs/foliage.md.</summary>
	public FoliageDrawStats GetFoliageStats() => Volatile.Read(ref _latestFoliageStats).Stats;

	private sealed record FoliageDrawStatsBox(FoliageDrawStats Stats);

	private void PublishRayTracingSceneState()
	{
		var state = _frameBuilder.GetRayTracingSceneState();
		if (_renderer.GetGfxDevice() is IGpuSubmissionTimeline timeline)
		{
			state = state with
			{
				LastSubmittedId = timeline.LastSubmittedId,
				CompletedId = timeline.CompletedId
			};
		}

		Volatile.Write(ref _latestRayTracingSceneState, state);
	}

	/// <summary>
	/// Tracks <paramref name="material"/> and queues its resources to be built at the start of the next frame, along
	/// with its textures'. A tracked material queues its own changes after this, and a material is tracked anyway the
	/// first time a draw uses it (<see cref="TrackMaterial"/>), so this only starts an upload earlier, such as for a
	/// material loaded ahead of its first draw. See docs/material-upload.md.
	/// </summary>
	internal void EnsureMaterialResources(Material material)
	{
		ArgumentNullException.ThrowIfNull(material);

		_materialUploads.Track(material);
		for (var slot = 0; slot < Material.TextureSlotCount; slot++)
		{
			if (material.GetTexture(slot) is { } texture)
			{
				EnsureTextureResources(texture);
			}
		}
	}

	/// <summary>
	/// Rebuilds <paramref name="material"/>'s resources even if it did not change, for a material whose textures'
	/// contents were replaced in place. Its draws wait for the rebuild.
	/// </summary>
	internal void RefreshMaterialResources(Material material)
	{
		ArgumentNullException.ThrowIfNull(material);

		material.MarkGpuResourcesDirty();
		EnsureMaterialResources(material);
	}

	/// <summary>
	/// Tracks a material a draw started using, unless this graph already does. This is what uploads a material
	/// created or assigned in gameplay without anyone asking: draw collection reports each material new to a draw
	/// database (<see cref="GpuDrawDatabase.NewMaterials"/>) and this queues the ones not yet tracked.
	/// </summary>
	internal void TrackMaterial(Material material)
	{
		ArgumentNullException.ThrowIfNull(material);

		if (_materialUploads.IsTracking(material))
		{
			return;
		}

		EnsureMaterialResources(material);
	}

	/// <summary>The materials this graph keeps on the GPU; exposed for tests.</summary>
	internal MaterialUploadQueue MaterialUploads => _materialUploads;

	public void EnsureTextureResources(Texture texture)
	{
		if (texture is null)
		{
			throw new ArgumentNullException(nameof(texture));
		}

		// Persistent render targets are created and published by their owning renderer. Treating their
		// placeholder mip as an asset upload would replace the stable shader-resource descriptor.
		if (texture.IsRenderTarget)
		{
			return;
		}

		texture.MarkResourceRequested();
		lock (_resourceSync)
		{
			_pendingTextures.Add(texture);
		}
	}

	/// <summary>
	/// UI images are texture assets, so they are uploaded through the same pending-texture path as material
	/// textures. Runs every frame rather than only for a new UI frame, because a retained frame can still show
	/// a texture whose resources were replaced since.
	/// </summary>
	private void RequestGameplayUiImages(GameplayUiRenderFrame frame)
	{
		RequestUiImages(frame.Screen);

		for (var i = 0; i < frame.TextureSurfaces.Length; i++)
		{
			RequestUiImages(frame.TextureSurfaces[i].Frame);
		}
	}

	private void RequestUiImages(UiFrameData frame)
	{
		for (var i = 0; i < frame.CommandCount; i++)
		{
			var image = frame.Commands[i].Image;
			if (image is null)
			{
				continue;
			}

			if (image.HasGpuResources || image.ResourceRequestPending)
			{
				continue;
			}

			EnsureTextureResources(image);
		}
	}

	public void EnsureMeshResources(Mesh mesh)
	{
		if (mesh is null)
		{
			throw new ArgumentNullException(nameof(mesh));
		}

		_ensureMeshQueue.Enqueue(mesh);
	}

    public SkinnedGeometryResourceStatistics? GetSkinnedGeometryResourceStatistics() => _mainThreadDispatcher.Invoke(() => _renderer.GetSkinnedGeometryResourceStatistics());
    public int LastSkinningDispatchCount => _frameBuilder.LastSkinningDispatchCount;

    public void ReleaseWorldSkinningResources(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var meshes = new HashSet<Mesh>();
        foreach (var entry in world.ViewIncludingDisabled<global::WolfEngine.Animation.SkinnedMeshRenderer>())
        {
            if (entry.First.SkinnedInstance is { } mesh) meshes.Add(mesh);
        }
        _mainThreadDispatcher.Invoke(() =>
        {
            var device = _renderer.GetGfxDevice();
            foreach (var mesh in meshes)
                device.Retire(() => _renderer.ReleaseMeshResources(mesh!), "Removed world geometry");
            return true;
        });
    }

	public void ReleaseMeshResources(Mesh mesh)
	{
		if (mesh is null)
		{
			throw new ArgumentNullException(nameof(mesh));
		}

		_mainThreadDispatcher.Invoke(() =>
			_renderer.GetGfxDevice().Retire(() => _renderer.ReleaseMeshResources(mesh), "Removed mesh geometry"));
	}


	private string GetPassProfileLabel(string passName)
	{
		if (_passProfileLabels.TryGetValue(passName, out var label) == false)
		{
			// A few names carry an id, such as a gameplay UI surface's, so the set can grow slowly over a session.
			if (_passProfileLabels.Count >= MaxPassProfileLabels)
			{
				_passProfileLabels.Clear();
			}

			label = $"Pass: {passName}";
			_passProfileLabels.Add(passName, label);
		}

		return label;
	}

	private void ReleasePasses()
	{
		foreach (var pass in _passes)
		{
			pass.Clear();
			_passPool.Enqueue(pass);
		}

		_passes.Clear();
	}

	/// <summary>
	/// An editor viewport combines the render config's scale with its own, so the viewport shows the game's
	/// resolution and can lower it further for editing.
	/// </summary>
	private static bool TryComputeSceneRenderSize(SceneViewportUiState state, float renderScale, out Int2 sceneRenderSize)
	{
		if (state.Visible == false || state.ContentSizePixels.X <= 0 || state.ContentSizePixels.Y <= 0)
		{
			sceneRenderSize = Int2.Zero;
			return false;
		}

		var scale = Math.Clamp(state.ResolutionScale, 0.5f, 1.0f) * renderScale;
		sceneRenderSize = ScaleRenderSize(state.ContentSizePixels, scale);

		return true;
	}

	private static bool TryComputeFullWindowSceneRenderSize(Int2 framebufferSize, float renderScale, out Int2 sceneRenderSize)
	{
		if (framebufferSize.X <= 0 || framebufferSize.Y <= 0)
		{
			sceneRenderSize = framebufferSize;
			return false;
		}

		sceneRenderSize = ScaleRenderSize(framebufferSize, renderScale);

		return true;
	}

	internal static Int2 ScaleRenderSize(Int2 outputSize, float scale)
	{
		var width = Math.Max(1, (int)MathF.Round(outputSize.X * scale));
		var height = Math.Max(1, (int)MathF.Round(outputSize.Y * scale));

		return new Int2(width, height);
	}

	private static int ParsePositiveIntEnvironmentVariable(string name, int fallback)
	{
		var raw = Environment.GetEnvironmentVariable(name);
		if (int.TryParse(raw, out var parsed) && parsed > 0)
		{
			return parsed;
		}

		return fallback;
	}

	private void LogGpuHardeningStatsIfNeeded()
	{
		if (_gpuHardeningLogInterval <= 0 ||
		    (_frameIndex % _gpuHardeningLogInterval) != 0)
		{
			return;
		}

		var snapshot = _hardeningStats.Snapshot();
		var logLine =
			$"[GpuHardening] frame={_frameIndex} staleRejects={snapshot.StaleHandleRejects} " +
			$"fallbackSubs={snapshot.FallbackProxySubstitutions} overflowRecoveries={snapshot.UpdateOverflowRecoveries} " +
			$"packedCapacityFailures={snapshot.PackedCapacityFailures} visibleClampHits={snapshot.VisibleListClampHits} " +
			$"materialFallbackDrawHits={snapshot.MaterialFallbackDrawHits} " +
			$"deferredBacklog={snapshot.DeferredReleaseBacklog} icbStarvationStalls={snapshot.IcbSlotStarvationStalls}";
		for (var i = 0; i < snapshot.BucketDiagnostics.Count; i++)
		{
			var bucket = snapshot.BucketDiagnostics[i];
			logLine +=
				$" bucket[{bucket.BucketId}:{bucket.ExecutionIndex}]={{submitted:{bucket.SubmittedDrawCount}," +
				$"visible:{bucket.VisibleDrawCount},range:{bucket.ExecutionRangeStart}-{bucket.ExecutionRangeEndExclusive}," +
				$"fallbacks:{bucket.MaterialFallbackIncidents}}}";
		}

		Console.WriteLine(logLine);
	}

	private void ProcessPendingTextures(List<Texture> changedTextures)
	{
		ArgumentNullException.ThrowIfNull(changedTextures);

		var pendingTextures = DrainPendingTextures();
		var uploadBudget = GetTextureUploadBudget(pendingTextures);
		for (var i = 0; i < pendingTextures.Count; i++)
		{
			var texture = pendingTextures[i];
			if (texture.HasGpuResources && texture.Resources is not null)
			{
				texture.ClearResourceRequestPending();

				continue;
			}

			var currentResources = texture.Resources;
			if (currentResources is null)
			{
				if (uploadBudget <= 0)
				{
					lock (_resourceSync)
					{
						_pendingTextures.Add(texture);
					}

					continue;
				}

				uploadBudget -= GetUploadBytes(texture);
			}

			texture.ClearResourceRequestPending();
			var resources = currentResources is not null &&
			                _renderer.TryUpdateTextureResources(texture, currentResources)
				? currentResources
				: _renderer.CreateTextureResources(texture);
			var previousResources = texture.MarkGpuResourcesCreated(resources);
			_textureResources.Set(texture, resources);
			texture.ReleaseMipDataAfterUpload();
			if (previousResources is not null)
			{
				QueueTextureResourceRelease(previousResources);
			}

			changedTextures.Add(texture);
		}
	}

	private static long GetTextureUploadBudget(List<Texture> pendingTextures)
	{
		var backlog = 0L;
		for (var i = 0; i < pendingTextures.Count; i++)
		{
			if (pendingTextures[i].Resources is null)
			{
				backlog += GetUploadBytes(pendingTextures[i]);
			}
		}

		return Math.Max(TextureUploadBytesPerFrame, backlog / TextureBacklogParts);
	}

	private static long GetUploadBytes(Texture texture)
	{
		var bytes = 0L;
		var mipLevels = texture.MipLevels;
		for (var i = 0; i < mipLevels.Length; i++)
		{
			bytes += mipLevels[i].Data.Length;
		}

		return bytes;
	}

	/// <summary>
	/// Releases the GPU resources of textures and meshes nothing refers to any more. They are found after the garbage
	/// collections that can have collected them.
	/// </summary>
	/// <summary>
	/// Starts a background full collection a few frames from now, once nothing holds the removed world any more, so
	/// the GPU memory of textures only it used is freed.
	/// </summary>
	public void CollectAfterWorldRemoved() =>
		Interlocked.Exchange(ref _framesUntilCollection, RemovedWorldCollectionDelayFrames);

	private void ReleaseCollectedResources()
	{
		var framesUntilCollection = Volatile.Read(ref _framesUntilCollection);
		if (framesUntilCollection > 0 &&
		    Interlocked.CompareExchange(ref _framesUntilCollection, framesUntilCollection - 1, framesUntilCollection) == 1)
		{
			// In the background: a blocking full collection of the editor's heap pauses every thread for long enough
			// to show.
			GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
		}

		var fullCollection = GC.CollectionCount(GC.MaxGeneration);
		if (fullCollection == _lastObservedFullCollection)
		{
			return;
		}

		_lastObservedFullCollection = fullCollection;
		var orphans = _textureResources.TakeOrphans();
		for (var i = 0; i < orphans.Count; i++)
		{
			QueueTextureResourceRelease(orphans[i]);
		}

		_renderer.ReleaseCollectedMeshes();
	}

	private void QueueTextureResourceRelease(ITextureResources resources)
	{
		var texture = resources.Texture;
		_renderer.GetGfxDevice().Retire(
			() =>
			{
				(texture as IDisposable)?.Dispose();
				if (ReferenceEquals(resources, texture) == false)
				{
					(resources as IDisposable)?.Dispose();
				}
			},
			texture.Name ?? "Replaced texture resources");
	}

	private List<Texture> DrainPendingTextures()
	{
		lock (_resourceSync)
		{
			if (_pendingTextures.Count == 0)
			{
				return new List<Texture>();
			}

			var result = _pendingTextures.ToList();
			_pendingTextures.Clear();
			return result;
		}
	}

	/// <summary>The graph's side of material uploads: requesting texture resources and building material resources.</summary>
	private sealed class MaterialUploadTarget(RenderGraph graph) : IMaterialUploadTarget
	{
		public void RequestTexture(Texture texture)
		{
			if (texture.IsRenderTarget)
			{
				graph._gameplayUiRenderer.EnsureTarget(graph._renderer.GetGfxDevice(), texture);
				return;
			}

			graph.EnsureTextureResources(texture);
		}

		public IMaterialResources CreateMaterialResources(Material material) =>
			graph._renderer.CreateMaterialResources(material);
	}

	private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
	{
		public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

		public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
	}
}
