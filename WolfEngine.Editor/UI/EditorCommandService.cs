using ImGuiNET;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Input;
using WolfEngine.Rendering.Shaders;
using WolfEngine.Utility;

namespace WolfEngine.Editor.UI;

internal interface IEditorEntityDeletionHandler
{
	bool DuplicateSelectedEntity(EditorScene scene);
	bool DeleteSelectedEntity(EditorScene scene);
}

internal interface IEditorAssetDeletionHandler
{
	bool RequestDeleteSelectedItem();
}

internal interface IEditorCommandService
{
	void BindDeletionHandlers(IEditorEntityDeletionHandler? entityDeletionHandler, IEditorAssetDeletionHandler? assetDeletionHandler);
	bool RequestNewScene();
	bool RequestLoadScene(Guid assetId);

	/// <summary>
	/// Closes the open scene, asking about unsaved changes first, then opens the project in the background, loads
	/// its gameplay assembly and reopens the documents it last had open. Returns false while the user is asked.
	/// </summary>
	bool RequestOpenProject(string projectRoot);

	/// <summary>Creates a project and opens it the way <see cref="RequestOpenProject"/> does.</summary>
	bool RequestCreateProject(string parentFolder, string projectName);
	bool RestoreLastScene();

	/// <summary>Reopens the scene and every other document the open project last had open.</summary>
	void RestoreLastDocuments();
	Task LoadSceneForAutomationAsync(Guid assetId, CancellationToken cancellationToken = default);
	Guid? LoadingSceneAssetId { get; }
	bool SaveScene();
	bool RefreshAssetDatabase();
	/// <summary>
	/// Reloads the engine shaders and reports the outcome to the user. Returns the provider's result, or null when the
	/// reload itself failed. The renderer switches to the new shaders at the start of its next frame.
	/// </summary>
	ShaderReloadResult? ReloadEngineShaders();

	IEditorDocument SceneDocument { get; }

	/// <summary>
	/// The document the active workspace owns, or null when it owns none. Save, undo and redo act on it.
	/// </summary>
	IEditorDocument? ActiveDocument { get; }

	IEditorDocument? GetDocument(EditorDocumentKind kind);
	bool SaveActiveDocument();
	bool UndoActiveDocument();
	bool RedoActiveDocument();
	bool DuplicateFocusedSelection();
	bool DeleteFocusedSelection();
	void ProcessShortcuts();
	void DrawPendingDialogs();

	/// <summary>
	/// Starts a scene load that waited for a gameplay rebuild, once the editor has applied the rebuilt assembly.
	/// Call it after the editor applies gameplay build results.
	/// </summary>
	void ProcessDeferredSceneLoad();
}

internal enum PendingSceneReplacementKind
{
	NewScene,
	LoadScene,
	OpenProject
}

internal enum PendingSceneReplacementDecision
{
	Save,
	Discard,
	Cancel
}

/// <summary>Opens or creates a project, returning false with a message when it cannot.</summary>
internal delegate bool EditorProjectOpener(out string errorMessage);

internal readonly record struct PendingSceneReplacement(
	PendingSceneReplacementKind Kind,
	Guid AssetId,
	EditorProjectOpener? ProjectOpener = null);

internal sealed class EditorCommandService : IEditorCommandService
{
	private const string UnsavedScenePopupId = "UnsavedSceneChanges";

	private readonly IEditorSceneWorkspace _sceneWorkspace;
	private readonly IEditorProjectService _projectService;
	private readonly IEditorAssetRefreshService _assetRefreshService;
	private readonly IEditorPlaySession _playSession;
	private readonly IEditorInteractionState _interactionState;
	private readonly IEditorNotificationService _notificationService;
	private readonly IEditorUndoRedoService _undoRedoService;
	private readonly IShaderProvider _shaderProvider;
	private readonly IRenderer _renderer;
	private readonly IEditorOperationService _operationService;
	private readonly IFileDialogService _fileDialogService;
	private readonly IEditorDocumentEditor[] _documentEditors;
	private readonly IEditorDocument[] _documents;
	private readonly IEditorWorkspaceService? _workspaces;
	private readonly IGameplayAssemblyHost? _gameplayAssemblyHost;
	private bool _leftCtrlDown;
	private bool _rightCtrlDown;
	private bool _leftShiftDown;
	private bool _rightShiftDown;
	private bool _leftSuperDown;
	private bool _rightSuperDown;
	private bool _undoPressedThisFrame;
	private bool _redoPressedThisFrame;
	private bool _newPressedThisFrame;
	private bool _savePressedThisFrame;
	private bool _refreshPressedThisFrame;
	private bool _duplicatePressedThisFrame;
	private bool _deletePressedThisFrame;
	private bool _backspacePressedThisFrame;
	private bool _tabPressedThisFrame;

