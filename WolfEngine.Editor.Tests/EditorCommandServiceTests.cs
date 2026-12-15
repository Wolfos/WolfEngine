using NSubstitute;
using System.Text.Json;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Input;
using WolfEngine.Rendering.Shaders;
using WolfEngine.Utility;

namespace WolfEngine.Editor.Tests;

[TestFixture]
[NonParallelizable]
public sealed class EditorCommandServiceTests
{
	private string? _previousPreferencesPath;
	private string _preferencesDirectory = null!;
	private string _preferencesPath = null!;

	[SetUp]
	public void SetUpPreferences()
	{
		_previousPreferencesPath = Environment.GetEnvironmentVariable("WOLF_EDITOR_PREFERENCES_PATH");
		_preferencesDirectory = Path.Combine(Path.GetTempPath(), "WolfEngine.SceneHistory.Tests", Guid.NewGuid().ToString("N"));
		_preferencesPath = Path.Combine(_preferencesDirectory, "EditorPreferences.json");
		Environment.SetEnvironmentVariable("WOLF_EDITOR_PREFERENCES_PATH", _preferencesPath);
		_ = new EditorPreferences();
	}

	[TearDown]
	public void TearDownPreferences()
	{
		Environment.SetEnvironmentVariable("WOLF_EDITOR_PREFERENCES_PATH", _previousPreferencesPath);
		if (Directory.Exists(_preferencesDirectory))
		{
			Directory.Delete(_preferencesDirectory, true);
		}
	}

	[Test]
	public void LoadScene_PersistsIdentityAndRestoresThroughSceneReplacement()
	{
		var fixture = CreateCommandFixture();
		var sceneId = Guid.NewGuid();
		fixture.ProjectService.HasOpenProject.Returns(true);
		fixture.ProjectService.TryGetAsset(sceneId, out Arg.Any<AssetDatabaseEntry>()).Returns(call =>
		{
			call[1] = new AssetDatabaseEntry { Id = sceneId, Type = AssetType.Scene, Name = "Renamed Scene" };

			return true;
		});
		fixture.Service.RequestLoadScene(sceneId);

		// Rehydrate the saved preferences to simulate a fresh editor session.
		_ = JsonSerializer.Deserialize<EditorPreferences>(File.ReadAllText(_preferencesPath));
		fixture.SceneWorkspace.ClearReceivedCalls();

		Assert.That(fixture.Service.RestoreLastScene(), Is.True);
		fixture.SceneWorkspace.Received(1).LoadSceneAsset(sceneId);
		fixture.SceneWorkspace.Received(1).ReplaceCurrentScene(Arg.Any<EditorScene>());
	}

	[Test]
	public void RestoreLastScene_DoesNotUseAnotherProjectsScene()
	{
		var fixture = CreateCommandFixture();
		fixture.ProjectService.HasOpenProject.Returns(true);
		fixture.Service.RequestLoadScene(Guid.NewGuid());
		fixture.ProjectService.ProjectRootPath.Returns("/other-project");
		fixture.SceneWorkspace.ClearReceivedCalls();

		Assert.That(fixture.Service.RestoreLastScene(), Is.False);
		fixture.SceneWorkspace.DidNotReceive().LoadSceneAsset(Arg.Any<Guid>());
	}

	[TestCase(false, AssetType.Scene)]
	[TestCase(true, AssetType.Material)]
	public void RestoreLastScene_SkipsMissingOrNonSceneAssets(bool found, AssetType type)
	{
		var fixture = CreateCommandFixture();
		var sceneId = Guid.NewGuid();
		fixture.ProjectService.HasOpenProject.Returns(true);
		EditorPreferences.SetLastDocumentAssetId("/project", EditorDocumentKind.Scene, sceneId);
		fixture.ProjectService.TryGetAsset(sceneId, out Arg.Any<AssetDatabaseEntry>()).Returns(call =>
		{
			call[1] = new AssetDatabaseEntry { Id = sceneId, Type = type };

			return found;
		});

		Assert.That(fixture.Service.RestoreLastScene(), Is.False);
		fixture.SceneWorkspace.DidNotReceive().LoadSceneAsset(Arg.Any<Guid>());
	}

