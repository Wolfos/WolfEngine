using System.Text.Json;
using WolfEngine.Editor.UI;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class EditorWorkspaceServiceTests
{
	[Test]
	public void MissingSettingsSeedSceneAndAssets()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);

		Assert.That(service.Workspaces.Select(workspace => workspace.Name), Is.EqualTo(new[] { "Scene", "Assets", "Animation Graph", "Animate" }));
		Assert.That(service.ActiveWorkspace.Name, Is.EqualTo("Scene"));
		Assert.That(service.Workspaces[0].OpenWindows, Does.Contain(EditorWindowIds.Scene));
		Assert.That(service.Workspaces[1].OpenWindows, Does.Contain(EditorWindowIds.Assets));
		Assert.That(service.Workspaces[2].OpenWindows, Is.EquivalentTo(new[] { EditorWindowIds.Animation }));
		Assert.That(service.Workspaces[3].OpenWindows, Is.EquivalentTo(EditorWindowIds.AnimationClipEditor));
	}

	[Test]
	public void CreateRenameAndReorderKeepStableIdentity()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);
		Assert.That(service.TryCreate("  Lighting  ", EditorDocumentKind.Scene, out var created, out _), Is.True);
		var id = created!.Id;

		Assert.That(service.TryConfigure(id, "World Building", EditorDocumentKind.Scene, out _), Is.True);
		Assert.That(service.Move(id, 0), Is.True);

		Assert.That(service.Workspaces[0].Id, Is.EqualTo(id));
		Assert.That(service.Workspaces[0].Name, Is.EqualTo("World Building"));
		Assert.That(service.ActiveWorkspace.Id, Is.EqualTo(id));
	}

	[TestCase("")]
	[TestCase("   ")]
	[TestCase("scene")]
	public void InvalidOrDuplicateNamesAreRejected(string name)
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);

		Assert.That(service.TryCreate(name, EditorDocumentKind.Scene, out _, out var error), Is.False);
		Assert.That(error, Is.Not.Empty);
	}

	[Test]
	public void SeededWorkspacesOwnTheirEditorsDocument()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);

		Assert.That(
			service.Workspaces.Select(workspace => workspace.OwnedDocument),
			Is.EqualTo(new[]
			{
				EditorDocumentKind.Scene,
				EditorDocumentKind.Scene,
				EditorDocumentKind.AnimationGraph,
				EditorDocumentKind.AnimationClip
			}));
	}

	[Test]
	public void WorkspacesSavedWithoutAnOwnedDocumentGetTheirDefault()
	{
		var customId = Guid.NewGuid();
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
			AnimationWorkspaceSeeded = true,
			AnimationGraphWorkspaceRenamed = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = customId,
			Workspaces =
			[
				new EditorWorkspacePreference { Id = EditorWorkspaceService.AnimationWorkspaceId, Name = "Animation Graph" },
				new EditorWorkspacePreference { Id = EditorWorkspaceService.AnimateWorkspaceId, Name = "Animate" },
				new EditorWorkspacePreference { Id = customId, Name = "Lighting" }
			]
		};

		var service = new EditorWorkspaceService(settings);

		Assert.That(
			service.Workspaces.Select(workspace => workspace.OwnedDocument),
			Is.EqualTo(new[]
			{
				EditorDocumentKind.AnimationGraph,
				EditorDocumentKind.AnimationClip,
				EditorDocumentKind.Scene
			}));
	}

	[Test]
	public void ConfiguredOwnedDocumentIsKeptOverDefaultAndPersisted()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);

		Assert.That(
			service.TryConfigure(EditorWorkspaceService.AnimateWorkspaceId, "Animate", EditorDocumentKind.None, out _),
			Is.True);
		var json = JsonSerializer.Serialize(EditorPreferences.GetWorkspaceSettings());
		var restored = new EditorWorkspaceService(JsonSerializer.Deserialize<EditorWorkspacePreferences>(json));

		var animate = restored.Workspaces.Single(workspace => workspace.Id == EditorWorkspaceService.AnimateWorkspaceId);
		Assert.That(animate.OwnedDocument, Is.EqualTo(EditorDocumentKind.None));
	}

	[Test]
	public void WindowVisibilityIsIndependentPerWorkspace()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);
		service.CloseWindow(EditorWindowIds.Log);
		service.Activate(EditorWorkspaceService.AssetsWorkspaceId);

		Assert.That(service.IsWindowOpen(EditorWindowIds.Log), Is.True);
		service.OpenWindow(EditorWindowIds.Profiler);
		service.Activate(EditorWorkspaceService.SceneWorkspaceId);
		Assert.That(service.IsWindowOpen(EditorWindowIds.Profiler), Is.False);
	}

	[Test]
	public void ActivatePreviousTogglesBetweenTheLastTwoWorkspaces()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);
		Assert.That(service.ActivatePrevious(), Is.False);

		service.Activate(EditorWorkspaceService.AssetsWorkspaceId);
		service.Activate(EditorWorkspaceService.AnimateWorkspaceId);

		Assert.That(service.ActivatePrevious(), Is.True);
		Assert.That(service.ActiveWorkspace.Id, Is.EqualTo(EditorWorkspaceService.AssetsWorkspaceId));

		Assert.That(service.ActivatePrevious(), Is.True);
		Assert.That(service.ActiveWorkspace.Id, Is.EqualTo(EditorWorkspaceService.AnimateWorkspaceId));
	}

	[Test]
	public void DeletingPreviousWorkspaceForgetsIt()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);
		service.TryCreate("Third", EditorDocumentKind.Scene, out var third, out _);
		service.Activate(EditorWorkspaceService.SceneWorkspaceId);

		Assert.That(service.Delete(third!.Id), Is.True);
		Assert.That(service.ActivatePrevious(), Is.False);
		Assert.That(service.ActiveWorkspace.Id, Is.EqualTo(EditorWorkspaceService.SceneWorkspaceId));
	}

	[Test]
	public void DeletingActiveWorkspaceSelectsPrecedingWorkspace()
	{
		var service = new EditorWorkspaceService((EditorWorkspacePreferences?)null);
		service.TryCreate("Third", EditorDocumentKind.Scene, out var third, out _);

		Assert.That(service.Delete(third!.Id), Is.True);
		Assert.That(service.ActiveWorkspace.Name, Is.EqualTo("Animate"));
	}

	[Test]
	public void LastWorkspaceCannotBeDeleted()
	{
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
            AnimationWorkspaceSeeded = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = Guid.Parse("118ed69b-4212-4cbf-a7bb-415ed4c9dd31"),
			Workspaces =
			[
				new EditorWorkspacePreference
				{
					Id = Guid.Parse("118ed69b-4212-4cbf-a7bb-415ed4c9dd31"),
					Name = "Only"
				}
			]
		};
		var service = new EditorWorkspaceService(settings);

		Assert.That(service.Delete(service.ActiveWorkspace.Id), Is.False);
		Assert.That(service.Workspaces, Has.Count.EqualTo(1));
	}

	[Test]
	public void RestoreDropsInvalidRecordsAndUnknownWindows()
	{
		var id = Guid.NewGuid();
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
            AnimationWorkspaceSeeded = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = id,
			Workspaces =
			[
				new EditorWorkspacePreference { Id = Guid.Empty, Name = "Broken" },
				new EditorWorkspacePreference { Id = id, Name = "Valid", OpenWindowIds = [EditorWindowIds.Scene, "old-window"] }
			]
		};

		var service = new EditorWorkspaceService(settings);

		Assert.That(service.Workspaces, Has.Count.EqualTo(1));
		Assert.That(service.ActiveWorkspace.OpenWindows, Is.EquivalentTo(new[] { EditorWindowIds.Scene }));
	}

	[Test]
	public void PreferencesDtoRoundTripsWorkspaceIdentityVisibilityAndLayout()
	{
		var id = Guid.NewGuid();
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
            AnimationWorkspaceSeeded = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = id,
			ImGuiSettings = "[Docking][Data]",
			Workspaces = [new EditorWorkspacePreference { Id = id, Name = "Lighting", OpenWindowIds = [EditorWindowIds.Scene] }]
		};

		var restored = JsonSerializer.Deserialize<EditorWorkspacePreferences>(JsonSerializer.Serialize(settings));

		Assert.That(restored, Is.Not.Null);
		Assert.That(restored!.ActiveWorkspaceId, Is.EqualTo(id));
		Assert.That(restored.ImGuiSettings, Is.EqualTo("[Docking][Data]"));
		Assert.That(restored.Workspaces.Single().OpenWindowIds, Is.EqualTo(new[] { EditorWindowIds.Scene }));
	}

	[Test]
	public void ExistingSettingsGainTheAnimateWorkspaceOnce()
	{
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
			AnimationWorkspaceSeeded = true,
			ActiveWorkspaceId = EditorWorkspaceService.SceneWorkspaceId,
			Workspaces =
			[
				new EditorWorkspacePreference { Id = EditorWorkspaceService.SceneWorkspaceId, Name = "Scene" }
			]
		};

		var service = new EditorWorkspaceService(settings);

		var animate = service.Workspaces.Single(workspace => workspace.Id == EditorWorkspaceService.AnimateWorkspaceId);
		Assert.That(animate.Name, Is.EqualTo("Animate"));
		Assert.That(animate.OpenWindows, Is.EquivalentTo(EditorWindowIds.AnimationClipEditor));
		Assert.That(service.ActiveWorkspace.Id, Is.EqualTo(EditorWorkspaceService.SceneWorkspaceId));

		service.Delete(EditorWorkspaceService.AnimateWorkspaceId);
		var restored = new EditorWorkspaceService(EditorPreferences.GetWorkspaceSettings());

		Assert.That(restored.Workspaces.Any(workspace => workspace.Id == EditorWorkspaceService.AnimateWorkspaceId), Is.False);
	}

	[Test]
	public void LegacyAnimationWorkspaceIsRenamedToAnimationGraph()
	{
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
			AnimationWorkspaceSeeded = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = EditorWorkspaceService.AnimationWorkspaceId,
			Workspaces =
			[
				new EditorWorkspacePreference
				{
					Id = EditorWorkspaceService.AnimationWorkspaceId,
					Name = "Animation",
					OpenWindowIds = [EditorWindowIds.Animation]
				}
			]
		};

		var service = new EditorWorkspaceService(settings);

		Assert.That(service.ActiveWorkspace.Name, Is.EqualTo("Animation Graph"));
	}

	[Test]
	public void CustomGraphWorkspaceNameIsKept()
	{
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
			AnimationWorkspaceSeeded = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = EditorWorkspaceService.AnimationWorkspaceId,
			Workspaces =
			[
				new EditorWorkspacePreference
				{
					Id = EditorWorkspaceService.AnimationWorkspaceId,
					Name = "State Machines",
					OpenWindowIds = [EditorWindowIds.Animation]
				}
			]
		};

		var service = new EditorWorkspaceService(settings);

		Assert.That(service.ActiveWorkspace.Name, Is.EqualTo("State Machines"));
	}

	[Test]
	public void RenamedGraphWorkspaceIsNotRenamedAgain()
	{
		var settings = new EditorWorkspacePreferences
		{
			Version = 1,
			AnimationWorkspaceSeeded = true,
			AnimationGraphWorkspaceRenamed = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = EditorWorkspaceService.AnimationWorkspaceId,
			Workspaces =
			[
				new EditorWorkspacePreference
				{
					Id = EditorWorkspaceService.AnimationWorkspaceId,
					Name = "Animation",
					OpenWindowIds = [EditorWindowIds.Animation]
				}
			]
		};

		var service = new EditorWorkspaceService(settings);

		Assert.That(service.ActiveWorkspace.Name, Is.EqualTo("Animation"));
	}
	[Test]
	public void ConsoleOpensNextToTheLogInNewAndOlderLayoutsOnce()
	{
		var fresh = new EditorWorkspaceService((EditorWorkspacePreferences?)null);

		Assert.That(fresh.Workspaces[0].OpenWindows, Does.Contain(EditorWindowIds.Console));
		Assert.That(fresh.Workspaces[1].OpenWindows, Does.Contain(EditorWindowIds.Console));

		var withLogId = Guid.Parse("0c7e2a4b-9f51-4a8e-8d0b-3a6f1e2c5d71");
		var withoutLogId = Guid.Parse("5b1d9e3c-7a24-4f6b-9c8e-2d4a6b8f0e13");
		var olderLayout = new EditorWorkspacePreferences
		{
			Version = 1,
			AnimationWorkspaceSeeded = true,
			AnimationGraphWorkspaceRenamed = true,
			AnimateWorkspaceSeeded = true,
			ActiveWorkspaceId = withLogId,
			Workspaces =
			[
				new EditorWorkspacePreference { Id = withLogId, Name = "Scene", OpenWindowIds = [EditorWindowIds.Scene, EditorWindowIds.Log] },
				new EditorWorkspacePreference { Id = withoutLogId, Name = "Lighting", OpenWindowIds = [EditorWindowIds.Scene] }
			]
		};

		var upgraded = new EditorWorkspaceService(olderLayout);

		Assert.That(upgraded.Workspaces.Single(workspace => workspace.Id == withLogId).OpenWindows, Does.Contain(EditorWindowIds.Console));
		Assert.That(upgraded.Workspaces.Single(workspace => workspace.Id == withoutLogId).OpenWindows, Does.Not.Contain(EditorWindowIds.Console));

		olderLayout.ConsoleWindowSeeded = true;
		var closedByUser = new EditorWorkspaceService(olderLayout);

		Assert.That(
			closedByUser.Workspaces.Single(workspace => workspace.Id == withLogId).OpenWindows,
			Does.Not.Contain(EditorWindowIds.Console),
			"once seeded, a closed Console stays closed");
	}
}