	private IEditorEntityDeletionHandler? _entityDeletionHandler;
	private IEditorAssetDeletionHandler? _assetDeletionHandler;
	private PendingSceneReplacement? _pendingSceneReplacement;
	private bool _openUnsavedScenePopup;
	private Guid? _loadingSceneAssetId;
	private TaskCompletionSource? _automationSceneLoadCompletion;
	private Guid? _sceneLoadAwaitingGameplayReload;
	private TaskCompletionSource? _deferredAutomationSceneLoadCompletion;

	public EditorCommandService(
		IEditorSceneWorkspace sceneWorkspace,
		IEditorProjectService projectService,
		IEditorAssetRefreshService assetRefreshService,
		IEditorPlaySession playSession,
		IEditorInteractionState interactionState,
		IEditorNotificationService notificationService,
		IEditorUndoRedoService undoRedoService,
		IShaderProvider shaderProvider,
		IRenderer renderer,
		IEditorOperationService operationService,
		IFileDialogService fileDialogService,
		IInputSystem inputSystem,
		IEnumerable<IEditorDocumentEditor>? documentEditors = null,
		IGameplayAssemblyHost? gameplayAssemblyHost = null,
		IEnumerable<IEditorDocument>? documents = null,
		IEditorWorkspaceService? workspaces = null)
	{
		_sceneWorkspace = sceneWorkspace ?? throw new ArgumentNullException(nameof(sceneWorkspace));
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_assetRefreshService = assetRefreshService ?? throw new ArgumentNullException(nameof(assetRefreshService));
		_playSession = playSession ?? throw new ArgumentNullException(nameof(playSession));
		_interactionState = interactionState ?? throw new ArgumentNullException(nameof(interactionState));
		_notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
		_undoRedoService = undoRedoService ?? throw new ArgumentNullException(nameof(undoRedoService));
		_shaderProvider = shaderProvider ?? throw new ArgumentNullException(nameof(shaderProvider));
		_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
		_operationService = operationService ?? throw new ArgumentNullException(nameof(operationService));
		_fileDialogService = fileDialogService ?? throw new ArgumentNullException(nameof(fileDialogService));
		ArgumentNullException.ThrowIfNull(inputSystem);
		_documentEditors = documentEditors?.ToArray() ?? [];
		_gameplayAssemblyHost = gameplayAssemblyHost;
		_workspaces = workspaces;
		SceneDocument = new EditorSceneDocument(this);
		_documents =
		[
			SceneDocument,
			.. documents ?? []
		];

		foreach (var document in _documents)
		{
			if (document is IEditorReopenableDocument reopenable)
			{
				var kind = reopenable.Kind;
				reopenable.OpenAssetChanged += assetId => PersistLastDocument(kind, assetId);
			}
		}

		RegisterTrackedButton(inputSystem, "ShortcutUndo", InputActionBinding.KeyZ, callback => _undoPressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutRedo", InputActionBinding.KeyY, callback => _redoPressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutNew", InputActionBinding.KeyN, callback => _newPressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutSave", InputActionBinding.KeyS, callback => _savePressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutRefresh", InputActionBinding.KeyR, callback => _refreshPressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutDuplicate", InputActionBinding.KeyD, callback => _duplicatePressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutDelete", InputActionBinding.KeyDelete, callback => _deletePressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutBackspace", InputActionBinding.KeyBackspace, callback => _backspacePressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutTab", InputActionBinding.KeyTab, callback => _tabPressedThisFrame |= callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutLeftCtrl", InputActionBinding.KeyLeftControl, callback => _leftCtrlDown = callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutRightCtrl", InputActionBinding.KeyRightControl, callback => _rightCtrlDown = callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutLeftShift", InputActionBinding.KeyLeftShift, callback => _leftShiftDown = callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutRightShift", InputActionBinding.KeyRightShift, callback => _rightShiftDown = callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutLeftSuper", InputActionBinding.KeyLeftSuper, callback => _leftSuperDown = callback.Value);
		RegisterTrackedButton(inputSystem, "ShortcutRightSuper", InputActionBinding.KeyRightSuper, callback => _rightSuperDown = callback.Value);
	}

	internal bool HasPendingSceneReplacement => _pendingSceneReplacement.HasValue;
	internal PendingSceneReplacementKind? PendingSceneReplacementType => _pendingSceneReplacement?.Kind;
	public Guid? LoadingSceneAssetId => _loadingSceneAssetId;
	public IEditorDocument SceneDocument { get; }

	public IEditorDocument? ActiveDocument
	{
		get
		{
			// Without workspaces, as in tests, the scene is the only document there is to act on.
			if (_workspaces is null)
			{
				return SceneDocument;
			}

			return GetDocument(_workspaces.ActiveWorkspace.OwnedDocument);
		}
	}

	public void BindDeletionHandlers(IEditorEntityDeletionHandler? entityDeletionHandler, IEditorAssetDeletionHandler? assetDeletionHandler)
	{
		_entityDeletionHandler = entityDeletionHandler;
		_assetDeletionHandler = assetDeletionHandler;
	}

	public bool RequestNewScene()
	{
		if (_playSession.IsActive)
		{
			return false;
		}

		return QueueSceneReplacement(new PendingSceneReplacement(PendingSceneReplacementKind.NewScene, Guid.Empty));
	}

	public bool RequestLoadScene(Guid assetId)
	{
		if (_playSession.IsActive)
		{
			_notificationService.ReportError("Stop play mode before loading another scene.");
			return false;
		}

		if (assetId == Guid.Empty)
		{
			return false;
		}

		return QueueSceneReplacement(new PendingSceneReplacement(PendingSceneReplacementKind.LoadScene, assetId));
	}

	public bool RequestOpenProject(string projectRoot)
	{
		if (string.IsNullOrWhiteSpace(projectRoot))
		{
			return false;
		}

		return RequestProjectSwitch((out string errorMessage) => _projectService.OpenProject(projectRoot, out errorMessage));
	}

	public bool RequestCreateProject(string parentFolder, string projectName)
	{
		return RequestProjectSwitch((out string errorMessage) => _projectService.CreateProject(parentFolder, projectName, out errorMessage));
	}

	private bool RequestProjectSwitch(EditorProjectOpener projectOpener)
	{
		if (_playSession.IsActive)
		{
			_notificationService.ReportError("Stop play mode before opening another project.");
			return false;
		}

		if (_operationService.Current.IsActive || _loadingSceneAssetId.HasValue)
		{
			_notificationService.ReportError("Another editor operation is already in progress.");
			return false;
		}

		return QueueSceneReplacement(new PendingSceneReplacement(PendingSceneReplacementKind.OpenProject, Guid.Empty, projectOpener));
	}

	public bool RestoreLastScene()
	{
		if (_projectService.HasOpenProject == false ||
			string.IsNullOrWhiteSpace(_projectService.ProjectRootPath))
		{
			return false;
		}

		var assetId = EditorPreferences.GetLastDocumentAssetId(_projectService.ProjectRootPath, EditorDocumentKind.Scene);
		if (assetId.HasValue == false ||
			_projectService.TryGetAsset(assetId.Value, out var asset) == false ||
			asset.Type != AssetType.Scene)
		{
			return false;
		}

		return RequestLoadScene(assetId.Value);
	}

	public void RestoreLastDocuments()
	{
		RestoreLastScene();
		if (_projectService.HasOpenProject == false ||
			string.IsNullOrWhiteSpace(_projectService.ProjectRootPath))
		{
			return;
		}

		foreach (var document in _documents)
		{
			if (document is not IEditorReopenableDocument reopenable) continue;

			var assetId = EditorPreferences.GetLastDocumentAssetId(_projectService.ProjectRootPath, reopenable.Kind);
			if (assetId.HasValue == false ||
				_projectService.TryGetAsset(assetId.Value, out var asset) == false)
			{
				continue;
			}

			try
			{
				reopenable.Reopen(asset);
			}
			catch (Exception exception)
			{
				_notificationService.ReportError($"Failed to reopen {EditorDocumentKindNames.Get(reopenable.Kind)} '{asset.Name}': {exception.Message}");
			}
		}
	}

	/// <summary>
	/// Starts the exact replacement path used by the UI and completes when its background load has
	/// been applied to the workspace. Automation explicitly discards unsaved authoring changes,
	/// because it has no interactive confirmation dialog to resolve.
	/// </summary>
	public Task LoadSceneForAutomationAsync(Guid assetId, CancellationToken cancellationToken = default)
	{
		if (assetId == Guid.Empty)
		{
			return Task.FromException(new ArgumentOutOfRangeException(nameof(assetId)));
		}
		if (_automationSceneLoadCompletion is not null || _loadingSceneAssetId.HasValue || _operationService.Current.IsActive)
		{
			return Task.FromException(new InvalidOperationException("Another scene load or editor operation is already in progress."));
		}

		var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_automationSceneLoadCompletion = completion;
		var startedImmediately = RequestLoadScene(assetId);
		if (startedImmediately == false)
		{
			if (_pendingSceneReplacement is { Kind: PendingSceneReplacementKind.LoadScene, AssetId: var pendingAssetId } &&
				pendingAssetId == assetId)
			{
				ResolvePendingSceneReplacement(PendingSceneReplacementDecision.Discard);
			}
			else
			{
				_automationSceneLoadCompletion = null;
				completion.TrySetException(new InvalidOperationException("The editor could not queue the requested scene replacement."));
			}
		}

		return completion.Task.WaitAsync(cancellationToken);
	}

	public bool SaveScene()
	{
		if (CanSaveScene() == false)
		{
			return false;
		}

		try
		{
			if (TryChooseSavePathForNewScene() == false)
			{
				return false;
			}

			_sceneWorkspace.SaveCurrentScene();
			_interactionState.ClearSceneDirty();
			PersistLastScene(_sceneWorkspace.CurrentScene.AssetId);

			return true;
		}
		catch (Exception ex)
		{
			_notificationService.ReportError($"Failed to save scene: {ex.Message}");
			return false;
		}
	}

	private bool TryChooseSavePathForNewScene()
	{
		var scene = _sceneWorkspace.CurrentScene;
		if (string.IsNullOrWhiteSpace(scene.RelativeAssetPath) == false)
		{
			return true;
		}

		var scenesDirectory = Path.Combine(_projectService.ProjectRootPath!, "Assets", "Scenes");
		var selectedPath = _fileDialogService.SaveFile(new FileDialogOptions
		{
			Title = "Save New Scene",
			InitialDirectory = scenesDirectory,
			DefaultFileName = "Untitled Scene"
		});
		if (string.IsNullOrWhiteSpace(selectedPath))
		{
			return false;
		}

		var projectRoot = Path.GetFullPath(_projectService.ProjectRootPath!);
		var fullSelectedPath = Path.GetFullPath(selectedPath);
		var relativeSelectedPath = Path.GetRelativePath(projectRoot, fullSelectedPath);
		var normalizedRelativeSelectedPath = relativeSelectedPath.Replace('\\', '/');
		if (Path.IsPathRooted(relativeSelectedPath) || relativeSelectedPath.StartsWith("..", StringComparison.Ordinal))
		{
			_notificationService.ReportError("Scenes must be saved inside the open project.");
			return false;
		}

		if (normalizedRelativeSelectedPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) == false)
		{
			_notificationService.ReportError("Scenes must be saved inside the project's Assets folder.");
			return false;
		}

		var sceneName = Path.GetFileName(fullSelectedPath);
		if (sceneName.EndsWith(EditorSceneAssetFile.FileExtension, StringComparison.OrdinalIgnoreCase))
		{
			sceneName = sceneName[..^EditorSceneAssetFile.FileExtension.Length];
		}

		if (string.IsNullOrWhiteSpace(sceneName))
		{
			_notificationService.ReportError("Choose a name for the new scene.");
			return false;
		}

		// A scene owns additional cell files, so keep the manifest in a folder named after it.
		var selectedDirectory = Path.GetDirectoryName(relativeSelectedPath) ?? "Assets/Scenes";
		scene.RelativeAssetPath = Path.Combine(selectedDirectory, sceneName, $"{sceneName}{EditorSceneAssetFile.FileExtension}").Replace('\\', '/');
		scene.Name = sceneName;
		return true;
	}

