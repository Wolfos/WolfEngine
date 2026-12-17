using WolfEngine.Editor.UnityImport;
namespace WolfEngine.Editor.Automation;

internal sealed record EditorWorkspaceSummaryResult(
	Guid Id,
	string Name,
	string OwnedDocument,
	bool OwnedDocumentHasUnsavedChanges,
	IReadOnlyList<string> OpenWindowIds);

internal sealed record EditorWorkspaceStateResult(
	Guid ActiveWorkspaceId,
	IReadOnlyList<EditorWorkspaceSummaryResult> Workspaces,
	int SavedLayoutCharacterCount);

/// <summary>One editor panel as of the last drawn frame.</summary>
internal sealed record EditorUiWindowResult(
	string Id,
	string DisplayName,
	bool IsOpen,
	bool IsDocked,
	string DockId,
	bool IsSelectedTab,
	bool IsFocused,
	bool IsHovered,
	float X,
	float Y,
	float Width,
	float Height);

/// <summary>Panels that share one dock node, and which of them is the selected tab.</summary>
internal sealed record EditorUiDockNodeResult(
	string DockId,
	string? SelectedWindowId,
	IReadOnlyList<string> WindowIds);

internal sealed record EditorUiStateResult(
	Guid ActiveWorkspaceId,
	string ActiveWorkspaceName,
	string? FocusedWindowId,
	IReadOnlyList<EditorUiWindowResult> Windows,
	IReadOnlyList<EditorUiDockNodeResult> DockNodes,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record UnitySceneImportResult(
	UnitySceneImportReport Report,
	long EditorFrameSequence,
	long RenderFrameSequence);

/// <summary>The holes a Unity export cut into a scene's terrains, and the frames completed once the scene reopened.</summary>
internal sealed record UnityTerrainHolesImportResult(
	UnityTerrainHolesImportReport Report,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record UnityWaterImportResult(
	UnityWaterImportReport Report,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record SceneLoadResult(
	string ScenePath,
	Guid SceneAssetId,
	long EditorFrameSequence,
	long RenderFrameSequence);

/// <param name="State">The editor's Play-mode state: Edit, Playing or Paused.</param>
/// <param name="GamePauseReasons">
/// The Play-mode world's <see cref="WolfEngine.ECS.World.PauseReasons"/>: one bit per pause reason the game holds; 0
/// when it isn't paused or there is no Play-mode world. Independent of <paramref name="State"/>: the editor's own Pause
/// leaves these untouched.
/// </param>
internal sealed record PlayModeStateResult(
	string State,
	uint GamePauseReasons,
	long EditorFrameSequence,
	long RenderFrameSequence);

/// <param name="RenderFrameSequence">Every presented frame, including frames that only drew the UI.</param>
/// <param name="SceneFrameSequence">Frames that ran the render graph; the wait counts these.</param>
internal sealed record RenderFrameWaitResult(
	int RequestedFrameCount,
	long EditorFrameSequence,
	long RenderFrameSequence,
	long SceneFrameSequence);

internal sealed record TerrainLayerPaintResult(
	Guid TerrainEntityId,
	int LayerIndex,
	float LocalX,
	float LocalZ,
	float RadiusMeters,
	float Strength,
	bool Invert,
	long EditorFrameSequence,
	long RenderFrameSequence);

/// <summary>
/// The outcome of an engine shader reload: whether it ran, how many shader artifacts it replaced, any shaders that
/// failed to compile, and the provider's new shader revision. The renderer applies the new shaders at the start of its
/// next frame, so wait for render frames before capturing.
/// </summary>
internal sealed record EngineShaderReloadResult(
	bool Reloaded,
	int AppliedArtifactCount,
	IReadOnlyList<string> Failures,
	long ShaderRevision,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record EditorUndoResult(
	bool Applied,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record TerrainSculptResult(
	Guid TerrainEntityId,
	float LocalX,
	float LocalZ,
	float RadiusMeters,
	float Strength,
	bool Invert,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record FoliageSnapResult(
	Guid TerrainEntityId,
	int Moved,
	int Total);

/// <param name="TerrainAssetId">The terrain asset whose tiles hold the foliage.</param>
/// <param name="Tiles">The tiles whose foliage the stamp changed, as file stems such as <c>x0_y-1</c>.</param>
/// <param name="Total">Placed instances on every tile of the terrain after the stamp.</param>
internal sealed record FoliagePaintResult(
	Guid TerrainEntityId,
	Guid TerrainAssetId,
	int Added,
	int Removed,
	int Total,
	IReadOnlyList<string> Tiles);

/// <summary>A prefab written from an authoring-scene entity subtree, as the hierarchy's Save as Prefab writes it.</summary>
internal sealed record SavedPrefabResult(
	Guid PrefabNodeId,
	string RelativeSourcePath,
	long EditorFrameSequence);

/// <param name="MeshLodLevelCounts">
/// For each mesh renderer the model brought with it, in entity order, its mesh's level of detail count including
/// level 0. 1 for a mesh without coarser levels.
/// </param>
internal sealed record InstantiatedModelResult(
	string AssetName,
	Guid ModelNodeId,
	Guid RootEntityId,
	int SkinnedMeshRendererCount,
	int AnimatorCount,
	long EditorFrameSequence,
	int MeshRendererCount,
	IReadOnlyList<int> MeshLodLevelCounts);

/// <summary>
/// Runtime state of one animator, so animation can be validated by measurement rather than only by
/// looking at a screenshot.
/// </summary>
internal sealed record AnimatorStateResult(
	Guid EntityId,
	string EntityName,
	string ClipName,
	string SkeletonName,
	int BoneCount,
	int TransformTrackCount,
	int MatchedBoneTrackCount,
	int UnmatchedBoneTrackCount,
	float Time,
	float Duration,
	bool Playing,
	/// <summary>Largest translation difference between the current skinning matrices and the bind pose.</summary>
	float MaxBoneOffsetFromBindPose)
{
	/// <summary>Why the animator's graph could not compile or bind, or null when it is running.</summary>
	public string? Diagnostic { get; init; }
}

internal sealed record SkinnedRendererStateResult(
	string EntityName,
	bool HasGpuVertexRange,
	int VertexCount,
	float BindPoseBoundsRadius,
	float InstanceBoundsRadius,
	float WorldScaleX,
	float WorldPositionX,
	float WorldPositionY,
	float WorldPositionZ);

internal sealed record AnimationStateResult(
	int AnimatorCount,
	int SkinnedMeshRendererCount,
	int SkinnedInstancesWithGpuRange,
	IReadOnlyList<AnimatorStateResult> Animators,
	IReadOnlyList<SkinnedRendererStateResult> SkinnedRenderers,
	long EditorFrameSequence,
	long RenderFrameSequence)
{
    public global::WolfEngine.SkinnedGeometryResourceStatistics? PrivateGeometry { get; init; }
    public int LastSkinningDispatchCount { get; init; }
}

internal sealed record GameplayStateResult(
	long Generation,
	string? LoadedAssemblyPath,
	bool IsSourceStale,
	bool IsBuildInProgress,
	bool LastBuildFailedForCurrentSource);

internal sealed record RayTracingSceneStateResult(
	string TlasIdentity,
	long TlasGeneration,
	int TlasInstanceCount,
	int MeshBlasCount,
	int TerrainBlasCount,
	int PendingBlasBuilds,
	string LastTlasUpdateReason,
	int TerrainInstanceCount,
	int PendingRtResourceRetirements,
	ulong LastSubmittedId,
	ulong CompletedId,
	long RenderFrameSequence);

/// <summary>
/// Foliage in the last frame's draw tables, and the ray-tracing instances placed foliage added. The detail fields count
/// what is generated each frame, kept or not; see <see cref="WolfEngine.Rendering.Passes.FoliageDrawStats"/>.
/// </summary>
internal sealed record FoliageStateResult(
	int SetCount,
	int InstanceCount,
	int RendererInstanceCount,
	int ReservationCount,
	long ReservedBatchSlots,
	int ExpansionCapacity,
	int DetailSetCount,
	int DetailTypeCount,
	int DetailCandidateCount,
	float DetailDistanceScale,
	int TlasInstanceCount,
	long RenderFrameSequence)
{
	/// <summary>Per tile of each terrain in the authoring scene, its placed instances and cells, as the terrain asset holds them.</summary>
	public IReadOnlyList<FoliageTileState> PlacedTiles { get; init; } = [];
}

/// <summary>One terrain tile's placed foliage.</summary>
/// <param name="Tile">The tile's file stem, such as <c>x0_y-1</c>.</param>
internal sealed record FoliageTileState(Guid TerrainEntityId, string Tile, int Instances, int Cells);

internal sealed record FrameCaptureResult(
	string OutputPath,
	int Width,
	int Height,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record GameplayFrameCaptureResult(
	string OutputPath,
	int Width,
	int Height,
	string CameraName,
	float CameraFov,
	float CameraPositionX,
	float CameraPositionY,
	float CameraPositionZ,
	float CameraForwardX,
	float CameraForwardY,
	float CameraForwardZ,
	bool EnteredPlayMode,
	int SettledRenderFrameCount,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record GpuTimingStatistics(
	int SampleCount,
	double MedianMilliseconds,
	double P95Milliseconds,
	double MaximumMilliseconds);

internal sealed record GpuScopeProfileResult(string Name, GpuTimingStatistics Timing);

internal sealed record GpuPassProfileResult(
	string Name,
	GpuTimingStatistics Timing,
	IReadOnlyList<GpuScopeProfileResult> Scopes);

internal sealed record GpuFrameProfileResult(
	int RequestedFrameCount,
	IReadOnlyList<ulong> GpuFrameIndices,
	IReadOnlyList<GpuPassProfileResult> Passes,
	long EditorFrameSequence,
	long RenderFrameSequence)
{
	/// <summary>Sum of measured GPU scopes per completed frame, excluding uninstrumented work.</summary>
	public GpuTimingStatistics? MeasuredGpuWork { get; init; }
}

internal sealed record CpuProfileNodeResult(
	string Name,
	double DurationMilliseconds,
	long AllocatedBytes,
	IReadOnlyList<CpuProfileNodeResult> Children);

internal sealed record CpuThreadProfileResult(
	int ThreadId,
	string ThreadName,
	CpuProfileNodeResult Root);

internal sealed record CpuFrameProfileResult(
	IReadOnlyList<CpuThreadProfileResult> Threads,
	long EditorFrameSequence,
	long RenderFrameSequence);

internal sealed record AnimationGraphInspectionResult(string? Diagnostic, float Time, bool Playing,
    int BoneCount, int NodeCount, IReadOnlyList<global::WolfEngine.Animation.AnimationContribution> Contributions,
    IReadOnlyList<global::WolfEngine.Animation.AnimationStateInspection> States, IReadOnlyDictionary<string, float> Curves,
    IReadOnlyList<global::WolfEngine.Animation.AnimationPresentationMarker> Markers)
{
    public ulong PoseHash { get; init; }
}

/// <summary>The clip editor as automation sees it: the open clip, selection, playhead, keys and preview pose.</summary>
/// <param name="KeyFrames">Keyed frames per bone name.</param>
/// <param name="UnkeyedBones">Bones with edits that are shown but not keyed.</param>
/// <param name="SelectedBoneLocal">The selected bone's local transform at the playhead, as position, Euler degrees and scale.</param>
/// <param name="PreviewPoseHash">Hash of the preview pose, or zero without a preview. Changes whenever any bone moves.</param>
internal sealed record AnimationClipEditorStateResult(
	string? AssetId,
	string ClipName,
	string? Diagnostic,
	bool IsReadOnly,
	bool IsDirty,
	bool IsPromptPending,
	int FramesPerSecond,
	int LengthFrames,
	bool Loop,
	float PlayheadFrame,
	bool IsPlaying,
	bool AutoKey,
	string? SkeletonId,
	int SkeletonBoneCount,
	string? PreviewModelId,
	string? SelectedBone,
	AnimationClipBoneTransformResult? SelectedBoneLocal,
	IReadOnlyDictionary<string, int[]> KeyFrames,
	IReadOnlyList<string> UnkeyedBones,
	int SelectedKeyCount,
	bool CanUndo,
	bool CanRedo,
	ulong PreviewPoseHash,
	bool CanEditMetadata,
	Animation.AnimationCurve[] Curves,
	Animation.AnimationMarker[] Markers);

internal sealed record AnimationClipBoneTransformResult(float[] Position, float[] RotationDegrees, float[] Scale);

