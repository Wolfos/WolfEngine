namespace WolfEngine.Editor.Automation;

internal sealed record CreatedEntity(Guid EntityId, string Name);

/// <summary>
/// Coordinates an in-process editor. Its run loop stays on the Automation process's main thread,
/// while MCP requests are served by the hosted server on background threads.
/// </summary>
internal sealed partial class EditorProcessController : IAsyncDisposable
{
	private sealed record StartRequest(
		string ProjectPath,
		TaskCompletionSource<EditorRemoteAutomationController> Ready,
		global::WolfEngine.Mathematics.Int2? WindowSize);

	private readonly object _sync = new();
	private readonly SemaphoreSlim _startSignal = new(0);
	private StartRequest? _pendingStart;
	private EditorApplication? _application;
	private EditorRemoteAutomationController? _editor;

	public async Task<EditorRemoteAutomationController> StartAsync(
		string projectPath,
		CancellationToken cancellationToken,
		int width = 0,
		int height = 0)
	{
		if (string.IsNullOrWhiteSpace(projectPath)) throw new InvalidOperationException("project_path is required.");
		if (width < 0 || height < 0 || (width == 0) != (height == 0))
			throw new ArgumentOutOfRangeException(nameof(width), "Specify both positive window dimensions, or omit both.");
		var fullProjectPath = Path.GetFullPath(projectPath);
		if (Directory.Exists(fullProjectPath) == false) throw new InvalidOperationException($"Project directory '{fullProjectPath}' does not exist.");

		cancellationToken.ThrowIfCancellationRequested();

		var ready = new TaskCompletionSource<EditorRemoteAutomationController>(
			TaskCreationOptions.RunContinuationsAsynchronously);

		lock (_sync)
		{
			if (_application is not null || _pendingStart is not null) throw new InvalidOperationException("WolfEngine Editor is already running.");
			_pendingStart = new StartRequest(fullProjectPath, ready, width > 0 ? new(width, height) : null);
			_startSignal.Release();
		}

		try
		{
			return await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
		{
			// A late startup must not leave an editor running without its caller.
			if (ready.TrySetCanceled() == false && ready.Task.IsCompletedSuccessfully)
			{
				_ = ready.Task.Result.ShutdownAsync(CancellationToken.None);
			}

			throw;
		}
	}

	/// <summary>Called by Automation.Program on the process main thread.</summary>
	public void RunOnCurrentThread(CancellationToken cancellationToken)
	{
		while (cancellationToken.IsCancellationRequested == false)
		{
			try { _startSignal.Wait(cancellationToken); }
			catch (OperationCanceledException) { break; }
			if (cancellationToken.IsCancellationRequested) break;

			StartRequest? request;
			lock (_sync)
			{
				// Keep the start reserved while the native window is being created.
				request = _pendingStart;
			}
			if (request is null) continue;

			EditorApplication? application = null;
			EditorRemoteAutomationController? editor = null;
			try
			{
				EditorApplication.SetShownAsApplication(true);
				application = EditorApplication.Create();
				editor = application.CreateAutomationController(request.ProjectPath);
				lock (_sync)
				{
					_pendingStart = null;
					_application = application;
					_editor = editor;
				}
				_ = editor.Ready.ContinueWith(task =>
				{
					if (task.IsFaulted) request.Ready.TrySetException(task.Exception!.InnerException ?? task.Exception);
					else if (task.IsCanceled) request.Ready.TrySetCanceled();
					else if (request.Ready.TrySetResult(editor) == false)
					{
						_ = editor.ShutdownAsync(CancellationToken.None);
					}
				}, TaskScheduler.Default);
				application.Run(automationController: editor, windowSize: request.WindowSize);
				if (editor.Ready.IsCompleted == false) request.Ready.TrySetException(new InvalidOperationException("Editor stopped before it became ready."));
			}
			catch (Exception exception)
			{
                Console.Error.WriteLine($"Editor automation run failed: {exception}");
				request.Ready.TrySetException(exception);
			}
			finally
			{
				editor?.NotifyStopped();
				application?.Dispose();
				lock (_sync)
				{
					_pendingStart = null;
					_application = null;
					_editor = null;
				}

				// This thread now only waits for the next start, so macOS would see an application that stopped
				// responding.
				EditorApplication.SetShownAsApplication(false);
			}
		}
	}

	public Task SetEditorCameraAsync(
		System.Numerics.Vector3 position,
		System.Numerics.Vector3 target,
		EditorCameraLens lens,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetEditorCameraAsync(position, target, lens, cancellationToken);

	public async Task<CreatedEntity> CreateEntityAsync(string? name, string? preset, CancellationToken cancellationToken)
	{
		var creationPreset = EntityCreationPreset.Empty;
		if (string.IsNullOrWhiteSpace(preset) == false &&
			Enum.TryParse(preset, ignoreCase: true, out creationPreset) == false)
		{
			var presets = string.Join(", ", Enum.GetNames<EntityCreationPreset>());
			throw new InvalidOperationException($"Unknown preset '{preset}'. Presets: {presets}.");
		}

		var entity = await GetRunningEditor()
			.CreateEntityAsync(name, creationPreset, cancellationToken)
			.ConfigureAwait(false);
		return new CreatedEntity(entity.EntityId, entity.Name);
	}

	public async Task DeleteEntityAsync(string entityId, CancellationToken cancellationToken)
	{
		if (Guid.TryParse(entityId, out var parsedId) == false) throw new InvalidOperationException("entity_id must be a GUID.");
		await GetRunningEditor().DeleteEntityAsync(parsedId, cancellationToken).ConfigureAwait(false);
	}

	public Task<SavedPrefabResult> SaveEntityAsPrefabAsync(
		string entityId,
		string folderPath,
		CancellationToken cancellationToken)
	{
		if (Guid.TryParse(entityId, out var parsedId) == false)
		{
			throw new InvalidOperationException("entity_id must be a GUID.");
		}

		return GetRunningEditor().SaveEntityAsPrefabAsync(parsedId, folderPath, cancellationToken);
	}

	public Task<InstantiatedModelResult> InstantiateModelAsync(
		string assetName,
		float? x,
		float? y,
		float? z,
		float uniformScale,
		CancellationToken cancellationToken)
	{
		System.Numerics.Vector3? spawnPosition = x.HasValue || y.HasValue || z.HasValue
			? new System.Numerics.Vector3(x ?? 0.0f, y ?? 0.0f, z ?? 0.0f)
			: null;
		return GetRunningEditor().InstantiateModelAsync(assetName, spawnPosition, uniformScale, cancellationToken);
	}

	public Task<InstantiatedModelResult> InstantiatePrefabAsync(
		string prefabPath,
		float? x,
		float? y,
		float? z,
		CancellationToken cancellationToken)
	{
		System.Numerics.Vector3? spawnPosition = x.HasValue || y.HasValue || z.HasValue
			? new System.Numerics.Vector3(x ?? 0.0f, y ?? 0.0f, z ?? 0.0f)
			: null;
		return GetRunningEditor().InstantiatePrefabAsync(prefabPath, spawnPosition, cancellationToken);
	}

	public Task<EntityEnabledResult> SetEntityEnabledAsync(
		string entityId,
		bool enabled,
		IReadOnlyList<string>? childNames,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetEntityEnabledAsync(ParseEntityId(entityId), enabled, childNames, cancellationToken);

	public Task<ComponentEnabledResult> SetComponentEnabledAsync(
		string entityId,
		string component,
		bool enabled,
		bool includeDescendants,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetComponentEnabledAsync(ParseEntityId(entityId), component, enabled, includeDescendants, cancellationToken);

	public Task SetEntityPositionAsync(string entityId, System.Numerics.Vector3 position, CancellationToken cancellationToken) =>
		GetRunningEditor().SetEntityPositionAsync(ParseEntityId(entityId), position, cancellationToken);

	public Task<string> AddComponentAsync(string entityId, string componentType, CancellationToken cancellationToken) =>
		GetRunningEditor().AddComponentAsync(ParseEntityId(entityId), componentType, cancellationToken);

	public Task<SceneSaveResult> SaveSceneAsync(string? scenePath, CancellationToken cancellationToken) =>
		GetRunningEditor().SaveSceneAsync(scenePath, cancellationToken);

	public Task<AnimationStateResult> GetAnimationStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetAnimationStateAsync(cancellationToken);

	public Task<TextureSampleResult> SampleTextureAsync(
		string assetPath,
		float[][] coordinates,
		float mipLevel,
		bool linearFilter,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SampleTextureAsync(assetPath, coordinates, mipLevel, linearFilter, cancellationToken);

	public Task<VfxPlayResult> PlayVfxAsync(
		string assetPath,
		System.Numerics.Vector3 position,
		string? attachToEntityId,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PlayVfxAsync(assetPath, position, attachToEntityId, cancellationToken);

	public Task<VfxStateResult> GetVfxStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetVfxStateAsync(cancellationToken);

	public Task<VfxStateResult> StopAllVfxAsync(bool immediate, CancellationToken cancellationToken) =>
		GetRunningEditor().StopAllVfxAsync(immediate, cancellationToken);

	public Task<VfxPreviewStateResult> ConfigureVfxPreviewAsync(
		string? motion,
		bool? playing,
		float? advanceSeconds,
		System.Numerics.Vector3? orbit,
		Guid? modelId,
		string? attachTo,
		bool restart,
		CancellationToken cancellationToken) =>
		GetRunningEditor().ConfigureVfxPreviewAsync(motion, playing, advanceSeconds, orbit, modelId, attachTo, restart, cancellationToken);

	public Task<FrameCaptureResult> CaptureVfxPreviewAsync(string outputPath, CancellationToken cancellationToken) =>
		GetRunningEditor().CaptureVfxPreviewAsync(outputPath, cancellationToken);

	public Task<int> SelectEntitiesAsync(IReadOnlyList<string> entityIds, CancellationToken cancellationToken)
	{
		var parsed = new List<Guid>(entityIds.Count);
		foreach (var entityId in entityIds)
		{
			if (Guid.TryParse(entityId, out var parsedId) == false)
			{
				throw new InvalidOperationException($"entity_id '{entityId}' must be a GUID.");
			}

			parsed.Add(parsedId);
		}

		return GetRunningEditor().SelectEntitiesAsync(parsed, cancellationToken);
	}

	public Task<SceneLoadResult> LoadSceneAsync(string scenePath, CancellationToken cancellationToken) =>
		GetRunningEditor().LoadSceneAsync(scenePath, cancellationToken);

	public Task<string> CreateProjectAsync(string parentFolder, string projectName, CancellationToken cancellationToken) =>
		GetRunningEditor().CreateProjectAsync(parentFolder, projectName, cancellationToken);

	public Task<global::WolfEngine.Editor.Build.GameBuildResult> BuildGameAsync(string outputPath, bool debug, string? target, CancellationToken cancellationToken) =>
		GetRunningEditor().BuildGameAsync(outputPath, debug, target, cancellationToken);

	public Task<SceneLoadResult> LoadPlaySceneAsync(string scenePath, CancellationToken cancellationToken) =>
		GetRunningEditor().LoadPlaySceneAsync(scenePath, cancellationToken);

	public Task<PlayModeStateResult> EnterPlayModeAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().EnterPlayModeAsync(cancellationToken);

	public Task<PlayModeStateResult> PausePlayModeAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().PausePlayModeAsync(cancellationToken);

	public Task<PlayModeStateResult> SetGamePauseAsync(int reasonIndex, bool paused, CancellationToken cancellationToken) =>
		GetRunningEditor().SetGamePauseAsync(reasonIndex, paused, cancellationToken);

	public Task<PlayModeStateResult> QuitGameAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().QuitGameAsync(cancellationToken);

	public Task<PlayModeStateResult> StopPlayModeAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().StopPlayModeAsync(cancellationToken);

	public Task SetInputButtonAsync(string binding, bool pressed, CancellationToken cancellationToken) =>
		GetRunningEditor().SetInputButtonAsync(binding, pressed, cancellationToken);

	public Task SetScenePointerAsync(System.Numerics.Vector2 position, bool? pressed, CancellationToken cancellationToken, bool? focused = null) =>
		GetRunningEditor().SetScenePointerAsync(position, pressed, cancellationToken, focused);

	public Task<string> GetScenePointerStateAsync(CancellationToken cancellationToken) => GetRunningEditor().GetScenePointerStateAsync(cancellationToken);

	public Task SetInputAxis2DAsync(
		string binding,
		System.Numerics.Vector2 value,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetInputAxis2DAsync(binding, value, cancellationToken);

	public Task<RenderFrameWaitResult> WaitForRenderFramesAsync(int frameCount, CancellationToken cancellationToken) =>
		GetRunningEditor().WaitForRenderFramesAsync(frameCount, cancellationToken);

	public Task<EditorWorkspaceStateResult> GetWorkspaceStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetWorkspaceStateAsync(cancellationToken);

	public Task<EditorUiStateResult> GetEditorUiStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetEditorUiStateAsync(cancellationToken);

	public Task SetEditorPointerAsync(
		System.Numerics.Vector2 position,
		bool? pressed,
		int button,
		float wheel,
		CancellationToken cancellationToken,
		float wheelX = 0.0f,
		float magnification = 0.0f,
		bool? control = null,
		bool preciseScroll = false) =>
		GetRunningEditor().SetEditorPointerAsync(
			position,
			pressed,
			button,
			wheel,
			cancellationToken,
			wheelX,
			magnification,
			control,
			preciseScroll);

	public Task<UI.AnimationGraphEditorState> GetAnimationEditorStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetAnimationEditorStateAsync(cancellationToken);

	public Task<UI.AssetBrowserState> GetAssetBrowserStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetAssetBrowserStateAsync(cancellationToken);

	public Task ConfigureAssetBrowserAsync(
		string folderPath,
		string search,
		Guid? expandedSourceId,
		string subAssetSearch,
		CancellationToken cancellationToken) =>
		GetRunningEditor().ConfigureAssetBrowserAsync(
			folderPath,
			search,
			expandedSourceId,
			subAssetSearch,
			cancellationToken);

	public Task<UI.EntitiesWindowState> GetEntitiesWindowStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetEntitiesWindowStateAsync(cancellationToken);

	public Task SetEntitiesSearchAsync(string search, CancellationToken cancellationToken) =>
		GetRunningEditor().SetEntitiesSearchAsync(search, cancellationToken);

	public Task SetEditorKeyAsync(string key, bool pressed, CancellationToken cancellationToken) =>
		GetRunningEditor().SetEditorKeyAsync(key, pressed, cancellationToken);

	public Task<EditorWorkspaceStateResult> CreateWorkspaceAsync(string name, CancellationToken cancellationToken) =>
		GetRunningEditor().CreateWorkspaceAsync(name, cancellationToken);

	public Task<EditorWorkspaceStateResult> ConfigureWorkspaceAsync(
		string workspaceId,
		string name,
		string? ownedDocument,
		CancellationToken cancellationToken) =>
		GetRunningEditor().ConfigureWorkspaceAsync(workspaceId, name, ownedDocument, cancellationToken);

	public Task<EditorWorkspaceStateResult> ActivateWorkspaceAsync(string workspaceId, CancellationToken cancellationToken) =>
		GetRunningEditor().ActivateWorkspaceAsync(workspaceId, cancellationToken);

	public Task<EditorWorkspaceStateResult> DeleteWorkspaceAsync(string workspaceId, CancellationToken cancellationToken) =>
		GetRunningEditor().DeleteWorkspaceAsync(workspaceId, cancellationToken);

	public Task<EditorWorkspaceStateResult> SetWorkspaceWindowOpenAsync(string windowId, bool open, CancellationToken cancellationToken) =>
		GetRunningEditor().SetWorkspaceWindowOpenAsync(windowId, open, cancellationToken);

	public Task<TerrainLayerPaintResult> PaintTerrainLayerAsync(
		string? terrainEntityId,
		float localX,
		float localZ,
		int layerIndex,
		float radiusMeters,
		float strength,
		float falloff,
		bool invert,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PaintTerrainLayerAsync(
			terrainEntityId,
			localX,
			localZ,
			layerIndex,
			radiusMeters,
			strength,
			falloff,
			invert,
			cancellationToken);

	public Task<EngineShaderReloadResult> ReloadEngineShadersAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().ReloadEngineShadersAsync(cancellationToken);

	public Task<EditorUndoResult> UndoAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().UndoAsync(cancellationToken);

	public Task<EditorUndoResult> RedoAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().RedoAsync(cancellationToken);

	public Task<TerrainSculptResult> SculptTerrainAsync(
		string? terrainEntityId,
		float localX,
		float localZ,
		float radiusMeters,
		float strength,
		float falloff,
		bool invert,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SculptTerrainAsync(
			terrainEntityId,
			localX,
			localZ,
			radiusMeters,
			strength,
			falloff,
			invert,
			cancellationToken);

	public Task<TerrainTilesStateResult> GetTerrainTilesAsync(string? terrainEntityId, CancellationToken cancellationToken) =>
		GetRunningEditor().GetTerrainTilesAsync(terrainEntityId, cancellationToken);

	public Task<TerrainTileEditResult> AddTerrainTileAsync(string? terrainEntityId, int x, int y, CancellationToken cancellationToken) =>
		GetRunningEditor().AddTerrainTileAsync(terrainEntityId, x, y, cancellationToken);

	public Task<TerrainTileEditResult> RemoveTerrainTileAsync(string? terrainEntityId, int x, int y, CancellationToken cancellationToken) =>
		GetRunningEditor().RemoveTerrainTileAsync(terrainEntityId, x, y, cancellationToken);

	public Task<TerrainStrokeResult> StrokeTerrainAsync(
		string? terrainEntityId,
		string tool,
		System.Numerics.Vector2 start,
		System.Numerics.Vector2 end,
		float radiusMeters,
		float strength,
		float falloff,
		int layerIndex,
		float spacingMeters,
		CancellationToken cancellationToken) =>
		GetRunningEditor().StrokeTerrainAsync(
			terrainEntityId,
			tool,
			start,
			end,
			radiusMeters,
			strength,
			falloff,
			layerIndex,
			spacingMeters,
			cancellationToken);

	public Task<string> SetTerrainToolAsync(string? terrainEntityId, string tool, CancellationToken cancellationToken) =>
		GetRunningEditor().SetTerrainToolAsync(terrainEntityId, tool, cancellationToken);

	public Task<FoliageSnapResult> SnapFoliageToTerrainAsync(string? terrainEntityId, CancellationToken cancellationToken) =>
		GetRunningEditor().SnapFoliageToTerrainAsync(terrainEntityId, cancellationToken);

	public Task<FoliagePaintResult> PaintFoliageAsync(
		string? terrainEntityId,
		float localX,
		float localZ,
		float radiusMeters,
		float density,
		IReadOnlyList<string> foliageTypePaths,
		bool erase,
		int? seed,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PaintFoliageAsync(
			terrainEntityId,
			localX,
			localZ,
			radiusMeters,
			density,
			foliageTypePaths,
			erase,
			seed,
			cancellationToken);

	public Task<GameplayStateResult> GetGameplayStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetGameplayStateAsync(cancellationToken);

	public Task<RayTracingSceneStateResult> GetRayTracingSceneStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetRayTracingSceneStateAsync(cancellationToken);

	public Task<PhysicsRaycastResult> RaycastAsync(
		System.Numerics.Vector3 origin,
		System.Numerics.Vector3 direction,
		float maxDistance,
		CancellationToken cancellationToken) =>
		GetRunningEditor().RaycastAsync(origin, direction, maxDistance, cancellationToken);

	public Task<SceneComponentCountsResult> GetSceneComponentCountsAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetSceneComponentCountsAsync(cancellationToken);

	public Task<FoliageStateResult> GetFoliageStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetFoliageStateAsync(cancellationToken);

	public Task<GpuFrameProfileResult> ProfileGpuFramesAsync(int frameCount, CancellationToken cancellationToken) =>
		GetRunningEditor().ProfileGpuFramesAsync(frameCount, cancellationToken);

	public Task<CpuFrameProfileResult> GetCpuFrameProfileAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetCpuFrameProfileAsync(cancellationToken);

	public Task<string> SetViewportFrameLimitAsync(int maxFramesPerSecond, CancellationToken cancellationToken) =>
		GetRunningEditor().SetViewportFrameLimitAsync(maxFramesPerSecond, cancellationToken);

	public Task<string> SetAntiAliasingAsync(string mode, bool enabled, bool casSharpening, CancellationToken cancellationToken) =>
		GetRunningEditor().SetAntiAliasingAsync(mode, enabled, casSharpening, cancellationToken);

	public Task<string> SetFsr3SettingsAsync(
		float alphaTestReactiveScale,
		float transparencyAndCompositionMaskScale,
		bool sharpening,
		float sharpness,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetFsr3SettingsAsync(
			alphaTestReactiveScale,
			transparencyAndCompositionMaskScale,
			sharpening,
			sharpness,
			cancellationToken);

	public Task<string> SetSkyAsync(
		string mode,
		string? hdriAssetPath,
		bool clearHdri,
		float? hdriRotationDegrees,
		float? hdriIntensity,
		float? gradientIntensity,
		ProceduralSkyOverrides procedural,
		string? lightingQuality,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetSkyAsync(
			mode,
			hdriAssetPath,
			clearHdri,
			hdriRotationDegrees,
			hdriIntensity,
			gradientIntensity,
			procedural,
			lightingQuality,
			cancellationToken);

	public Task<string> SetCloudsAsync(CloudOverrides overrides, CancellationToken cancellationToken) =>
		GetRunningEditor().SetCloudsAsync(overrides, cancellationToken);

	public Task<string> SetSunAsync(float elevationDegrees, float azimuthDegrees, float? intensity, CancellationToken cancellationToken) =>
		GetRunningEditor().SetSunAsync(elevationDegrees, azimuthDegrees, intensity, cancellationToken);

	public Task<string> SetRenderScaleAsync(float renderScale, CancellationToken cancellationToken) =>
		GetRunningEditor().SetRenderScaleAsync(renderScale, cancellationToken);

	public Task SetSceneDebugViewAsync(string? debugViewId, CancellationToken cancellationToken) =>
		GetRunningEditor().SetSceneDebugViewAsync(debugViewId, cancellationToken);

	public Task<string> SetRenderEffectsAsync(
		bool ambientOcclusion,
		bool reflections,
		bool diffuseGlobalIllumination,
		bool volumetricFog,
		float? fogShadowDimming,
		float? fixedExposure,
		bool? screenSpaceShadows,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetRenderEffectsAsync(
			ambientOcclusion,
			reflections,
			diffuseGlobalIllumination,
			volumetricFog,
			fogShadowDimming,
			fixedExposure,
			screenSpaceShadows,
			cancellationToken);

	public Task<string> SetShadowFilterAsync(
		bool pcss,
		float? angularDiameter,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetShadowFilterAsync(pcss, angularDiameter, cancellationToken);

	public Task<string> SetShadowCasterCullingAsync(bool enabled, CancellationToken cancellationToken) =>
		GetRunningEditor().SetShadowCasterCullingAsync(enabled, cancellationToken);

	public Task<string> SetGizmosAsync(bool? entityIcons, bool? allColliders, bool? gameplay, CancellationToken cancellationToken) =>
		GetRunningEditor().SetGizmosAsync(entityIcons, allColliders, gameplay, cancellationToken);

	public Task<string> SetMeshLodAsync(bool? enabled, float? bias, float? shadowBias, CancellationToken cancellationToken) =>
		GetRunningEditor().SetMeshLodAsync(enabled, bias, shadowBias, cancellationToken);

	public Task<string> SetWindAsync(
		bool? enabled,
		float? directionDegrees,
		float? strength,
		float? gustStrength,
		float? gustFrequency,
		float? gustScale,
		float? timeSeconds,
		bool releaseTime,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetWindAsync(
			enabled,
			directionDegrees,
			strength,
			gustStrength,
			gustFrequency,
			gustScale,
			timeSeconds,
			releaseTime,
			cancellationToken);

	public Task<string> SetShadowVertexWeldingAsync(bool enabled, CancellationToken cancellationToken) =>
		GetRunningEditor().SetShadowVertexWeldingAsync(enabled, cancellationToken);

	public Task<string> SetDdgiRelocationAsync(bool enabled, CancellationToken cancellationToken) =>
		GetRunningEditor().SetDdgiRelocationAsync(enabled, cancellationToken);

	public Task<string> SetDdgiFinalGatherAsync(bool enabled, string resolution, CancellationToken cancellationToken) =>
		GetRunningEditor().SetDdgiFinalGatherAsync(enabled, resolution, cancellationToken);

	public Task<string> SetReflectionModeAsync(string mode, CancellationToken cancellationToken) =>
		GetRunningEditor().SetReflectionModeAsync(mode, cancellationToken);

	public Task<string> SetRayTracedReflectionsAsync(
		string? sampling,
		string? resolution,
		float? maxRoughness,
		bool? denoise,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetRayTracedReflectionsAsync(
			sampling,
			resolution,
			maxRoughness,
			denoise,
			cancellationToken);

	public Task<string> SetIndirectLightMinimumAsync(float minimum, CancellationToken cancellationToken) =>
		GetRunningEditor().SetIndirectLightMinimumAsync(minimum, cancellationToken);

	public Task SetEntityScaleAsync(Guid entityId, System.Numerics.Vector3 scale, CancellationToken cancellationToken) =>
		GetRunningEditor().SetEntityScaleAsync(entityId, scale, cancellationToken);

	public Task SetEntityRotationAsync(Guid entityId, System.Numerics.Vector3 eulerDegrees, CancellationToken cancellationToken) =>
		GetRunningEditor().SetEntityRotationAsync(entityId, eulerDegrees, cancellationToken);

	public Task<FrameCaptureResult> CaptureFrameAsync(string outputPath, CancellationToken cancellationToken) =>
		GetRunningEditor().CaptureFrameAsync(outputPath, cancellationToken);

	public Task<string> SelectAssetAsync(Guid assetId, CancellationToken cancellationToken) =>
		GetRunningEditor().SelectAssetAsync(assetId, cancellationToken);

	public Task<FrameCaptureResult> CaptureEditorWindowAsync(string outputPath, CancellationToken cancellationToken) =>
		GetRunningEditor().CaptureEditorWindowAsync(outputPath, cancellationToken);

	public Task<SplashScreenPreviewResult> PreviewSplashScreenAsync(float? timeSeconds, CancellationToken cancellationToken) =>
		GetRunningEditor().PreviewSplashScreenAsync(timeSeconds, cancellationToken);

	public Task<GameplayFrameCaptureResult> CaptureGameplayFrameAsync(
		string outputPath,
		int settleFrameCount,
		CancellationToken cancellationToken) =>
		GetRunningEditor().CaptureGameplayFrameAsync(outputPath, settleFrameCount, cancellationToken);

	public Task ShutdownAsync(CancellationToken cancellationToken) =>
		ShutdownAsync(GetRunningEditor(), cancellationToken);

	public async Task ShutdownAsync(EditorRemoteAutomationController editor, CancellationToken cancellationToken)
	{
		if (editor.Stopped.IsCompleted) return;

		await editor.ShutdownAsync(cancellationToken).ConfigureAwait(false);
		await editor.Stopped.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
		while (true)
		{
			lock (_sync)
			{
				if (ReferenceEquals(_editor, editor) == false) return;
			}
			await Task.Delay(10, cancellationToken).ConfigureAwait(false);
		}
	}

	private static Guid ParseEntityId(string entityId)
	{
		if (Guid.TryParse(entityId, out var parsedId) == false)
		{
			throw new InvalidOperationException("entity_id must be a GUID.");
		}

		return parsedId;
	}

	private EditorRemoteAutomationController GetRunningEditor()
	{
		lock (_sync)
		{
			return _editor ?? throw new InvalidOperationException("WolfEngine Editor is not running.");
		}
	}

	public Task<AnimationClipEditorStateResult> OpenClipEditorAsync(Guid assetId, bool discardUnsavedChanges, CancellationToken token) =>
		GetRunningEditor().OpenClipEditorAsync(assetId, discardUnsavedChanges, token);

	public Task<AnimationClipEditorStateResult> CreateClipAsync(string folder, string name, Guid skeletonId, CancellationToken token) =>
		GetRunningEditor().CreateClipAsync(folder, name, skeletonId, token);

	public Task<AnimationClipEditorStateResult> DuplicateClipAsync(Guid assetId, CancellationToken token) =>
		GetRunningEditor().DuplicateClipAsync(assetId, token);

	public Task<AnimationClipEditorStateResult> SelectClipBoneAsync(string? bone, CancellationToken token) =>
		GetRunningEditor().SelectClipBoneAsync(bone, token);

	public Task<AnimationClipEditorStateResult> SetClipBoneLocalTransformAsync(
		string bone,
		System.Numerics.Vector3? position,
		System.Numerics.Vector3? rotationDegrees,
		System.Numerics.Vector3? scale,
		CancellationToken token) =>
		GetRunningEditor().SetClipBoneLocalTransformAsync(bone, position, rotationDegrees, scale, token);

	public Task<AnimationClipEditorStateResult> SetClipPlayheadAsync(int frame, CancellationToken token) =>
		GetRunningEditor().SetClipPlayheadAsync(frame, token);

	public Task<AnimationClipEditorStateResult> SetClipAutoKeyAsync(bool enabled, CancellationToken token) =>
		GetRunningEditor().SetClipAutoKeyAsync(enabled, token);

	public Task<AnimationClipEditorStateResult> SetClipKeyAsync(string? bone, CancellationToken token) =>
		GetRunningEditor().SetClipKeyAsync(bone, token);

	public Task<AnimationClipEditorStateResult> EditClipKeysAsync(string operation, IReadOnlyList<string> keys, int frameDelta, CancellationToken token) =>
		GetRunningEditor().EditClipKeysAsync(operation, keys, frameDelta, token);

	public Task<AnimationClipEditorStateResult> SetClipMetadataAsync(string metadataJson, CancellationToken token) =>
		GetRunningEditor().SetClipMetadataAsync(metadataJson, token);

	public Task<AnimationClipEditorStateResult> ClipHistoryAsync(string operation, CancellationToken token) =>
		GetRunningEditor().ClipHistoryAsync(operation, token);

	public Task<AnimationClipEditorStateResult> SaveClipAsync(CancellationToken token) =>
		GetRunningEditor().SaveClipAsync(token);

	public Task<AnimationClipEditorStateResult> GetClipEditorStateAsync(CancellationToken token) =>
		GetRunningEditor().GetClipEditorStateAsync(token);

	public Task<FrameCaptureResult> CaptureClipPreviewAsync(string path, CancellationToken token) =>
		GetRunningEditor().CaptureClipPreviewAsync(path, token);

	public ValueTask DisposeAsync()
	{
		_startSignal.Dispose();
		return ValueTask.CompletedTask;
	}
    public Task<AnimationGraphInspectionResult> ConfigureAnimationPreviewAsync(Guid asset, Guid model, Guid set, CancellationToken token) => GetRunningEditor().ConfigureAnimationPreviewAsync(asset, model, set, token);
    public Task<AnimationGraphInspectionResult> AnimationPreviewTransportAsync(bool playing, float? seek, float? step, CancellationToken token) => GetRunningEditor().AnimationPreviewTransportAsync(playing, seek, step, token);
    public Task<AnimationGraphInspectionResult> GetAnimationGraphAsync(Guid? entity, CancellationToken token) => GetRunningEditor().GetAnimationGraphAsync(entity, token);
    public Task<AnimationGraphInspectionResult> SetAnimationParameterAsync(Guid? entity, string name, float value, CancellationToken token) => GetRunningEditor().SetAnimationParameterAsync(entity, name, value, token);
    public Task<bool> SetSkinningForceUpdatesAsync(bool forced, CancellationToken token) => GetRunningEditor().SetSkinningForceUpdatesAsync(forced, token);
    public Task<AnimationGraphInspectionResult> EditAnimationGraphAsync(string operation, Guid nodeId, int inputIndex, Guid inputId, CancellationToken token) => GetRunningEditor().EditAnimationGraphAsync(operation, nodeId, inputIndex, inputId, token);
    public Task<FrameCaptureResult> CaptureAnimationPreviewAsync(string path, CancellationToken token) => GetRunningEditor().CaptureAnimationPreviewAsync(path, token);

}