	public bool RefreshAssetDatabase()
	{
		if (_projectService.HasOpenProject == false || _playSession.IsActive)
		{
			return false;
		}

		try
		{
			_assetRefreshService.RefreshOpenSceneAssets();
			return true;
		}
		catch (Exception ex)
		{
			_notificationService.ReportError($"Failed to refresh asset database: {ex.Message}");
			return false;
		}
	}

	public ShaderReloadResult? ReloadEngineShaders()
	{
		try
		{
			var result = _shaderProvider.Reload(_renderer.GetGfxDevice().BackendKind);
			if (result.AppliedArtifactCount > 0)
			{
				_notificationService.ReportInfo($"Reloaded {result.AppliedArtifactCount} engine shader artifact(s).");
			}
			else if (result.Failures.Count == 0)
			{
				_notificationService.ReportInfo("Engine shaders are already up to date.");
			}

			foreach (var failure in result.Failures)
			{
				_notificationService.ReportError($"Shader reload failed for {failure.Request.ProgramId}: {failure.Error}");
			}

			return result;
		}
		catch (Exception ex)
		{
			_notificationService.ReportError($"Failed to reload engine shaders: {ex.Message}");
			return null;
		}
	}

	public IEditorDocument? GetDocument(EditorDocumentKind kind)
	{
		foreach (var document in _documents)
		{
			if (document.Kind == kind)
			{
				return document;
			}
		}

		return null;
	}