	[Test]
	public void NewScene_ClearsOnlyTheCurrentProjectsRememberedScene()
	{
		var fixture = CreateCommandFixture();
		var otherSceneId = Guid.NewGuid();
		EditorPreferences.SetLastDocumentAssetId("/other-project", EditorDocumentKind.Scene, otherSceneId);
		fixture.Service.RequestLoadScene(Guid.NewGuid());

		fixture.Service.RequestNewScene();

		_ = JsonSerializer.Deserialize<EditorPreferences>(File.ReadAllText(_preferencesPath));
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.Scene), Is.Null);
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/other-project", EditorDocumentKind.Scene), Is.EqualTo(otherSceneId));
	}

	[Test]
	public void FailedSceneLoad_KeepsPreviousRememberedScene()
	{
		var fixture = CreateCommandFixture();
		var previousSceneId = Guid.NewGuid();
		EditorPreferences.SetLastDocumentAssetId("/project", EditorDocumentKind.Scene, previousSceneId);
		fixture.SceneWorkspace.When(workspace => workspace.LoadSceneAsset(Arg.Any<Guid>()))
			.Do(_ => throw new InvalidOperationException("Invalid scene"));

		fixture.Service.RequestLoadScene(Guid.NewGuid());

		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.Scene), Is.EqualTo(previousSceneId));
		fixture.SceneWorkspace.DidNotReceive().ReplaceCurrentScene(Arg.Any<EditorScene>());
	}

	[Test]
	public void SaveNewScene_RemembersItsAssignedAssetId()
	{
		var fixture = CreateCommandFixture();
		var sceneId = Guid.NewGuid();
		fixture.ProjectService.HasOpenProject.Returns(true);
		fixture.SceneWorkspace.When(workspace => workspace.SaveCurrentScene()).Do(_ =>
		{
			fixture.SceneWorkspace.CurrentScene.AssetId = sceneId;
		});

		Assert.That(fixture.Service.SaveScene(), Is.True);

		_ = JsonSerializer.Deserialize<EditorPreferences>(File.ReadAllText(_preferencesPath));
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.Scene), Is.EqualTo(sceneId));
	}

	[Test]
	public void ReopenableDocument_PersistsItsOpenAssetPerKind()
	{
		var fixture = CreateCommandFixture();
		var graphId = Guid.NewGuid();
		var clipId = Guid.NewGuid();
		var graph = CreateReopenableDocument(EditorDocumentKind.AnimationGraph);
		var clip = CreateReopenableDocument(EditorDocumentKind.AnimationClip);
		_ = CreateServiceWithDocuments(fixture, new EditorWorkspaceService((EditorWorkspacePreferences?)null), graph, clip);

		graph.OpenAssetChanged += Raise.Event<Action<Guid>>(graphId);
		clip.OpenAssetChanged += Raise.Event<Action<Guid>>(clipId);
		clip.OpenAssetChanged += Raise.Event<Action<Guid>>(Guid.Empty);

		var options = new JsonSerializerOptions
		{
			Converters = { new JsonStringEnumConverter() }
		};
		_ = JsonSerializer.Deserialize<EditorPreferences>(File.ReadAllText(_preferencesPath), options);
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.AnimationGraph), Is.EqualTo(graphId));
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.AnimationClip), Is.Null);
	}

	[Test]
	public void RestoreLastDocuments_ReopensEachDocumentByAssetId()
	{
		var fixture = CreateCommandFixture();
		var graphId = Guid.NewGuid();
		var clipId = Guid.NewGuid();
		fixture.ProjectService.HasOpenProject.Returns(true);
		EditorPreferences.SetLastDocumentAssetId("/project", EditorDocumentKind.AnimationGraph, graphId);
		EditorPreferences.SetLastDocumentAssetId("/project", EditorDocumentKind.AnimationClip, clipId);
		var movedGraph = new AssetDatabaseEntry
		{
			Id = graphId,
			Name = "Renamed",
			RelativeSourcePath = "Moved/Renamed.animgraph.json"
		};
		fixture.ProjectService.TryGetAsset(graphId, out Arg.Any<AssetDatabaseEntry>()).Returns(call =>
		{
			call[1] = movedGraph;

			return true;
		});
		var graph = CreateReopenableDocument(EditorDocumentKind.AnimationGraph);
		var clip = CreateReopenableDocument(EditorDocumentKind.AnimationClip);
		var service = CreateServiceWithDocuments(fixture, new EditorWorkspaceService((EditorWorkspacePreferences?)null), graph, clip);

		service.RestoreLastDocuments();

		graph.Received(1).Reopen(movedGraph);
		clip.DidNotReceive().Reopen(Arg.Any<AssetDatabaseEntry>());
	}

	[Test]
	public void MigrateLastSceneAssetIds_MovesScenesIntoDocumentIds()
	{
		var sceneId = Guid.NewGuid();
		var projectKey = Path.TrimEndingDirectorySeparator(Path.GetFullPath("/project"));
		var preferences = new EditorPreferences
		{
			LastSceneAssetIds = new Dictionary<string, Guid> { [projectKey] = sceneId }
		};

		EditorPreferences.MigrateLastSceneAssetIds(preferences);

		Assert.That(preferences.LastSceneAssetIds, Is.Null);
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.Scene), Is.EqualTo(sceneId));
	}

	private static IEditorReopenableDocument CreateReopenableDocument(EditorDocumentKind kind)
	{
		var document = Substitute.For<IEditorReopenableDocument>();
		document.Kind.Returns(kind);
		document.Reopen(Arg.Any<AssetDatabaseEntry>()).Returns(true);

		return document;
	}

	[Test]
	public void ActiveDocument_FollowsTheActiveWorkspacesOwnedDocument()
	{
		var fixture = CreateCommandFixture();
		fixture.ProjectService.HasOpenProject.Returns(true);
		var graph = Substitute.For<IEditorDocument>();
		graph.Kind.Returns(EditorDocumentKind.AnimationGraph);
		graph.CanSave.Returns(true);
		graph.CanUndo.Returns(true);
		graph.Save().Returns(true);
		graph.Undo().Returns(true);
		var workspaces = new EditorWorkspaceService((EditorWorkspacePreferences?)null);
		var service = CreateServiceWithDocuments(fixture, workspaces, graph);

		Assert.That(service.ActiveDocument, Is.SameAs(service.SceneDocument));

		workspaces.Activate(EditorWorkspaceService.AnimationWorkspaceId);

		Assert.That(service.ActiveDocument, Is.SameAs(graph));
		Assert.That(service.SaveActiveDocument(), Is.True);
		Assert.That(service.UndoActiveDocument(), Is.True);
		graph.Received(1).Save();
		graph.Received(1).Undo();
		fixture.SceneWorkspace.DidNotReceive().SaveCurrentScene();
		fixture.UndoRedoService.DidNotReceive().Undo();
	}

	[Test]
	public void ActiveDocument_IsNullWhenTheWorkspaceOwnsNoDocumentOrItsKindIsMissing()
	{
		var fixture = CreateCommandFixture();
		fixture.ProjectService.HasOpenProject.Returns(true);
		var workspaces = new EditorWorkspaceService((EditorWorkspacePreferences?)null);
		var service = CreateServiceWithDocuments(fixture, workspaces);

		workspaces.TryConfigure(EditorWorkspaceService.SceneWorkspaceId, "Scene", EditorDocumentKind.None, out _);

		Assert.That(service.ActiveDocument, Is.Null);
		Assert.That(service.SaveActiveDocument(), Is.False);

		workspaces.Activate(EditorWorkspaceService.AnimateWorkspaceId);

		Assert.That(service.ActiveDocument, Is.Null);
		fixture.SceneWorkspace.DidNotReceive().SaveCurrentScene();
	}

	private static EditorCommandService CreateServiceWithDocuments(
		CommandFixture fixture,
		IEditorWorkspaceService workspaces,
		params IEditorDocument[] documents)
	{
		return new EditorCommandService(
			fixture.SceneWorkspace,
			fixture.ProjectService,
			fixture.AssetRefreshService,
			fixture.PlaySession,
			fixture.InteractionState,
			fixture.NotificationService,
			fixture.UndoRedoService,
			Substitute.For<IShaderProvider>(),
			Substitute.For<IRenderer>(),
			fixture.OperationService,
			fixture.FileDialogService,
			new InputSystem(),
			documents: documents,
			workspaces: workspaces);
	}

	[Test]
	public void EntitySelection_PreservesInsertionOrderAndAddsVisibleRange()
	{
		var world = new World(WorldTag.Authoring);
		var first = world.CreateEntity("First");
		var second = world.CreateEntity("Second");
		var third = world.CreateEntity("Third");
		var fourth = world.CreateEntity("Fourth");
		var visibleEntities = new[] { first, second, third, fourth };

		EditorGui.ReplaceEntitySelection(second, world, requestFocus: false);
		EditorGui.AddEntitySelection(fourth, world, requestFocus: false);
		EditorGui.AddEntitySelection(fourth, world, requestFocus: false);
		EditorGui.AddEntitySelectionRange(visibleEntities, first, world, requestFocus: false);

		Assert.That(EditorGui.SelectedEntities, Is.EqualTo(new[] { second, fourth, first, third }));
		Assert.That(EditorGui.SelectedEntity, Is.EqualTo(second));
		Assert.That(EditorGui.SelectionRangeAnchor, Is.EqualTo(first));
		EditorGui.ClearEntitySelection();
	}

	[Test]
	public void EntitySelection_PrunesDestroyedEntitiesAndKeepsFirstLiveEntity()
	{
		var world = new World(WorldTag.Authoring);
		var first = world.CreateEntity("First");
		var second = world.CreateEntity("Second");
		EditorGui.ReplaceEntitySelection(first, world, requestFocus: false);
		EditorGui.AddEntitySelection(second, world, requestFocus: false);

		world.DestroyEntity(first);
		EditorGui.RefreshSelectedEntity(world, requestFocus: false);

		Assert.That(EditorGui.SelectedEntities, Is.EqualTo(new[] { second }));
		Assert.That(EditorGui.SelectedEntity, Is.EqualTo(second));
		EditorGui.ClearEntitySelection();
	}

	[Test]
	public void RestoredEntitySelection_DoesNotAskForTheComponentsWindow()
	{
		var runtimeScene = new EditorScene();
		var kept = runtimeScene.World.CreateEntity("Kept");
		var other = runtimeScene.World.CreateEntity("Other");
		var keptId = Guid.NewGuid();
		runtimeScene.EntityIds[kept] = keptId;
		runtimeScene.EntityIds[other] = Guid.NewGuid();

		// Entering Play restores the authoring selection onto the runtime copy; with a focus request
		// pending, the editor would open Components in whichever workspace is active.
		EditorGui.RestoreEntitySelection(runtimeScene, [keptId]);

		Assert.That(EditorGui.SelectedEntities, Is.EqualTo(new[] { kept }));
		Assert.That(EditorGui.ConsumeComponentsWindowFocusRequest(), Is.False);
		EditorGui.ClearEntitySelection();
	}

	[Test]
	public void EntitySelection_AggregatesComponentTypesAcrossSelectedEntitiesInSelectionOrder()
	{
		var world = new World(WorldTag.Authoring);
		var first = world.CreateEntity("First");
		var second = world.CreateEntity("Second");
		var third = world.CreateEntity("Third");
		world.AddComponent(first, new SelectionTestLight());
		world.AddComponent(first, new SelectionTestSpinner());
		world.AddComponent(second, new SelectionTestLight());
		world.AddComponent(third, new SelectionTestSpinner());

		EditorGui.ReplaceEntitySelection(first, world, requestFocus: false);
		EditorGui.AddEntitySelection(second, world, requestFocus: false);
		EditorGui.AddEntitySelection(third, world, requestFocus: false);

		Assert.That(EditorGui.SelectedComponentTypes.Count(type => type == typeof(SelectionTestLight)), Is.EqualTo(1));
		Assert.That(EditorGui.SelectedComponentTypes.Count(type => type == typeof(SelectionTestSpinner)), Is.EqualTo(1));
		Assert.That(EditorGui.SelectedComponentTypes.IndexOf(typeof(SelectionTestLight)), Is.LessThan(EditorGui.SelectedComponentTypes.IndexOf(typeof(SelectionTestSpinner))));
		EditorGui.ClearEntitySelection();
	}

	[Test]
	public void ShortcutResolver_MapsPlainTabToPreviousWorkspace()
	{
		var tab = new EditorShortcutSnapshot(false, false, false, false, false, false, false, false, false, false, false, false, TabPressed: true);
		var ctrlTab = tab with { PrimaryModifierDown = true };
		var shiftTab = tab with { ShiftDown = true };
		var typingTab = tab with { IsTextInputActive = true };

		Assert.That(EditorShortcutCommandResolver.Resolve(tab, EditorFocusedWindow.None), Is.EqualTo(EditorShortcutCommand.SwitchToPreviousWorkspace));
		Assert.That(EditorShortcutCommandResolver.Resolve(tab, EditorFocusedWindow.Document), Is.EqualTo(EditorShortcutCommand.SwitchToPreviousWorkspace));
		Assert.That(EditorShortcutCommandResolver.Resolve(ctrlTab, EditorFocusedWindow.None), Is.EqualTo(EditorShortcutCommand.None));
		Assert.That(EditorShortcutCommandResolver.Resolve(shiftTab, EditorFocusedWindow.None), Is.EqualTo(EditorShortcutCommand.None));
		Assert.That(EditorShortcutCommandResolver.Resolve(typingTab, EditorFocusedWindow.None), Is.EqualTo(EditorShortcutCommand.None));
	}

	[Test]
	public void ShortcutResolver_MapsSceneCommandsAndFocusedDelete()
	{
		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, false, false, false, true, false, false, false, false, false, false, false),
				EditorFocusedWindow.None),
			Is.EqualTo(EditorShortcutCommand.NewScene));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, false, false, false, false, true, false, false, false, false, false, false),
				EditorFocusedWindow.None),
			Is.EqualTo(EditorShortcutCommand.Save));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, false, false, false, false, false, true, false, false, false, false, false),
				EditorFocusedWindow.None),
			Is.EqualTo(EditorShortcutCommand.RefreshAssetDatabase));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, false, false, false, false, false, false, true, false, false, false, false),
				EditorFocusedWindow.Entities),
			Is.EqualTo(EditorShortcutCommand.DuplicateFocusedSelection));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(false, true, false, false, false, false, false, true, false, false, false, false),
				EditorFocusedWindow.Entities),
			Is.EqualTo(EditorShortcutCommand.ClearEntitySelection));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(false, false, false, false, false, false, false, false, true, false, false, false),
				EditorFocusedWindow.Entities),
			Is.EqualTo(EditorShortcutCommand.DeleteFocusedSelection));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, false, false, false, false, false, false, false, false, true, false, true),
				EditorFocusedWindow.Assets),
			Is.EqualTo(EditorShortcutCommand.DeleteFocusedSelection));
	}

	[Test]
	public void ShortcutResolver_SuppressesShortcutsWhileTyping()
	{
		var command = EditorShortcutCommandResolver.Resolve(
			new EditorShortcutSnapshot(true, true, true, true, true, true, true, true, true, true, true, true),
			EditorFocusedWindow.Entities);

		Assert.That(command, Is.EqualTo(EditorShortcutCommand.None));
	}

	[Test]
	public void ShortcutResolver_MapsUndoAndRedo()
	{
		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, false, true, false, false, false, false, false, false, false, false, false),
				EditorFocusedWindow.None),
			Is.EqualTo(EditorShortcutCommand.Undo));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, true, true, false, false, false, false, false, false, false, false, true),
				EditorFocusedWindow.None),
			Is.EqualTo(EditorShortcutCommand.Redo));

		Assert.That(
			EditorShortcutCommandResolver.Resolve(
				new EditorShortcutSnapshot(true, false, false, true, false, false, false, false, false, false, false, false),
				EditorFocusedWindow.None),
			Is.EqualTo(EditorShortcutCommand.Redo));
	}

	[Test]
	public void RequestNewScene_WithDirtyScene_QueuesConfirmationUntilConfirmed()
	{
		var fixture = CreateCommandFixture();
		fixture.InteractionState.MarkSceneDirty();

		var completedImmediately = fixture.Service.RequestNewScene();

		Assert.That(completedImmediately, Is.False);
		Assert.That(fixture.Service.HasPendingSceneReplacement, Is.True);
		Assert.That(fixture.Service.PendingSceneReplacementType, Is.EqualTo(PendingSceneReplacementKind.NewScene));
		fixture.SceneWorkspace.DidNotReceive().ResetToNewScene();
	}

	[Test]
	public void RequestOpenProject_WithDirtyScene_QueuesConfirmationBeforeOpeningProject()
	{
		var fixture = CreateCommandFixture();
		fixture.InteractionState.MarkSceneDirty();

		var completedImmediately = fixture.Service.RequestOpenProject("/other");

		Assert.That(completedImmediately, Is.False);
		Assert.That(fixture.Service.PendingSceneReplacementType, Is.EqualTo(PendingSceneReplacementKind.OpenProject));
		fixture.ProjectService.DidNotReceive().OpenProject(Arg.Any<string>(), out Arg.Any<string>());
		fixture.SceneWorkspace.DidNotReceive().ResetToNewScene();
	}

	[Test]
	public void RequestOpenProject_ClosesSceneBeforeOpeningProject()
	{
		var fixture = CreateCommandFixture();
		var oldSceneId = Guid.NewGuid();
		EditorPreferences.SetLastDocumentAssetId("/project", EditorDocumentKind.Scene, oldSceneId);
		fixture.ProjectService.OpenProject("/other", out Arg.Any<string>()).Returns(true);

		var completedImmediately = fixture.Service.RequestOpenProject("/other");

		Assert.That(completedImmediately, Is.True);
		Received.InOrder(() =>
		{
			fixture.SceneWorkspace.ResetToNewScene();
			fixture.ProjectService.OpenProject("/other", out Arg.Any<string>());
		});
		Assert.That(fixture.InteractionState.IsSceneDirty, Is.False);
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.Scene), Is.EqualTo(oldSceneId));
	}

	[Test]
	public void ResolvePendingSceneReplacement_SaveThenNewScene_SavesAndClearsDirtyState()
	{
		var fixture = CreateCommandFixture();
		fixture.ProjectService.HasOpenProject.Returns(true);
		fixture.InteractionState.MarkSceneDirty();
		fixture.Service.RequestNewScene();

		var resolved = fixture.Service.ResolvePendingSceneReplacement(PendingSceneReplacementDecision.Save);

		Assert.That(resolved, Is.True);
		fixture.SceneWorkspace.Received(1).SaveCurrentScene();
		fixture.SceneWorkspace.Received(1).ResetToNewScene();
		Assert.That(fixture.InteractionState.IsSceneDirty, Is.False);
		Assert.That(fixture.Service.HasPendingSceneReplacement, Is.False);
	}

	[Test]
	public void RequestLoadScene_WithDirtyScene_UsesSameConfirmationFlow()
	{
		var fixture = CreateCommandFixture();
		var sceneId = Guid.NewGuid();
		fixture.InteractionState.MarkSceneDirty();

		fixture.Service.RequestLoadScene(sceneId);
		var resolved = fixture.Service.ResolvePendingSceneReplacement(PendingSceneReplacementDecision.Discard);

		Assert.That(resolved, Is.True);
		fixture.SceneWorkspace.Received(1).LoadSceneAsset(sceneId);
		fixture.SceneWorkspace.Received(1).ReplaceCurrentScene(Arg.Any<EditorScene>());
		Assert.That(fixture.Service.HasPendingSceneReplacement, Is.False);
		Assert.That(fixture.InteractionState.IsSceneDirty, Is.False);
	}

	[Test]
	public void ResolvePendingSceneReplacement_Cancel_KeepsCurrentScene()
	{
		var fixture = CreateCommandFixture();
		var sceneId = Guid.NewGuid();
		EditorPreferences.SetLastDocumentAssetId("/project", EditorDocumentKind.Scene, sceneId);
		fixture.InteractionState.MarkSceneDirty();
		fixture.Service.RequestNewScene();

		var resolved = fixture.Service.ResolvePendingSceneReplacement(PendingSceneReplacementDecision.Cancel);

		Assert.That(resolved, Is.False);
		fixture.SceneWorkspace.DidNotReceive().SaveCurrentScene();
		fixture.SceneWorkspace.DidNotReceive().ResetToNewScene();
		Assert.That(fixture.Service.HasPendingSceneReplacement, Is.False);
		Assert.That(fixture.InteractionState.IsSceneDirty, Is.True);
		Assert.That(EditorPreferences.GetLastDocumentAssetId("/project", EditorDocumentKind.Scene), Is.EqualTo(sceneId));
	}

	[Test]
	public void DeleteFocusedSelection_RoutesToFocusedHandlerOnly()
	{
		var fixture = CreateCommandFixture();
		var entityHandler = new TrackingEntityDeletionHandler();
		var assetHandler = new TrackingAssetDeletionHandler();
		fixture.Service.BindDeletionHandlers(entityHandler, assetHandler);

		fixture.InteractionState.BeginFrame();
		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.Entities);
		Assert.That(fixture.Service.DeleteFocusedSelection(), Is.True);
		Assert.That(entityHandler.CallCount, Is.EqualTo(1));
		Assert.That(assetHandler.CallCount, Is.EqualTo(0));

		fixture.InteractionState.BeginFrame();
		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.Assets);
		Assert.That(fixture.Service.DeleteFocusedSelection(), Is.True);
		Assert.That(entityHandler.CallCount, Is.EqualTo(1));
		Assert.That(assetHandler.CallCount, Is.EqualTo(1));

		fixture.InteractionState.BeginFrame();
		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.None);
		Assert.That(fixture.Service.DeleteFocusedSelection(), Is.False);
		Assert.That(entityHandler.CallCount, Is.EqualTo(1));
		Assert.That(assetHandler.CallCount, Is.EqualTo(1));
	}

	[Test]
	public void DuplicateFocusedSelection_RoutesToEntitiesHandlerOnly()
	{
		var fixture = CreateCommandFixture();
		var entityHandler = new TrackingEntityDeletionHandler();
		var assetHandler = new TrackingAssetDeletionHandler();
		fixture.Service.BindDeletionHandlers(entityHandler, assetHandler);

		fixture.InteractionState.BeginFrame();
		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.Entities);
		Assert.That(fixture.Service.DuplicateFocusedSelection(), Is.True);
		Assert.That(entityHandler.DuplicateCallCount, Is.EqualTo(1));
		Assert.That(assetHandler.CallCount, Is.EqualTo(0));

		fixture.InteractionState.BeginFrame();
		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.Assets);
		Assert.That(fixture.Service.DuplicateFocusedSelection(), Is.False);
		Assert.That(entityHandler.DuplicateCallCount, Is.EqualTo(1));
		Assert.That(assetHandler.CallCount, Is.EqualTo(0));
	}

	[Test]
	public void DeleteFocusedSelection_DuringPlayMode_TargetsRuntimeSceneNotAuthoringScene()
	{
		var fixture = CreateCommandFixture();
		var runtimeScene = new EditorScene();
		fixture.PlaySession.IsActive.Returns(true);
		fixture.PlaySession.RuntimeScene.Returns(runtimeScene);
		fixture.PlaySession.ActiveScene.Returns(runtimeScene);
		var entityHandler = new TrackingEntityDeletionHandler();
		fixture.Service.BindDeletionHandlers(entityHandler, new TrackingAssetDeletionHandler());

		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.Entities);
		Assert.That(fixture.Service.DeleteFocusedSelection(), Is.True);

		Assert.That(entityHandler.LastDeletedScene, Is.SameAs(runtimeScene));
		Assert.That(entityHandler.LastDeletedScene, Is.Not.SameAs(fixture.SceneWorkspace.CurrentScene));
	}

	[Test]
	public void DuplicateFocusedSelection_DuringPlayMode_TargetsRuntimeSceneNotAuthoringScene()
	{
		var fixture = CreateCommandFixture();
		var runtimeScene = new EditorScene();
		fixture.PlaySession.IsActive.Returns(true);
		fixture.PlaySession.RuntimeScene.Returns(runtimeScene);
		fixture.PlaySession.ActiveScene.Returns(runtimeScene);
		var entityHandler = new TrackingEntityDeletionHandler();
		fixture.Service.BindDeletionHandlers(entityHandler, new TrackingAssetDeletionHandler());

		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.Entities);
		Assert.That(fixture.Service.DuplicateFocusedSelection(), Is.True);

		Assert.That(entityHandler.LastDuplicatedScene, Is.SameAs(runtimeScene));
		Assert.That(entityHandler.LastDuplicatedScene, Is.Not.SameAs(fixture.SceneWorkspace.CurrentScene));
	}

	[Test]
	public void DeleteFocusedSelection_InEditMode_TargetsAuthoringScene()
	{
		var fixture = CreateCommandFixture();
		var entityHandler = new TrackingEntityDeletionHandler();
		fixture.Service.BindDeletionHandlers(entityHandler, new TrackingAssetDeletionHandler());

		fixture.InteractionState.SetFocusedWindow(EditorFocusedWindow.Entities);
		Assert.That(fixture.Service.DeleteFocusedSelection(), Is.True);

		Assert.That(entityHandler.LastDeletedScene, Is.SameAs(fixture.SceneWorkspace.CurrentScene));
	}

	[Test]
	public void InteractionState_BeginFrame_DoesNotClearTrackedDeleteTarget()
	{
		var state = new EditorInteractionState();
		state.SetFocusedWindow(EditorFocusedWindow.Entities);

		state.BeginFrame();

		Assert.That(state.FocusedWindow, Is.EqualTo(EditorFocusedWindow.Entities));
	}

	[Test]
	public void SaveAndRefresh_RespectPreconditions()
	{
		var fixture = CreateCommandFixture();

		Assert.That(fixture.Service.SaveScene(), Is.False);
		Assert.That(fixture.Service.RefreshAssetDatabase(), Is.False);

		fixture.ProjectService.HasOpenProject.Returns(true);
		Assert.That(fixture.Service.SaveScene(), Is.True);
		Assert.That(fixture.Service.RefreshAssetDatabase(), Is.True);
		fixture.SceneWorkspace.Received(1).SaveCurrentScene();
		fixture.AssetRefreshService.Received(1).RefreshOpenSceneAssets();

		fixture.PlaySession.IsActive.Returns(true);
		Assert.That(fixture.Service.SaveScene(), Is.False);
		Assert.That(fixture.Service.RefreshAssetDatabase(), Is.False);
	}

	[Test]
	public void SaveNewScene_UsesDialogAndPlacesManifestInSceneFolder()
	{
		var fixture = CreateCommandFixture();
		fixture.ProjectService.HasOpenProject.Returns(true);
		fixture.ProjectService.ProjectRootPath.Returns("/project");
		fixture.FileDialogService.SaveFile(Arg.Any<FileDialogOptions>()).Returns("/project/Assets/Scenes/Forest");

		var saved = fixture.Service.SaveScene();

		Assert.That(saved, Is.True);
		Assert.That(fixture.SceneWorkspace.CurrentScene.Name, Is.EqualTo("Forest"));
		Assert.That(fixture.SceneWorkspace.CurrentScene.RelativeAssetPath, Is.EqualTo("Assets/Scenes/Forest/Forest.scene.json"));
		fixture.FileDialogService.Received(1).SaveFile(Arg.Is<FileDialogOptions>(options =>
			options.Title == "Save New Scene" &&
			options.InitialDirectory == Path.Combine("/project", "Assets", "Scenes") &&
			options.DefaultFileName == "Untitled Scene" &&
			options.AllowedExtensions == null));
		fixture.SceneWorkspace.Received(1).SaveCurrentScene();
	}

	[Test]
	public void SaveNewScene_CancelledDialog_DoesNotSave()
	{
		var fixture = CreateCommandFixture();
		fixture.ProjectService.HasOpenProject.Returns(true);
		fixture.ProjectService.ProjectRootPath.Returns("/project");
		fixture.FileDialogService.SaveFile(Arg.Any<FileDialogOptions>()).Returns((string?)null);

		Assert.That(fixture.Service.SaveScene(), Is.False);
		fixture.SceneWorkspace.DidNotReceive().SaveCurrentScene();
	}

	private static SceneAuthoringService CreateSceneAuthoring(
		IEditorInteractionState interactionState,
		IEditorUndoRedoService undoRedoService)
	{
		return new SceneAuthoringService(
			Substitute.For<IEditorSceneSnapshotService>(),
			undoRedoService,
			interactionState,
			Substitute.For<IEditorProjectService>(),
			Substitute.For<IProjectAssetPipelineService>());
	}

	[Test]
	public void EntitiesWindow_DeleteSelectedEntity_RemovesEntityAndMarksSceneDirty()
	{
		var interactionState = new EditorInteractionState();
			var window = new EntitiesWindow(
				Substitute.For<IIconManager>(),
				interactionState,
				CreateSceneAuthoring(interactionState, Substitute.For<IEditorUndoRedoService>()),
				Substitute.For<IPrefabAssetCreator>(),
				Substitute.For<IAssetSelectionService>(),
				Substitute.For<IEditorNotificationService>());
		var scene = new EditorScene();
		var entity = scene.World.CreateEntity("Entity");
		EditorGui.SelectEntity(entity, scene.World, requestFocus: false);

		var deleted = window.DeleteSelectedEntity(scene);

		Assert.That(deleted, Is.True);
		Assert.That(scene.World.IsAlive(entity), Is.False);
		Assert.That(EditorGui.HasSelectedEntity, Is.False);
		Assert.That(interactionState.IsSceneDirty, Is.True);
	}

	[Test]
	public void EntitiesWindow_DeleteSelectedEntity_InRuntimeScene_LeavesAuthoringSceneCleanAndUnrecorded()
	{
		var interactionState = new EditorInteractionState();
		var undoRedoService = Substitute.For<IEditorUndoRedoService>();
		var window = new EntitiesWindow(
			Substitute.For<IIconManager>(),
			interactionState,
			CreateSceneAuthoring(interactionState, undoRedoService),
			Substitute.For<IPrefabAssetCreator>(),
			Substitute.For<IAssetSelectionService>(),
			Substitute.For<IEditorNotificationService>());
		var runtimeScene = new EditorScene { World = new World(WorldTag.Game) };
		var entity = runtimeScene.World.CreateEntity("Entity");
		EditorGui.SelectEntity(entity, runtimeScene.World, requestFocus: false);

		var deleted = window.DeleteSelectedEntity(runtimeScene);

		Assert.That(deleted, Is.True);
		Assert.That(runtimeScene.World.IsAlive(entity), Is.False);
		Assert.That(interactionState.IsSceneDirty, Is.False);
	}

	[Test]
	public void AssetsWindow_RequestDeleteSelectedItem_TargetsSelectedAssetSource()
	{
		var projectService = new AssetLookupProjectService();
		var selectionService = new AssetSelectionService();
		var selectedAssetId = Guid.NewGuid();
		var asset = new AssetDatabaseEntry
		{
			Id = selectedAssetId,
			RelativeSourcePath = "Assets/Materials/Test.mat.json"
		};
		projectService.Register(asset);
		selectionService.Select(selectedAssetId);

		var window = new AssetsWindow(
			projectService,
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			selectionService,
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			Substitute.For<IFileManagerService>(),
			Substitute.For<ISceneAuthoringService>());

		var requested = window.RequestDeleteSelectedItem();

		Assert.That(requested, Is.True);
		Assert.That(window.PendingDeleteKindForTesting, Is.EqualTo("Source"));
		Assert.That(window.PendingDeleteRelativePathForTesting, Is.EqualTo("Assets/Materials/Test.mat.json"));
	}

	[Test]
	public void AssetsWindow_RequestDeleteSelectedItem_FallsBackToSelectedFolder()
	{
		var window = new AssetsWindow(
			Substitute.For<IEditorProjectService>(),
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			new AssetSelectionService(),
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			Substitute.For<IFileManagerService>(),
			Substitute.For<ISceneAuthoringService>());
		window.SetSelectedFolderForTesting("Assets/Data");

		var requested = window.RequestDeleteSelectedItem();

		Assert.That(requested, Is.True);
		Assert.That(window.PendingDeleteKindForTesting, Is.EqualTo("Folder"));
		Assert.That(window.PendingDeleteRelativePathForTesting, Is.EqualTo("Assets/Data"));
	}

	[Test]
	public void AssetsWindow_RequestRenameSelectedItem_TargetsSelectedAssetBeforeFolder()
	{
		var projectService = new AssetLookupProjectService();
		var selectionService = new AssetSelectionService();
		var selectedAssetId = Guid.NewGuid();
		var asset = new AssetDatabaseEntry
		{
			Id = selectedAssetId,
			RelativeSourcePath = "Assets/Materials/Test.mat.json"
		};
		projectService.Register(asset);
		selectionService.Select(selectedAssetId);

		var window = new AssetsWindow(
			projectService,
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			selectionService,
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			Substitute.For<IFileManagerService>(),
			Substitute.For<ISceneAuthoringService>());
		window.SetSelectedFolderForTesting("Assets/Data");

		var requested = window.RequestRenameSelectedItem();

		Assert.That(requested, Is.True);
		Assert.That(window.PendingRenameKindForTesting, Is.EqualTo("Source"));
		Assert.That(window.PendingRenameRelativePathForTesting, Is.EqualTo("Assets/Materials/Test.mat.json"));
	}

	[Test]
	public void AssetsWindow_RequestRenameSelectedItem_FallsBackToSelectedFolder()
	{
		var window = new AssetsWindow(
			Substitute.For<IEditorProjectService>(),
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			new AssetSelectionService(),
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			Substitute.For<IFileManagerService>(),
			Substitute.For<ISceneAuthoringService>());
		window.SetSelectedFolderForTesting("Assets/Data");

		var requested = window.RequestRenameSelectedItem();

		Assert.That(requested, Is.True);
		Assert.That(window.PendingRenameKindForTesting, Is.EqualTo("Folder"));
		Assert.That(window.PendingRenameRelativePathForTesting, Is.EqualTo("Assets/Data"));
	}

	[Test]
	public void RequestLoadScene_WithStaleGameplay_BuildsAndAppliesItBeforeReadingTheScene()
	{
		var gameplayAssemblyHost = Substitute.For<IGameplayAssemblyHost>();
		gameplayAssemblyHost.CheckSourceStale().Returns(true);
		gameplayAssemblyHost.BuildAndQueueReload().Returns(true);
		gameplayAssemblyHost.HasPendingBuildResult.Returns(true);
		var fixture = CreateCommandFixture(gameplayAssemblyHost);
		var sceneId = Guid.NewGuid();

		fixture.Service.RequestLoadScene(sceneId);
		fixture.Service.ProcessDeferredSceneLoad();

		gameplayAssemblyHost.Received(1).BuildAndQueueReload();
		fixture.SceneWorkspace.DidNotReceive().LoadSceneAsset(Arg.Any<Guid>());
		Assert.That(fixture.Service.LoadingSceneAssetId, Is.EqualTo(sceneId));

		// The editor applied the rebuilt assembly.
		gameplayAssemblyHost.HasPendingBuildResult.Returns(false);
		fixture.Service.ProcessDeferredSceneLoad();

		fixture.SceneWorkspace.Received(1).LoadSceneAsset(sceneId);
		fixture.SceneWorkspace.Received(1).ReplaceCurrentScene(Arg.Any<EditorScene>());
		Assert.That(fixture.Service.LoadingSceneAssetId, Is.Null);
	}

	[Test]
	public void RequestLoadScene_WithFreshGameplay_LoadsWithoutBuilding()
	{
		var gameplayAssemblyHost = Substitute.For<IGameplayAssemblyHost>();
		gameplayAssemblyHost.CheckSourceStale().Returns(false);
		var fixture = CreateCommandFixture(gameplayAssemblyHost);
		var sceneId = Guid.NewGuid();

		fixture.Service.RequestLoadScene(sceneId);

		gameplayAssemblyHost.DidNotReceive().BuildAndQueueReload();
		fixture.SceneWorkspace.Received(1).LoadSceneAsset(sceneId);
	}

	[Test]
	public void RequestLoadScene_AfterAFailedBuildOfTheSameSource_LoadsAndWarnsWithoutRebuilding()
	{
		var gameplayAssemblyHost = Substitute.For<IGameplayAssemblyHost>();
		gameplayAssemblyHost.CheckSourceStale().Returns(true);
		gameplayAssemblyHost.LastBuildFailedForCurrentSource.Returns(true);
		var fixture = CreateCommandFixture(gameplayAssemblyHost);
		var sceneId = Guid.NewGuid();

		fixture.Service.RequestLoadScene(sceneId);

		gameplayAssemblyHost.DidNotReceive().BuildAndQueueReload();
		fixture.SceneWorkspace.Received(1).LoadSceneAsset(sceneId);
		fixture.NotificationService.Received(1).ReportError(Arg.Is<string>(message => message.Contains("older than the source")));
	}

	[Test]
	public void LoadSceneForAutomation_WithStaleGameplay_CompletesOnlyOnceTheSceneIsLoaded()
	{
		var gameplayAssemblyHost = Substitute.For<IGameplayAssemblyHost>();
		gameplayAssemblyHost.CheckSourceStale().Returns(true);
		gameplayAssemblyHost.BuildAndQueueReload().Returns(true);
		var fixture = CreateCommandFixture(gameplayAssemblyHost);
		var sceneId = Guid.NewGuid();

		var load = fixture.Service.LoadSceneForAutomationAsync(sceneId);

		Assert.That(load.IsCompleted, Is.False);

		fixture.Service.ProcessDeferredSceneLoad();

		Assert.That(load.IsCompletedSuccessfully, Is.True);
		fixture.SceneWorkspace.Received(1).LoadSceneAsset(sceneId);
	}

	private static CommandFixture CreateCommandFixture(IGameplayAssemblyHost? gameplayAssemblyHost = null)
	{
		var sceneWorkspace = Substitute.For<IEditorSceneWorkspace>();
		var authoringScene = new EditorScene();
		sceneWorkspace.CurrentScene.Returns(authoringScene);
		sceneWorkspace.LoadSceneAsset(Arg.Any<Guid>()).Returns(_ => new EditorScene());

		var projectService = Substitute.For<IEditorProjectService>();
		projectService.ProjectRootPath.Returns("/project");
		var assetRefreshService = Substitute.For<IEditorAssetRefreshService>();
		var playSession = Substitute.For<IEditorPlaySession>();
		playSession.IsActive.Returns(false);
		playSession.AuthoringScene.Returns(authoringScene);
		playSession.ActiveScene.Returns(authoringScene);
		var operationService = Substitute.For<IEditorOperationService>();
		var fileDialogService = Substitute.For<IFileDialogService>();
		fileDialogService.SaveFile(Arg.Any<FileDialogOptions>()).Returns("/project/Assets/Scenes/Untitled Scene");
		operationService.TryStart(
			Arg.Any<string>(),
			Arg.Any<Action<IProgress<string>>>(),
			Arg.Any<Action?>(),
			Arg.Any<Action<Exception>?>())
			.Returns(callInfo =>
			{
				callInfo.Arg<Action<IProgress<string>>>()(new Progress<string>());
				callInfo.Arg<Action?>()?.Invoke();
				return true;
			});

		return new CommandFixture(
			sceneWorkspace,
			projectService,
			assetRefreshService,
			playSession,
			new EditorInteractionState(),
			Substitute.For<IEditorNotificationService>(),
			Substitute.For<IEditorUndoRedoService>(),
			operationService,
			fileDialogService,
			gameplayAssemblyHost);
	}

	private sealed record CommandFixture(
		IEditorSceneWorkspace SceneWorkspace,
		IEditorProjectService ProjectService,
		IEditorAssetRefreshService AssetRefreshService,
		IEditorPlaySession PlaySession,
		EditorInteractionState InteractionState,
		IEditorNotificationService NotificationService,
		IEditorUndoRedoService UndoRedoService,
		IEditorOperationService OperationService,
		IFileDialogService FileDialogService,
		IGameplayAssemblyHost? GameplayAssemblyHost)
	{
		public EditorCommandService Service { get; } = new(
			SceneWorkspace,
			ProjectService,
			AssetRefreshService,
			PlaySession,
			InteractionState,
			NotificationService,
			UndoRedoService,
			Substitute.For<IShaderProvider>(),
			Substitute.For<IRenderer>(),
			OperationService,
			FileDialogService,
			new InputSystem(),
			gameplayAssemblyHost: GameplayAssemblyHost);
	}

	private struct SelectionTestLight : IEntityComponent;
	private struct SelectionTestSpinner : IEntityComponent;

	private sealed class TrackingEntityDeletionHandler : IEditorEntityDeletionHandler
	{
		public int CallCount { get; private set; }
		public int DuplicateCallCount { get; private set; }
		public EditorScene? LastDeletedScene { get; private set; }
		public EditorScene? LastDuplicatedScene { get; private set; }

		public bool DuplicateSelectedEntity(EditorScene scene)
		{
			DuplicateCallCount++;
			LastDuplicatedScene = scene;
			return true;
		}

		public bool DeleteSelectedEntity(EditorScene scene)
		{
			CallCount++;
			LastDeletedScene = scene;
			return true;
		}
	}

	private sealed class TrackingAssetDeletionHandler : IEditorAssetDeletionHandler
	{
		public int CallCount { get; private set; }

		public bool RequestDeleteSelectedItem()
		{
			CallCount++;
			return true;
		}
	}

	private sealed class AssetLookupProjectService : IEditorProjectService
	{
		private readonly Dictionary<Guid, AssetDatabaseEntry> _assets = new();

		public bool HasOpenProject => true;
		public string? ProjectRootPath => string.Empty;
		public string? AssetsPath => string.Empty;
		public string? LibraryPath => string.Empty;
		public string? DatabasePath => string.Empty;
		public string? GameplayProjectRelativePath => string.Empty;
		public string? GameplayProjectPath => string.Empty;
		public AssetDatabase CurrentAssetDatabase { get; } = new();

		public void Register(AssetDatabaseEntry asset)
		{
			_assets[asset.Id] = asset;
		}

		public bool CreateProject(string parentFolder, string projectName, out string errorMessage) => throw new NotSupportedException();
		public bool OpenProject(string projectRoot, out string errorMessage) => throw new NotSupportedException();
		public void CloseProject() => throw new NotSupportedException();
		public AssetDatabaseRefreshResult ReloadAssetDatabase() => throw new NotSupportedException();
		public void ReloadAssetDatabaseFromIndex() => throw new NotSupportedException();
		public AssetSourceImportStatus RefreshAssetSource(string relativeSourcePath) => throw new NotSupportedException();
		public void SaveAssetDatabase(AssetDatabase database) => throw new NotSupportedException();
		public AssetDatabase CloneCurrentAssetDatabase() => throw new NotSupportedException();

		public bool TryGetAsset(Guid assetId, out AssetDatabaseEntry asset)
		{
			if (_assets.TryGetValue(assetId, out var storedAsset))
			{
				asset = storedAsset;
				return true;
			}

			asset = null!;
			return false;
		}

		public string GetAbsolutePath(string relativePath) => throw new NotSupportedException();
		public void DeleteAssetSource(string relativeSourcePath) => throw new NotSupportedException();
		public void DeleteFolder(string relativeFolderPath) => throw new NotSupportedException();
		public string RenameAssetSource(string relativeSourcePath, string newName) => throw new NotSupportedException();
		public string RenameFolder(string relativeFolderPath, string newName) => throw new NotSupportedException();
		public string MoveAssetSourceToFolder(string relativeSourcePath, string targetFolderPath) => throw new NotSupportedException();
		public string MoveFolderToFolder(string relativeFolderPath, string targetFolderPath) => throw new NotSupportedException();
		public string CreateFolder(string parentFolderPath, string folderName) => throw new NotSupportedException();
	}
}