	public bool SaveActiveDocument()
	{
		var document = ActiveDocument;
		if (document is null || document.CanSave == false)
		{
			return false;
		}

		return document.Save();
	}

	public bool UndoActiveDocument()
	{
		var document = ActiveDocument;
		if (document is null || document.CanUndo == false)
		{
			return false;
		}

		return document.Undo();
	}

	public bool RedoActiveDocument()
	{
		var document = ActiveDocument;
		if (document is null || document.CanRedo == false)
		{
			return false;
		}

		return document.Redo();
	}

	/// <summary>A document editor with keyboard focus takes delete and duplicate away from the scene.</summary>
	private bool TryGetFocusedEditor(out IEditorDocumentEditor target)
	{
		foreach (var candidate in _documentEditors)
		{
			if (candidate.HasShortcutFocus)
			{
				target = candidate;
				return true;
			}
		}

		target = null!;
		return false;
	}

	public bool DeleteFocusedSelection()
	{
		// Entity shortcuts must target the scene the entities window is showing, which is the isolated
		// runtime scene while play mode is active.
		return _interactionState.FocusedWindow switch
		{
			EditorFocusedWindow.Entities => _entityDeletionHandler?.DeleteSelectedEntity(_playSession.ActiveScene) ?? false,
			EditorFocusedWindow.Assets => _assetDeletionHandler?.RequestDeleteSelectedItem() ?? false,
			_ => false
		};
	}

	public bool DuplicateFocusedSelection()
	{
		return _interactionState.FocusedWindow switch
		{
			EditorFocusedWindow.Entities => _entityDeletionHandler?.DuplicateSelectedEntity(_playSession.ActiveScene) ?? false,
			_ => false
		};
	}

	public void ProcessShortcuts()
	{
		var io = ImGui.GetIO();
		var snapshot = new EditorShortcutSnapshot(
			IsPrimaryModifierDown(),
			IsShiftDown(),
			_undoPressedThisFrame,
			_redoPressedThisFrame,
			_newPressedThisFrame,
			_savePressedThisFrame,
			_refreshPressedThisFrame,
			_duplicatePressedThisFrame,
			_deletePressedThisFrame,
			_backspacePressedThisFrame,
			io.WantTextInput,
			OperatingSystem.IsMacOS(),
			_tabPressedThisFrame);
		// A focused document editor owns every selection shortcut, so none of them can reach the scene
		// through the sticky focused window while that editor has the keyboard.
		var hasFocusedEditor = TryGetFocusedEditor(out var focusedEditor);
		var focusedWindow = hasFocusedEditor ? EditorFocusedWindow.Document : _interactionState.FocusedWindow;
		var shortcut = EditorShortcutCommandResolver.Resolve(snapshot, focusedWindow);
		if (shortcut == EditorShortcutCommand.SwitchToPreviousWorkspace)
		{
			SwitchToPreviousWorkspace();
			ResetShortcutPresses();
			return;
		}

		if (hasFocusedEditor)
		{
			RunFocusedEditorShortcut(focusedEditor, shortcut);
			ResetShortcutPresses();
			return;
		}

		switch (shortcut)
		{
			case EditorShortcutCommand.Undo:
				UndoActiveDocument();
				break;
			case EditorShortcutCommand.Redo:
				RedoActiveDocument();
				break;
			case EditorShortcutCommand.NewScene:
				RequestNewScene();
				break;
			case EditorShortcutCommand.Save:
				SaveActiveDocument();
				break;
			case EditorShortcutCommand.RefreshAssetDatabase:
				RefreshAssetDatabase();
				break;
			case EditorShortcutCommand.DuplicateFocusedSelection:
				DuplicateFocusedSelection();
				break;
			case EditorShortcutCommand.ClearEntitySelection:
				EditorGui.ClearEntitySelection();
				break;
			case EditorShortcutCommand.DeleteFocusedSelection:
				DeleteFocusedSelection();
				break;
		}

		ResetShortcutPresses();
	}

	/// <summary>
	/// Shortcuts while a document editor has focus. Save, undo, redo and refresh work as anywhere else;
	/// scene-only commands such as New Scene do nothing rather than act on a window the user is not
	/// looking at.
	/// </summary>
	private void RunFocusedEditorShortcut(IEditorDocumentEditor editor, EditorShortcutCommand shortcut)
	{
		switch (shortcut)
		{
			case EditorShortcutCommand.Undo:
				UndoActiveDocument();
				break;
			case EditorShortcutCommand.Redo:
				RedoActiveDocument();
				break;
			case EditorShortcutCommand.Save:
				SaveActiveDocument();
				break;
			case EditorShortcutCommand.RefreshAssetDatabase:
				RefreshAssetDatabase();
				break;
			case EditorShortcutCommand.DuplicateFocusedSelection:
				editor.DuplicateSelection();
				break;
			case EditorShortcutCommand.DeleteFocusedSelection:
				editor.DeleteSelection();
				break;
		}
	}

	private void ResetShortcutPresses()
	{
		_undoPressedThisFrame = false;
		_redoPressedThisFrame = false;
		_newPressedThisFrame = false;
		_savePressedThisFrame = false;
		_refreshPressedThisFrame = false;
		_duplicatePressedThisFrame = false;
		_deletePressedThisFrame = false;
		_backspacePressedThisFrame = false;
		_tabPressedThisFrame = false;
	}

	/// <summary>
	/// Tab toggles between the current and the previously active workspace. A running game keeps Tab,
	/// since games commonly bind it.
	/// </summary>
	private void SwitchToPreviousWorkspace()
	{
		if (_workspaces is null || _playSession.State == EditorPlayState.Playing)
		{
			return;
		}

		_workspaces.ActivatePrevious();
	}

	public void DrawPendingDialogs()
	{
		foreach (var editor in _documentEditors)
		{
			editor.DrawDialogs();
		}

		if (_openUnsavedScenePopup)
		{
			ImGui.OpenPopup(UnsavedScenePopupId);
			_openUnsavedScenePopup = false;
		}

		var isOpen = true;
		ImGui.SetNextWindowSize(new System.Numerics.Vector2(460.0f, 0.0f), ImGuiCond.Appearing);
		if (ImGui.BeginPopupModal(UnsavedScenePopupId, ref isOpen, ImGuiWindowFlags.AlwaysAutoResize) == false)
		{
			return;
		}

		ImGui.TextWrapped("The current scene has unsaved changes.");
		ImGui.Spacing();

		var canSave = CanSaveScene();
		if (canSave == false)
		{
			ImGui.BeginDisabled();
		}

		if (ImGui.Button("Save", new System.Numerics.Vector2(100.0f, 0.0f)))
		{
			if (ResolvePendingSceneReplacement(PendingSceneReplacementDecision.Save))
			{
				ImGui.CloseCurrentPopup();
			}
		}

		if (canSave == false)
		{
			ImGui.EndDisabled();
		}

		ImGui.SameLine();
		if (ImGui.Button("Don't Save", new System.Numerics.Vector2(100.0f, 0.0f)))
		{
			ResolvePendingSceneReplacement(PendingSceneReplacementDecision.Discard);
			ImGui.CloseCurrentPopup();
		}

		ImGui.SameLine();
		if (ImGui.Button("Cancel", new System.Numerics.Vector2(100.0f, 0.0f)))
		{
			ResolvePendingSceneReplacement(PendingSceneReplacementDecision.Cancel);
			ImGui.CloseCurrentPopup();
		}

		if (canSave == false)
		{
			ImGui.Spacing();
			ImGui.TextDisabled("Saving is unavailable without an open project.");
		}

		ImGui.EndPopup();
	}

	internal bool ResolvePendingSceneReplacement(PendingSceneReplacementDecision decision)
	{
		if (_pendingSceneReplacement is not { } replacement)
		{
			return false;
		}

		switch (decision)
		{
			case PendingSceneReplacementDecision.Cancel:
				_pendingSceneReplacement = null;
				return false;
			case PendingSceneReplacementDecision.Save:
				if (SaveScene() == false)
				{
					return false;
				}

				break;
		}

		ExecuteSceneReplacement(replacement);
		_pendingSceneReplacement = null;
		return true;
	}

	private bool QueueSceneReplacement(PendingSceneReplacement replacement)
	{
		if (_interactionState.IsSceneDirty == false)
		{
			ExecuteSceneReplacement(replacement);
			return true;
		}

		_pendingSceneReplacement = replacement;
		_openUnsavedScenePopup = true;
		return false;
	}

	private void ExecuteSceneReplacement(PendingSceneReplacement replacement)
	{
		try
		{
			if (replacement.Kind == PendingSceneReplacementKind.LoadScene)
			{
				StartSceneLoad(replacement.AssetId);
				return;
			}

			if (replacement.Kind == PendingSceneReplacementKind.OpenProject)
			{
				StartProjectOpen(replacement.ProjectOpener ?? throw new InvalidOperationException("Opening a project requires a project opener."));
				return;
			}

			_undoRedoService.Clear();
			switch (replacement.Kind)
			{
				case PendingSceneReplacementKind.NewScene:
					_sceneWorkspace.ResetToNewScene();
					EditorGui.ClearEntitySelection();
					break;
				case PendingSceneReplacementKind.LoadScene:
					_sceneWorkspace.LoadScene(replacement.AssetId);
					EditorGui.ClearEntitySelection();
					break;
			}

			_interactionState.ClearSceneDirty();
			PersistLastScene(_sceneWorkspace.CurrentScene.AssetId);
		}
		catch (Exception ex)
		{
			_loadingSceneAssetId = null;
			_notificationService.ReportError(replacement.Kind switch
			{
				PendingSceneReplacementKind.NewScene => $"Failed to create scene: {ex.Message}",
				_ => $"Failed to load scene: {ex.Message}"
			});
		}
	}

	/// <summary>
	/// Replaces the scene with a new one before the project changes: the old scene holds the old project's assets
	/// and gameplay components, which also keeps the old gameplay assembly from unloading.
	/// </summary>
	private void StartProjectOpen(EditorProjectOpener projectOpener)
	{
		_undoRedoService.Clear();
		_sceneWorkspace.ResetToNewScene();
		EditorGui.ClearEntitySelection();
		_interactionState.ClearSceneDirty();

		// The empty scene is not persisted: the closing project should still reopen the scene it last had open.
		var gameplayAssemblyHost = _gameplayAssemblyHost;
		if (_operationService.TryStart(
				"Opening project",
				progress =>
				{
					progress.Report("Loading project assets...");
					if (projectOpener(out var errorMessage) == false)
					{
						throw new InvalidOperationException(errorMessage);
					}

					if (gameplayAssemblyHost is null)
					{
						return;
					}

					progress.Report("Loading gameplay assembly...");
					var gameplayLoad = gameplayAssemblyHost.EnsureLoaded();
					if (gameplayLoad.BuildFailureOutput is { } buildFailureOutput)
					{
						_notificationService.ReportError(GameplayStaleBuildMessage.Create(buildFailureOutput));
					}
				},
				completed: () =>
				{
					PersistLastProject();
					RestoreLastDocuments();
				},
				failed: exception => _notificationService.ReportError($"Failed to open project: {exception.Message}")) == false)
		{
			_notificationService.ReportError("Another editor operation is already in progress.");
		}
	}

	private void PersistLastProject()
	{
		try
		{
			EditorPreferences.SetLastProjectPath(_projectService.ProjectRootPath);
			EditorPreferences.Save();
		}
		catch (Exception exception)
		{
			_notificationService.ReportError($"Failed to save the last open project preference: {exception.Message}");
		}
	}

	private void StartSceneLoad(Guid assetId)
	{
		if (TryStartGameplayBuildBeforeSceneLoad(assetId))
		{
			return;
		}

		StartSceneLoadWithCurrentGameplay(assetId);
	}

	public void ProcessDeferredSceneLoad()
	{
		if (_sceneLoadAwaitingGameplayReload is not { } assetId ||
		    _operationService.Current.IsActive)
		{
			return;
		}

		// The editor applies the build result on its own thread; the scene must not be read before that.
		if (_gameplayAssemblyHost is not null &&
		    (_gameplayAssemblyHost.HasPendingBuildResult || _gameplayAssemblyHost.IsBuildInProgress))
		{
			return;
		}

		_sceneLoadAwaitingGameplayReload = null;
		_automationSceneLoadCompletion = _deferredAutomationSceneLoadCompletion;
		_deferredAutomationSceneLoadCompletion = null;

		// The build output was already reported when the failed result was applied. Applying the build marked the
		// source for a rescan; check it now rather than read the scan from before the build.
		_gameplayAssemblyHost?.CheckSourceStale();
		if (_gameplayAssemblyHost?.LastBuildFailedForCurrentSource == true)
		{
			_notificationService.ReportError(GameplayStaleBuildMessage.Create(buildOutput: null));
		}

		StartSceneLoadWithCurrentGameplay(assetId);
	}

	/// <summary>
	/// Rebuilds gameplay first when its source changed since the loaded build. A scene deserialized with the older
	/// build leaves out the components and fields only the newer source declares, and saving would remove them.
	/// </summary>
	private bool TryStartGameplayBuildBeforeSceneLoad(Guid assetId)
	{
		if (_gameplayAssemblyHost is null ||
		    _gameplayAssemblyHost.CheckSourceStale() == false)
		{
			return false;
		}

		// Rebuilding a tree that just failed would fail again; load with the older build and say so.
		if (_gameplayAssemblyHost.LastBuildFailedForCurrentSource)
		{
			_notificationService.ReportError(GameplayStaleBuildMessage.Create(buildOutput: null));
			return false;
		}

		var gameplayAssemblyHost = _gameplayAssemblyHost;
		var automationCompletion = _automationSceneLoadCompletion;
		_automationSceneLoadCompletion = null;
		_loadingSceneAssetId = assetId;
		if (_operationService.TryStart(
				"Loading scene",
				progress =>
				{
					progress.Report("Building gameplay...");
					if (gameplayAssemblyHost.BuildAndQueueReload() == false)
					{
						// A build started from the toolbar is already running. Its result is applied the same way.
						while (gameplayAssemblyHost.IsBuildInProgress)
						{
							Thread.Sleep(50);
						}
					}
				},
				completed: () =>
				{
					_sceneLoadAwaitingGameplayReload = assetId;
					_deferredAutomationSceneLoadCompletion = automationCompletion;
				},
				failed: exception =>
				{
					_loadingSceneAssetId = null;
					_notificationService.ReportError($"Failed to build gameplay before loading the scene: {exception.Message}");
					automationCompletion?.TrySetException(exception);
				}) == false)
		{
			_loadingSceneAssetId = null;
			_automationSceneLoadCompletion = automationCompletion;
			return false;
		}

		return true;
	}

	private void StartSceneLoadWithCurrentGameplay(Guid assetId)
	{
		var automationCompletion = _automationSceneLoadCompletion;
		_automationSceneLoadCompletion = null;
		EditorScene? loadedScene = null;
		_loadingSceneAssetId = assetId;
		if (_operationService.TryStart(
				"Loading scene",
				progress =>
				{
					progress.Report("Loading scene assets...");
					loadedScene = _sceneWorkspace.LoadSceneAsset(assetId);
				},
				completed: () =>
				{
					try
					{
						_sceneWorkspace.ReplaceCurrentScene(loadedScene ?? throw new InvalidOperationException("Scene loading completed without a scene."));
						_undoRedoService.Clear();
						EditorGui.ClearEntitySelection();
						_interactionState.ClearSceneDirty();
						PersistLastScene(assetId);
						automationCompletion?.TrySetResult();
					}
					catch (Exception exception)
					{
						_notificationService.ReportError($"Failed to load scene: {exception.Message}");
						automationCompletion?.TrySetException(exception);
					}
					finally
					{
						_loadingSceneAssetId = null;
					}
				},
				failed: exception =>
				{
					_loadingSceneAssetId = null;
					_notificationService.ReportError($"Failed to load scene: {exception.Message}");
					automationCompletion?.TrySetException(exception);
				}) == false)
		{
			_loadingSceneAssetId = null;
			_notificationService.ReportError("Another editor operation is already in progress.");
			automationCompletion?.TrySetException(new InvalidOperationException("Another editor operation is already in progress."));
		}
	}

	private void PersistLastScene(Guid assetId)
	{
		PersistLastDocument(EditorDocumentKind.Scene, assetId);
	}

	private void PersistLastDocument(EditorDocumentKind kind, Guid assetId)
	{
		var projectPath = _projectService.ProjectRootPath;
		if (string.IsNullOrWhiteSpace(projectPath)) return;

		try
		{
			EditorPreferences.SetLastDocumentAssetId(projectPath, kind, assetId);
			EditorPreferences.Save();
		}
		catch (Exception exception)
		{
			var name = EditorDocumentKindNames.Get(kind).ToLowerInvariant();
			_notificationService.ReportError($"Failed to save the last open {name} preference: {exception.Message}");
		}
	}

	private bool CanSaveScene()
	{
		return _projectService.HasOpenProject && _playSession.IsActive == false;
	}

	/// <summary>The open scene as a document, so a workspace can own it like any other.</summary>
	private sealed class EditorSceneDocument : IEditorDocument
	{
		private readonly EditorCommandService _commands;

		public EditorSceneDocument(EditorCommandService commands)
		{
			_commands = commands;
		}

		public EditorDocumentKind Kind => EditorDocumentKind.Scene;

		public string? DisplayName
		{
			get
			{
				var name = _commands._sceneWorkspace.CurrentScene.Name;
				return string.IsNullOrWhiteSpace(name) ? "Untitled Scene" : name;
			}
		}

		public bool IsDirty => _commands._interactionState.IsSceneDirty;
		public bool CanSave => _commands.CanSaveScene();
		public bool CanUndo => _commands._undoRedoService.CanUndo;
		public bool CanRedo => _commands._undoRedoService.CanRedo;

		public bool Save()
		{
			return _commands.SaveScene();
		}

		public bool Undo()
		{
			return _commands._undoRedoService.Undo();
		}

		public bool Redo()
		{
			return _commands._undoRedoService.Redo();
		}
	}

	private bool IsPrimaryModifierDown()
	{
		return _leftCtrlDown || _rightCtrlDown || _leftSuperDown || _rightSuperDown;
	}

	private bool IsShiftDown()
	{
		return _leftShiftDown || _rightShiftDown;
	}

	private static void RegisterTrackedButton(IInputSystem inputSystem, string name, InputActionBinding binding, Action<InputActionCallback<bool>> handler)
	{
		inputSystem.RegisterButton(new InputAction
		{
			Name = name,
			Type = InputActionType.Button,
			Bindings = [binding]
		}, handler);
	}
}
