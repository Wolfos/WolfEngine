using System.Numerics;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Importing;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Passes;
using WolfEngine.Utility;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class AssetsWindowTests
{
	[Test]
	public void BrowserModelCache_ReusesModel_WhenAssetsRootAndRevisionAreUnchanged()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		var buildCount = 0;
		var cache = new AssetsWindowBrowserModelCache((assets, rootPath) =>
		{
			buildCount++;
			return AssetsWindowBrowserModelBuilder.Build(assets, rootPath);
		});

		var firstModel = cache.GetOrBuild([], assetsRoot.AssetsPath, assetDatabaseRevision: 4);
		var secondModel = cache.GetOrBuild([], Path.Combine(assetsRoot.AssetsPath, "."), assetDatabaseRevision: 4);

		Assert.That(secondModel, Is.SameAs(firstModel));
		Assert.That(buildCount, Is.EqualTo(1));
	}

	[Test]
	public void BrowserModelCache_RebuildsWhenAssetDatabaseRevisionChanges()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		var cache = new AssetsWindowBrowserModelCache();
		var assets = new List<AssetDatabaseEntry>();
		var firstModel = cache.GetOrBuild(assets, assetsRoot.AssetsPath, assetDatabaseRevision: 1);
		assets.Add(CreateAssetEntry(Guid.NewGuid(), "stone", "Assets/Materials/Stone.mat.json"));

		var secondModel = cache.GetOrBuild(assets, assetsRoot.AssetsPath, assetDatabaseRevision: 2);

		Assert.That(secondModel, Is.Not.SameAs(firstModel));
		Assert.That(secondModel.FoldersByPath["Assets/Materials"].Sources, Has.Count.EqualTo(1));
	}

	[Test]
	public void BrowserModelCache_RebuildsWhenAssetsRootChanges()
	{
		using var firstAssetsRoot = new TemporaryAssetsRoot();
		using var secondAssetsRoot = new TemporaryAssetsRoot();
		var buildCount = 0;
		var cache = new AssetsWindowBrowserModelCache((assets, rootPath) =>
		{
			buildCount++;
			return AssetsWindowBrowserModelBuilder.Build(assets, rootPath);
		});

		var firstModel = cache.GetOrBuild([], firstAssetsRoot.AssetsPath, assetDatabaseRevision: 1);
		var secondModel = cache.GetOrBuild([], secondAssetsRoot.AssetsPath, assetDatabaseRevision: 1);

		Assert.That(secondModel, Is.Not.SameAs(firstModel));
		Assert.That(buildCount, Is.EqualTo(2));
	}

	[Test]
	public void BrowserModelCache_InvalidateRebuildsAndIncludesNewEmptyFolder()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		var cache = new AssetsWindowBrowserModelCache();
		var firstModel = cache.GetOrBuild([], assetsRoot.AssetsPath, assetDatabaseRevision: 1);
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "New Empty Folder"));

		var staleModel = cache.GetOrBuild([], assetsRoot.AssetsPath, assetDatabaseRevision: 1);
		cache.Invalidate();
		var rebuiltModel = cache.GetOrBuild([], assetsRoot.AssetsPath, assetDatabaseRevision: 1);

		Assert.That(staleModel, Is.SameAs(firstModel));
		Assert.That(rebuiltModel, Is.Not.SameAs(firstModel));
		Assert.That(rebuiltModel.FoldersByPath.ContainsKey("Assets/New Empty Folder"), Is.True);
	}

	[Test]
	public void BrowserModelBuild_IncludesEmptyFolders_AndGroupsSubAssetsUnderSource()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Audio"));
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Empty"));

		var sourceId = Guid.NewGuid();
		var primaryAssetId = Guid.NewGuid();
		var subAssetId = Guid.NewGuid();
		var database = new AssetDatabase
		{
			Assets =
			[
				new AssetDatabaseEntry
				{
					Id = primaryAssetId,
					SourceId = sourceId,
					Type = AssetType.Model3D,
					Name = "Birds",
					NodeKey = "main",
					RelativeSourcePath = "Assets/Audio/birds.glb",
					RelativeAssetPath = "Assets/Audio/birds.glb"
				},
				new AssetDatabaseEntry
				{
					Id = subAssetId,
					SourceId = sourceId,
					Type = AssetType.Material,
					Name = "BirdMaterial",
					NodeKey = "bird-material",
					IsGenerated = true,
					RelativeSourcePath = "Assets/Audio/birds.glb",
					RelativeAssetPath = "Assets/Materials/bird.mat.json"
				}
			]
		};

		var browserModel = AssetsWindowBrowserModelBuilder.Build(database.Assets, assetsRoot.AssetsPath);

		Assert.That(browserModel.FoldersByPath.ContainsKey("Assets/Empty"), Is.True);
		Assert.That(browserModel.FoldersByPath.ContainsKey("Assets/Audio"), Is.True);

		var audioFolder = browserModel.FoldersByPath["Assets/Audio"];
		Assert.That(audioFolder.Sources, Has.Count.EqualTo(1));
		Assert.That(audioFolder.Sources[0].DisplayName, Is.EqualTo("birds.glb"));
		Assert.That(audioFolder.Sources[0].PrimaryAsset.Id, Is.EqualTo(primaryAssetId));
		Assert.That(audioFolder.Sources[0].SubAssets.Select(asset => asset.Id), Is.EqualTo(new[] { subAssetId }));
	}

	[Test]
	public void BrowserModelBuild_HidesSceneCellAssets()
	{
		using var assetsRoot = new TemporaryAssetsRoot();

		var sourceId = Guid.NewGuid();
		var sceneAssetId = Guid.NewGuid();
		var cellAssetId = Guid.NewGuid();
		var database = new AssetDatabase
		{
			Assets =
			[
				new AssetDatabaseEntry
				{
					Id = sceneAssetId,
					SourceId = sourceId,
					Type = AssetType.Scene,
					Name = "Scene",
					NodeKey = "main",
					RelativeSourcePath = "Assets/Scene.scene.json",
					RelativeAssetPath = "Assets/Scene.scene.json"
				},
				new AssetDatabaseEntry
				{
					Id = cellAssetId,
					SourceId = sourceId,
					Type = AssetType.SceneCell,
					Name = "Scene Global Cell",
					NodeKey = EditorSceneAssetFile.GlobalCellNodeKey,
					IsGenerated = true,
					RelativeSourcePath = "Assets/Scene.scene.json",
					RelativeAssetPath = "Assets/global.cell.json"
				}
			]
		};

		var browserModel = AssetsWindowBrowserModelBuilder.Build(database.Assets, assetsRoot.AssetsPath);

		var assetsFolder = browserModel.FoldersByPath["Assets"];
		Assert.That(assetsFolder.Sources, Has.Count.EqualTo(1));
		Assert.That(assetsFolder.Sources[0].PrimaryAsset.Id, Is.EqualTo(sceneAssetId));
		Assert.That(assetsFolder.Sources[0].SubAssets, Is.Empty);
	}

	[Test]
	public void BrowserModelBuild_AddsReadOnlyMountedAssetsUnderSeparateRoot()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		var engineAsset = CreateAssetEntry(Guid.NewGuid(), "Cube", "Assets/Primitives/Cube.obj");
		var projectMount = new DirectoryAssetMount("project", "Project",
			Directory.GetParent(assetsRoot.AssetsPath)!.FullName, false, new AssetDatabase());
		var engineMount = new DirectoryAssetMount("engine", "Engine Content", Path.GetTempPath(), true,
			new AssetDatabase { Assets = [engineAsset] });

		var browserModel = AssetsWindowBrowserModelBuilder.Build(
			new AssetCatalog([projectMount, engineMount]), assetsRoot.AssetsPath);

		var engineFolder = browserModel.FoldersByPath["Engine Content/Primitives"];
		Assert.That(engineFolder.Sources, Has.Count.EqualTo(1));
		Assert.Multiple(() =>
		{
			Assert.That(browserModel.RootFolders.Select(folder => folder.RelativePath),
				Is.EqualTo(new[] { "Assets", "Engine Content" }));
			Assert.That(browserModel.RootFolders[1].Children, Is.EqualTo(new[] { engineFolder }));
			Assert.That(browserModel.FoldersByPath.ContainsKey("Assets/Engine Content"), Is.False);
			Assert.That(engineFolder.Sources[0].FolderPath, Is.EqualTo("Engine Content/Primitives"));
			Assert.That(engineFolder.Sources[0].MountId, Is.EqualTo("engine"));
			Assert.That(engineFolder.Sources[0].IsReadOnly, Is.True);
			Assert.That(engineFolder.Sources[0].PrimaryAsset.Id, Is.EqualTo(engineAsset.Id));
			Assert.That(AssetsWindowBrowserModelBuilder.NormalizeSelectedFolderPath(browserModel, "Engine Content/Primitives/Missing"),
				Is.EqualTo("Engine Content/Primitives"));
			Assert.That(AssetsWindowBrowserModelBuilder.NormalizeSelectedFolderPath(browserModel, "Unknown Root/Folder"),
				Is.EqualTo("Assets"));
		});
	}

	[Test]
	public void BrowserModelBuild_RejectsMountRootNamedAssets()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		var projectMount = new DirectoryAssetMount("project", "Project",
			Directory.GetParent(assetsRoot.AssetsPath)!.FullName, false, new AssetDatabase());
		var conflictingMount = new DirectoryAssetMount("engine", "Assets", Path.GetTempPath(), true, new AssetDatabase());

		Assert.Throws<InvalidOperationException>(() => AssetsWindowBrowserModelBuilder.Build(
			new AssetCatalog([projectMount, conflictingMount]), assetsRoot.AssetsPath));
	}

	[Test]
	public void SelectionState_ValidateAfterProjectMutation_KeepsMountedFolderSelection()
	{
		var projectService = Substitute.For<IEditorProjectService>();
		projectService.HasOpenProject.Returns(true);
		projectService.CurrentAssetCatalog.Returns(new AssetCatalog([]));
		var selection = new AssetsWindowSelectionState();
		selection.SetSelectedFolderPath("Engine Content/Materials");

		selection.ValidateAfterProjectMutation(projectService, new AssetSelectionService());

		Assert.That(selection.SelectedFolderPath, Is.EqualTo("Engine Content/Materials"));
		projectService.DidNotReceive().GetAbsolutePath(Arg.Any<string>());
	}

	[Test]
	public void ToggleExpandedSource_SwitchesBetweenSources_AndCollapsesRepeatedClick()
	{
		var firstSourceId = Guid.NewGuid();
		var secondSourceId = Guid.NewGuid();

		var expandedSourceId = AssetsWindowBrowserModelBuilder.ToggleExpandedSource(null, firstSourceId);
		Assert.That(expandedSourceId, Is.EqualTo(firstSourceId));

		expandedSourceId = AssetsWindowBrowserModelBuilder.ToggleExpandedSource(expandedSourceId, secondSourceId);
		Assert.That(expandedSourceId, Is.EqualTo(secondSourceId));

		expandedSourceId = AssetsWindowBrowserModelBuilder.ToggleExpandedSource(expandedSourceId, secondSourceId);
		Assert.That(expandedSourceId, Is.Null);
	}

	[Test]
	public void SelectionState_UpdateSelectedFolderAfterRelocation_UpdatesSelectedDescendant()
	{
		var selection = new AssetsWindowSelectionState();
		selection.SetSelectedFolderPath("Assets/Old/Nested");

		selection.UpdateSelectedFolderAfterRelocation("Assets/Old", "Assets/New/Old");

		Assert.That(selection.SelectedFolderPath, Is.EqualTo("Assets/New/Old/Nested"));
		Assert.That(selection.FolderTreeRevealPath, Is.EqualTo("Assets/New/Old/Nested"));
	}

	[Test]
	public void SelectionState_ValidateAfterProjectMutation_FallsBackToNearestExistingFolder()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Existing"));
		var projectService = Substitute.For<IEditorProjectService>();
		projectService.HasOpenProject.Returns(true);
		projectService.CurrentAssetDatabase.Returns(new AssetDatabase());
		projectService.GetAbsolutePath(Arg.Any<string>())
			.Returns(call =>
			{
				var relativePath = (string)call[0];
				return Path.Combine(
					Directory.GetParent(assetsRoot.AssetsPath)!.FullName,
					relativePath.Replace('/', Path.DirectorySeparatorChar));
			});
		var assetSelectionService = new AssetSelectionService();
		assetSelectionService.Select(Guid.NewGuid());
		var selection = new AssetsWindowSelectionState();
		selection.SetSelectedFolderPath("Assets/Existing/Missing/Nested");

		selection.ValidateAfterProjectMutation(projectService, assetSelectionService);

		Assert.That(selection.SelectedFolderPath, Is.EqualTo("Assets/Existing"));
		Assert.That(assetSelectionService.SelectedAssetId, Is.Null);
	}

	[Test]
	public void GetFolderContents_BlankSearch_ReturnsDirectFolderContents()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Materials"));
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Textures"));
		var database = new AssetDatabase
		{
			Assets =
			[
				CreateAsset("Assets/root.mat.json", "RootMaterial", AssetType.Material),
				CreateAsset("Assets/Materials/nested.mat.json", "NestedMaterial", AssetType.Material)
			]
		};
		var browserModel = AssetsWindowBrowserModelBuilder.Build(database.Assets, assetsRoot.AssetsPath);
		var assetsFolder = browserModel.FoldersByPath["Assets"];

		var contents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "   ");

		Assert.That(contents.IsSearchActive, Is.False);
		Assert.That(contents.Folders, Is.SameAs(assetsFolder.Children));
		Assert.That(contents.Sources, Is.SameAs(assetsFolder.Sources));
		Assert.That(contents.Folders.Select(folder => folder.RelativePath), Is.EquivalentTo(new[] { "Assets/Materials", "Assets/Textures" }));
		Assert.That(contents.Sources.Select(source => source.PrimaryAsset.Name), Is.EqualTo(new[] { "RootMaterial" }));
	}

	[Test]
	public void GetFolderContents_SearchActive_IncludesMatchesFromSelectedSubtree()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Materials", "Stone"));
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Textures"));
		var database = new AssetDatabase
		{
			Assets =
			[
				CreateAsset("Assets/Materials/Stone/granite.mat.json", "GraniteMaterial", AssetType.Material),
				CreateAsset("Assets/Textures/granite_albedo.png", "GraniteAlbedo", AssetType.Texture2D),
				CreateAsset("Assets/root.mat.json", "RootMaterial", AssetType.Material)
			]
		};
		var browserModel = AssetsWindowBrowserModelBuilder.Build(database.Assets, assetsRoot.AssetsPath);
		var materialsFolder = browserModel.FoldersByPath["Assets/Materials"];

		var contents = AssetsWindowBrowserModelBuilder.GetFolderContents(materialsFolder, "granite");

		Assert.That(contents.IsSearchActive, Is.True);
		Assert.That(contents.Sources.Select(source => source.PrimaryAsset.Name), Is.EqualTo(new[] { "GraniteMaterial" }));
	}

	[Test]
	public void GetFolderContents_SearchActive_TrimsWhitespaceAndIgnoresCase()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		var database = new AssetDatabase
		{
			Assets =
			[
				CreateAsset("Assets/roughStone.mat.json", "RoughStone", AssetType.Material)
			]
		};
		var browserModel = AssetsWindowBrowserModelBuilder.Build(database.Assets, assetsRoot.AssetsPath);
		var assetsFolder = browserModel.FoldersByPath["Assets"];

		var contents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "  roughstone  ");

		Assert.That(contents.IsSearchActive, Is.True);
		Assert.That(contents.Sources.Select(source => source.PrimaryAsset.Name), Is.EqualTo(new[] { "RoughStone" }));
	}

	[Test]
	public void GetFolderContents_SearchActive_MatchesFolderDisplayNameAndSourceNames()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "Environment"));
		var database = new AssetDatabase
		{
			Assets =
			[
				CreateAsset("Assets/Environment/oak.prefab.json", "OakPrefab", AssetType.Prefab),
				CreateAsset("Assets/stone.mat.json", "StoneMaterial", AssetType.Material)
			]
		};
		var browserModel = AssetsWindowBrowserModelBuilder.Build(database.Assets, assetsRoot.AssetsPath);
		var assetsFolder = browserModel.FoldersByPath["Assets"];

		var folderContents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "environment");
		var sourceDisplayNameContents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "oak.prefab");
		var primaryNameContents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "StoneMaterial");

		Assert.That(folderContents.Folders.Select(folder => folder.RelativePath), Is.EqualTo(new[] { "Assets/Environment" }));
		Assert.That(sourceDisplayNameContents.Sources.Select(source => source.DisplayName), Is.EqualTo(new[] { "oak.prefab.json" }));
		Assert.That(primaryNameContents.Sources.Select(source => source.PrimaryAsset.Name), Is.EqualTo(new[] { "StoneMaterial" }));
	}

	[Test]
	public void GetFolderContents_SearchActive_MatchesSubAssetNamesButNotPathsOrRawTypes()
	{
		using var assetsRoot = new TemporaryAssetsRoot();
		Directory.CreateDirectory(Path.Combine(assetsRoot.AssetsPath, "PathOnly"));
		var sourceId = Guid.NewGuid();
		var database = new AssetDatabase
		{
			Assets =
			[
				CreateAsset("Assets/PathOnly/rock.png", "Rock", AssetType.Texture2D, sourceId),
				new AssetDatabaseEntry
				{
					Id = Guid.NewGuid(),
					SourceId = sourceId,
					Type = AssetType.Material,
					Name = "GeneratedSubAssetOnly",
					NodeKey = "generated-material",
					IsGenerated = true,
					RelativeSourcePath = "Assets/PathOnly/rock.png",
					RelativeAssetPath = "Assets/GeneratedSubAssetOnly.mat.json"
				}
			]
		};
		var browserModel = AssetsWindowBrowserModelBuilder.Build(database.Assets, assetsRoot.AssetsPath);
		var assetsFolder = browserModel.FoldersByPath["Assets"];

		var pathContents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "Assets/PathOnly");
		var typeContents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "Texture2D");
		var subAssetContents = AssetsWindowBrowserModelBuilder.GetFolderContents(assetsFolder, "GeneratedSubAssetOnly");

		Assert.That(pathContents.Folders, Is.Empty);
		Assert.That(pathContents.Sources, Is.Empty);
		Assert.That(typeContents.Folders, Is.Empty);
		Assert.That(typeContents.Sources, Is.Empty);
		Assert.That(subAssetContents.Folders, Is.Empty);
		Assert.That(subAssetContents.Sources, Has.Count.EqualTo(1));
		Assert.That(subAssetContents.Sources[0].SourceId, Is.EqualTo(sourceId));
	}

	[Test]
	public void MaterialCreator_CreatesAssetInsideTargetFolder()
	{
		using var environment = new EditorProjectTestEnvironment();
		var targetFolderPath = "Assets/Materials/UI";

		var result = environment.MaterialCreator.CreateMaterial(targetFolderPath);

		Assert.That(result.Success, Is.True);
		Assert.That(result.AssetId.HasValue, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var asset), Is.True);
		Assert.That(asset.RelativeSourcePath, Is.EqualTo("Assets/Materials/UI/New Material.mat.json"));
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(asset.RelativeSourcePath)), Is.True);
	}

	[Test]
	public void DataAssetCreator_CreatesAssetInsideTargetFolder()
	{
		using var environment = new EditorProjectTestEnvironment();
		var targetFolderPath = "Assets/Data/Gameplay";

		var result = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), targetFolderPath);

		Assert.That(result.Success, Is.True);
		Assert.That(result.AssetId.HasValue, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var asset), Is.True);
		Assert.That(asset.RelativeSourcePath, Is.EqualTo("Assets/Data/Gameplay/New RenderConfig.data.json"));
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(asset.RelativeSourcePath)), Is.True);
	}

	[TestCase(true)]
	[TestCase(false)]
	public void CreateProject_CreatesMissingParentsOrUsesEmptyDirectoryAndOpensOnce(bool emptyDirectory)
	{
		var root = Directory.CreateTempSubdirectory("wolf-create-");
		var parent = Path.Combine(root.FullName, "Nested");
		var path = Path.Combine(parent, "My Game");
		var service = new EditorProjectService(new TrackingProjectAssetPipelineService(), new TestAssetInstanceRegistry());
		try
		{
			if (emptyDirectory) Directory.CreateDirectory(path);
			Assert.That(service.CreateProject(parent, "My Game", out var error), Is.True, error);
			Assert.That(service.ProjectRootPath, Is.EqualTo(path));
			Assert.That(File.Exists(service.GameplayProjectPath), Is.True);
			Assert.That(service.CreateProject(parent, "My Game", out _), Is.False);
		}
		finally
		{
			service.CloseProject();
			root.Delete(true);
		}
	}

	[Test]
	public void CreateProject_CreatesGameplayScaffoldingAndManifest()
	{
		var parentDirectory = Path.Combine(Path.GetTempPath(), "WolfEngineCreateProjectTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(parentDirectory);

		var projectService = new EditorProjectService(new TrackingProjectAssetPipelineService(), new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.CreateProject(parentDirectory, "My Game", out var errorMessage), Is.True, errorMessage);

			var projectRoot = Path.Combine(parentDirectory, "My Game");
			var manifest = EditorProjectManifestFile.Load(projectRoot);
			var gameplayFolderPath = Path.Combine(projectRoot, ProjectGameplayScaffolder.GameplayFolderName);
			var gameplayProjectPath = Path.Combine(projectRoot, "Gameplay", "My Game.Gameplay.csproj");
			var gameplaySourcePath = Path.Combine(gameplayFolderPath, ProjectGameplayScaffolder.GameplaySourceFileName);
			var solutionPath = Path.Combine(projectRoot, ProjectGameplayScaffolder.GetSolutionFileName("My Game"));
			var projectFileContents = File.ReadAllText(gameplayProjectPath);
			var solutionFileContents = File.ReadAllText(solutionPath);

			Assert.That(Directory.Exists(gameplayFolderPath), Is.True);
			Assert.That(File.Exists(gameplayProjectPath), Is.True);
			Assert.That(File.Exists(gameplaySourcePath), Is.True);
			Assert.That(File.Exists(solutionPath), Is.True);
			Assert.That(manifest.GameplayProjectRelativePath, Is.EqualTo("Gameplay/My Game.Gameplay.csproj"));
			Assert.That(projectService.GameplayProjectRelativePath, Is.EqualTo("Gameplay/My Game.Gameplay.csproj"));
			Assert.That(projectService.GameplayProjectPath, Is.EqualTo(gameplayProjectPath));
			Assert.That(projectFileContents, Does.Contain(">../../WolfEngine</WolfEngineRoot>"));
			Assert.That(projectFileContents, Does.Contain("$(WolfEngineRoot)/WolfEngine/WolfEngine.csproj"));
			Assert.That(projectFileContents, Does.Contain("$(WolfEngineRoot)/WolfEngine.ECS/WolfEngine.ECS.csproj"));
			Assert.That(projectFileContents, Does.Contain("$(WolfEngineRoot)/WolfEngine.Physics/WolfEngine.Physics.csproj"));
			Assert.That(solutionFileContents, Does.Contain(@"Gameplay\My Game.Gameplay.csproj"));
			Assert.That(solutionFileContents, Does.Contain(@"..\WolfEngine\WolfEngine\WolfEngine.csproj"));
			Assert.That(solutionFileContents, Does.Contain(@"..\WolfEngine\WolfEngine.ECS\WolfEngine.ECS.csproj"));
			Assert.That(solutionFileContents, Does.Contain(@"..\WolfEngine\WolfEngine.Physics\WolfEngine.Physics.csproj"));
			Assert.That(solutionFileContents, Does.Contain(@"..\WolfEngine\WolfEngine.Editor\WolfEngine.Editor.csproj"));
			foreach (var engineProjectReference in new[]
			{
				@"..\WolfEngine\WolfEngine.ECS.Tests\WolfEngine.ECS.Tests.csproj",
				@"..\WolfEngine\WolfEngine.Editor.Tests\WolfEngine.Editor.Tests.csproj",
				@"..\WolfEngine\WolfEngine.Physics.Tests\WolfEngine.Physics.Tests.csproj",
				@"..\WolfEngine\WolfEngine.Tests\WolfEngine.Tests.csproj",
				@"..\WolfEngine\WolfEngine.Editor.Automation\WolfEngine.Editor.Automation.csproj",
				@"..\WolfEngine\WolfEngine.Runtime\WolfEngine.Runtime.csproj",
				@"..\WolfEngine\WolfEngine.Runtime.Desktop\WolfEngine.Runtime.Desktop.csproj",
				@"..\WolfEngine\WolfEngine.Audio.Tests\WolfEngine.Audio.Tests.csproj",
				@"..\WolfEngine\WolfEngine.Audio\WolfEngine.Audio.csproj"
			})
			{
				Assert.That(solutionFileContents, Does.Contain(engineProjectReference));
			}

			Assert.That(solutionFileContents, Does.Not.Contain("WolfEngine.Build"));

			Assert.That(solutionFileContents, Does.Contain(@"Project(""{2150E333-8FDC-42A3-9474-1A3956D46DE8}"") = ""Engine"", ""Engine"""));
			Assert.That(solutionFileContents, Does.Contain(@"Project(""{2150E333-8FDC-42A3-9474-1A3956D46DE8}"") = ""Tests"", ""Tests"""));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(parentDirectory))
			{
				Directory.Delete(parentDirectory, recursive: true);
			}
		}
	}

	[Test]
	public void DeleteAssetSource_RemovesFileMetaAndDatabaseEntries()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var asset), Is.True);

		var absoluteSourcePath = environment.ProjectService.GetAbsolutePath(asset.RelativeSourcePath);
		var absoluteMetaPath = absoluteSourcePath + ".meta";

		environment.ProjectService.DeleteAssetSource(asset.RelativeSourcePath);

		Assert.That(File.Exists(absoluteSourcePath), Is.False);
		Assert.That(File.Exists(absoluteMetaPath), Is.False);
		Assert.That(environment.ProjectService.CurrentAssetDatabase.Assets.Any(candidate => candidate.SourceId == asset.SourceId), Is.False);
	}

	[Test]
	public void DeleteFolder_RemovesNestedAssetsAndDatabaseEntries()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), "Assets/Data/Nested");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var asset), Is.True);

		environment.ProjectService.DeleteFolder("Assets/Data");

		Assert.That(Directory.Exists(environment.ProjectService.GetAbsolutePath("Assets/Data")), Is.False);
		Assert.That(environment.ProjectService.CurrentAssetDatabase.Assets.Any(candidate => candidate.SourceId == asset.SourceId), Is.False);
	}

	[Test]
	public void DeleteOperations_RejectPathsOutsideAssets()
	{
		using var environment = new EditorProjectTestEnvironment();

		Assert.That(
			() => environment.ProjectService.DeleteAssetSource("../outside.txt"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.DeleteFolder("Library"),
			Throws.TypeOf<InvalidOperationException>());
	}

	[Test]
	public void CreateFolder_CreatesFolderInsideAssets()
	{
		using var environment = new EditorProjectTestEnvironment();

		var folderPath = environment.ProjectService.CreateFolder("Assets", "New Folder");

		Assert.That(folderPath, Is.EqualTo("Assets/New Folder"));
		Assert.That(Directory.Exists(environment.ProjectService.GetAbsolutePath(folderPath)), Is.True);
	}

	[Test]
	public void CreateFolder_RejectsInvalidPathsNamesAndCollisions()
	{
		using var environment = new EditorProjectTestEnvironment();
		environment.ProjectService.CreateFolder("Assets", "Existing");
		var filePath = environment.ProjectService.GetAbsolutePath("Assets/FileCollision");
		File.WriteAllText(filePath, string.Empty);

		Assert.That(
			() => environment.ProjectService.CreateFolder("Library", "Folder"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.CreateFolder("Assets/../Library", "Folder"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.CreateFolder("Assets", "../Bad"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.CreateFolder("Assets", "Existing"),
			Throws.TypeOf<IOException>());
		Assert.That(
			() => environment.ProjectService.CreateFolder("Assets", "FileCollision"),
			Throws.TypeOf<IOException>());
	}

	[Test]
	public void RenameAssetSource_MovesFileMetaAndPreservesIds()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		var originalSourcePath = originalAsset.RelativeSourcePath;
		var originalAbsoluteSourcePath = environment.ProjectService.GetAbsolutePath(originalSourcePath);
		var originalAbsoluteMetaPath = originalAbsoluteSourcePath + ".meta";

		var renamedPath = environment.ProjectService.RenameAssetSource(originalSourcePath, "Renamed");

		Assert.That(renamedPath, Is.EqualTo("Assets/Materials/Renamed.mat.json"));
		Assert.That(File.Exists(originalAbsoluteSourcePath), Is.False);
		Assert.That(File.Exists(originalAbsoluteMetaPath), Is.False);
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(renamedPath)), Is.True);
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(renamedPath) + ".meta"), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(originalAsset.Id, out var renamedAsset), Is.True);
		Assert.That(renamedAsset.SourceId, Is.EqualTo(originalAsset.SourceId));
		Assert.That(renamedAsset.RelativeSourcePath, Is.EqualTo(renamedPath));
		Assert.That(renamedAsset.Name, Is.EqualTo("Renamed.mat"));
	}

	[Test]
	public void RenameAssetSource_PreservesCompoundExtension()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), "Assets/Data");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		var renamedPath = environment.ProjectService.RenameAssetSource(originalAsset.RelativeSourcePath, "Gameplay Config");

		Assert.That(renamedPath, Is.EqualTo("Assets/Data/Gameplay Config.data.json"));
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(renamedPath)), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(originalAsset.Id, out var renamedAsset), Is.True);
		Assert.That(renamedAsset.RelativeSourcePath, Is.EqualTo(renamedPath));
	}

	[TestCase("Walk.anim.json", ".anim.json")]
	[TestCase("Locomotion.animgraph.json", ".animgraph.json")]
	[TestCase("global.cell.json", ".cell.json")]
	[TestCase("FogOfWar.compute.slang", ".compute.slang")]
	[TestCase("Hero.fbx", ".fbx")]
	public void AssetSourceSuffix_KeepsTheWholeImporterExtension(string fileName, string expectedSuffix)
	{
		Assert.That(AssetSourceSuffix.Get(fileName), Is.EqualTo(expectedSuffix));
	}

	[Test]
	public void RenameFolder_MovesNestedAssetsAndPreservesIds()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), "Assets/Data/Nested");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		var renamedFolderPath = environment.ProjectService.RenameFolder("Assets/Data", "Configs");

		Assert.That(renamedFolderPath, Is.EqualTo("Assets/Configs"));
		Assert.That(Directory.Exists(environment.ProjectService.GetAbsolutePath("Assets/Data")), Is.False);
		Assert.That(Directory.Exists(environment.ProjectService.GetAbsolutePath("Assets/Configs")), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(originalAsset.Id, out var renamedAsset), Is.True);
		Assert.That(renamedAsset.SourceId, Is.EqualTo(originalAsset.SourceId));
		Assert.That(renamedAsset.RelativeSourcePath, Is.EqualTo("Assets/Configs/Nested/New RenderConfig.data.json"));
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(renamedAsset.RelativeSourcePath)), Is.True);
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(renamedAsset.RelativeSourcePath) + ".meta"), Is.True);
	}

	[Test]
	public void RenameOperations_RejectInvalidNamesAndCollisions()
	{
		using var environment = new EditorProjectTestEnvironment();
		var first = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		var second = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(first.Success, Is.True);
		Assert.That(second.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(first.AssetId!.Value, out var firstAsset), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(second.AssetId!.Value, out var secondAsset), Is.True);

		Assert.That(
			() => environment.ProjectService.RenameAssetSource(firstAsset.RelativeSourcePath, string.Empty),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.RenameAssetSource(firstAsset.RelativeSourcePath, "../Bad"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.RenameAssetSource(firstAsset.RelativeSourcePath,
				Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(
					Path.GetFileName(secondAsset.RelativeSourcePath)))),
			Throws.TypeOf<IOException>());
		Assert.That(
			() => environment.ProjectService.RenameFolder("Assets", "Renamed"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.RenameFolder("Assets/Materials", "."),
			Throws.TypeOf<InvalidOperationException>());
	}

	[Test]
	public void RenameAssetSource_AllowsCaseOnlyRename()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		var renamedPath = environment.ProjectService.RenameAssetSource(originalAsset.RelativeSourcePath, "new material");

		Assert.That(renamedPath, Is.EqualTo("Assets/Materials/new material.mat.json"));
		Assert.That(environment.ProjectService.TryGetAsset(originalAsset.Id, out var renamedAsset), Is.True);
		Assert.That(renamedAsset.RelativeSourcePath, Is.EqualTo(renamedPath));
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(renamedPath)), Is.True);
	}

	[Test]
	public void MoveAssetSourceToFolder_MovesFileMetaAndPreservesIds()
	{
		using var environment = new EditorProjectTestEnvironment();
		Directory.CreateDirectory(environment.ProjectService.GetAbsolutePath("Assets/Config"));
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		var originalSourcePath = originalAsset.RelativeSourcePath;
		var originalAbsoluteSourcePath = environment.ProjectService.GetAbsolutePath(originalSourcePath);
		var originalAbsoluteMetaPath = originalAbsoluteSourcePath + ".meta";

		var movedPath = environment.ProjectService.MoveAssetSourceToFolder(originalSourcePath, "Assets/Config");

		Assert.That(movedPath, Is.EqualTo("Assets/Config/New Material.mat.json"));
		Assert.That(File.Exists(originalAbsoluteSourcePath), Is.False);
		Assert.That(File.Exists(originalAbsoluteMetaPath), Is.False);
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(movedPath)), Is.True);
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(movedPath) + ".meta"), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(originalAsset.Id, out var movedAsset), Is.True);
		Assert.That(movedAsset.SourceId, Is.EqualTo(originalAsset.SourceId));
		Assert.That(movedAsset.RelativeSourcePath, Is.EqualTo(movedPath));
	}

	[Test]
	public void MoveFolderToFolder_MovesNestedAssetsAndPreservesIds()
	{
		using var environment = new EditorProjectTestEnvironment();
		Directory.CreateDirectory(environment.ProjectService.GetAbsolutePath("Assets/Config"));
		var result = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), "Assets/Data/Nested");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		var movedFolderPath = environment.ProjectService.MoveFolderToFolder("Assets/Data", "Assets/Config");

		Assert.That(movedFolderPath, Is.EqualTo("Assets/Config/Data"));
		Assert.That(Directory.Exists(environment.ProjectService.GetAbsolutePath("Assets/Data")), Is.False);
		Assert.That(Directory.Exists(environment.ProjectService.GetAbsolutePath("Assets/Config/Data")), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(originalAsset.Id, out var movedAsset), Is.True);
		Assert.That(movedAsset.SourceId, Is.EqualTo(originalAsset.SourceId));
		Assert.That(movedAsset.RelativeSourcePath, Is.EqualTo("Assets/Config/Data/Nested/New RenderConfig.data.json"));
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(movedAsset.RelativeSourcePath)), Is.True);
		Assert.That(File.Exists(environment.ProjectService.GetAbsolutePath(movedAsset.RelativeSourcePath) + ".meta"), Is.True);
	}

	[Test]
	public void MoveOperations_RejectInvalidTargetsAndCollisions()
	{
		using var environment = new EditorProjectTestEnvironment();
		var first = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		var second = environment.MaterialCreator.CreateMaterial("Assets/Textures");
		var dataAsset = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), "Assets/Data/Nested");
		Assert.That(first.Success, Is.True);
		Assert.That(second.Success, Is.True);
		Assert.That(dataAsset.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(first.AssetId!.Value, out var firstAsset), Is.True);

		Assert.That(
			() => environment.ProjectService.MoveAssetSourceToFolder("../outside.txt", "Assets"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.MoveAssetSourceToFolder(firstAsset.RelativeSourcePath, "Assets/../Library"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.MoveFolderToFolder("Assets", "Assets/Data"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.MoveFolderToFolder("Library", "Assets"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.MoveFolderToFolder("Assets/Data", "Assets/Data/Nested"),
			Throws.TypeOf<InvalidOperationException>());
		Assert.That(
			() => environment.ProjectService.MoveAssetSourceToFolder(firstAsset.RelativeSourcePath, "Assets/Textures"),
			Throws.TypeOf<IOException>());
	}

	[Test]
	public void AssetsWindow_MoveDragTarget_DispatchesToProjectMoveApi()
	{
		var projectService = Substitute.For<IEditorProjectService>();
		projectService.MoveAssetSourceToFolder("Assets/Models/Car.glb", "Assets/Vehicles")
			.Returns("Assets/Vehicles/Car.glb");
		projectService.MoveFolderToFolder("Assets/Models", "Assets/Vehicles")
			.Returns("Assets/Vehicles/Models");
		var window = new AssetsWindow(
			projectService,
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			new AssetSelectionService(),
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			Substitute.For<IFileManagerService>(),
			Substitute.For<ISceneAuthoringService>());

		var movedSourcePath = window.MoveDragTargetForTesting("Source", "Assets/Models/Car.glb", "Assets/Vehicles");
		var movedFolderPath = window.MoveDragTargetForTesting("Folder", "Assets/Models", "Assets/Vehicles");

		Assert.That(movedSourcePath, Is.EqualTo("Assets/Vehicles/Car.glb"));
		Assert.That(movedFolderPath, Is.EqualTo("Assets/Vehicles/Models"));
		projectService.Received(1).MoveAssetSourceToFolder("Assets/Models/Car.glb", "Assets/Vehicles");
		projectService.Received(1).MoveFolderToFolder("Assets/Models", "Assets/Vehicles");
	}

	[Test]
	public void AssetsWindow_DroppingAnAssetOnAFolder_StaysInTheCurrentFolder()
	{
		var carId = Guid.NewGuid();
		var projectRoot = Directory.CreateTempSubdirectory("AssetsWindowDrop").FullName;
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets", "Models"));
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets", "Vehicles"));
		var projectService = Substitute.For<IEditorProjectService>();
		projectService.HasOpenProject.Returns(true);
		projectService.GetAbsolutePath(Arg.Any<string>())
			.Returns(callInfo => Path.Combine(projectRoot, callInfo.Arg<string>()));
		projectService.TryGetAsset(carId, out Arg.Any<AssetDatabaseEntry>())
			.Returns(callInfo =>
			{
				callInfo[1] = new AssetDatabaseEntry
				{
					Id = carId,
					Name = "Car",
					Type = AssetType.Model3D,
					RelativeSourcePath = "Assets/Vehicles/Car.glb"
				};
				return true;
			});
		var selection = new AssetSelectionService();
		var window = new AssetsWindow(
			projectService,
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			selection,
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			Substitute.For<IFileManagerService>(),
			Substitute.For<ISceneAuthoringService>());
		window.SetSelectedFolderForTesting("Assets/Models");
		selection.Select(carId, requestFocus: false);

		window.CompleteSourceMoveForTesting("Assets/Models/Car.glb", "Assets/Vehicles/Car.glb");

		try
		{
			Assert.That(window.SelectedFolderForTesting, Is.EqualTo("Assets/Models"));
			Assert.That(selection.SelectedAssetId, Is.EqualTo(carId));
		}
		finally
		{
			Directory.Delete(projectRoot, recursive: true);
		}
	}

	[Test]
	public void AssetsWindow_FileManagerActions_OpenFoldersAndRevealSources()
	{
		var projectService = Substitute.For<IEditorProjectService>();
		projectService.GetAbsolutePath("Assets/Models").Returns("/project/Assets/Models");
		projectService.GetAbsolutePath("Assets/Models/Car.glb").Returns("/project/Assets/Models/Car.glb");
		var fileManagerService = Substitute.For<IFileManagerService>();
		var window = new AssetsWindow(
			projectService,
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			new AssetSelectionService(),
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			fileManagerService,
			Substitute.For<ISceneAuthoringService>());

		window.OpenFolderInFileManagerForTesting("Assets/Models");
		window.RevealSourceInFileManagerForTesting("Assets/Models/Car.glb");

		fileManagerService.Received(1).OpenFolder("/project/Assets/Models");
		fileManagerService.Received(1).RevealPath("/project/Assets/Models/Car.glb");
	}

	[Test]
	public void AssetsWindow_HandleCreationResult_RequestsRenameForCreatedAsset()
	{
		var projectService = Substitute.For<IEditorProjectService>();
		var assetId = Guid.NewGuid();
		var asset = new AssetDatabaseEntry
		{
			Id = assetId,
			SourceId = Guid.NewGuid(),
			RelativeSourcePath = "Assets/Materials/New Material.mat.json"
		};
		projectService.TryGetAsset(assetId, out Arg.Any<AssetDatabaseEntry>())
			.Returns(call =>
			{
				call[1] = asset;
				return true;
			});
		var window = new AssetsWindow(
			projectService,
			Substitute.For<IProjectAssetPipelineService>(),
			Substitute.For<IAssetThumbnailLoader>(),
			new AssetSelectionService(),
			Substitute.For<IEditorAssetHandlerRegistry>(),
			Substitute.For<IIconManager>(),
			new EditorInteractionState(),
			Substitute.For<IEditorCommandService>(),
			Substitute.For<IFileManagerService>(),
			Substitute.For<ISceneAuthoringService>());

		window.HandleCreationResultForTesting(EditorAssetCreationResult.Succeeded(assetId));

		window.ProcessDeferredRenameForTesting();
		Assert.That(window.PendingRenameKindForTesting, Is.Null);

		window.ProcessDeferredRenameForTesting();

		Assert.That(window.PendingRenameKindForTesting, Is.EqualTo("Source"));
		Assert.That(window.PendingRenameRelativePathForTesting, Is.EqualTo("Assets/Materials/New Material.mat.json"));
	}

	[Test]
	public void DeleteAssetSource_UsesTargetedIndexRefreshInsteadOfFullProjectRefresh()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineDeleteAssetSourceTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "DeleteAssetSourceTests");

		var sourcePath = Path.Combine(projectRoot, "Assets", "file.mat.json");
		File.WriteAllText(sourcePath, "{}");
		File.WriteAllText(sourcePath + ".meta", "{}");

		var pipeline = new TrackingProjectAssetPipelineService();
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			pipeline.ResetCounters();
			projectService.DeleteAssetSource("Assets/file.mat.json");

			Assert.That(pipeline.RefreshProjectCalls, Is.EqualTo(0));
			Assert.That(pipeline.RefreshProjectIncrementalCalls, Is.EqualTo(0));
			Assert.That(pipeline.RemoveDeletedSourceCalls, Is.EqualTo(1));
			Assert.That(pipeline.LoadDatabaseCalls, Is.EqualTo(1));
			Assert.That(pipeline.LastRemovedSourcePath, Is.EqualTo("Assets/file.mat.json"));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void DeleteFolder_UsesTargetedIndexRefreshInsteadOfFullProjectRefresh()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineDeleteFolderTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "DeleteFolderTests");
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets", "Data"));

		var sourcePath = Path.Combine(projectRoot, "Assets", "Data", "file.data.json");
		File.WriteAllText(sourcePath, "{}");
		File.WriteAllText(sourcePath + ".meta", "{}");

		var pipeline = new TrackingProjectAssetPipelineService();
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			pipeline.ResetCounters();
			projectService.DeleteFolder("Assets/Data");

			Assert.That(pipeline.RefreshProjectCalls, Is.EqualTo(0));
			Assert.That(pipeline.RefreshProjectIncrementalCalls, Is.EqualTo(0));
			Assert.That(pipeline.RemoveDeletedSourcesUnderFolderCalls, Is.EqualTo(1));
			Assert.That(pipeline.LoadDatabaseCalls, Is.EqualTo(1));
			Assert.That(pipeline.LastRemovedFolderPath, Is.EqualTo("Assets/Data"));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void MoveAssetSourceToFolder_UsesTargetedIndexRefreshInsteadOfFullProjectRefresh()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineMoveAssetSourceTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "MoveAssetSourceTests");
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets", "Target"));

		var sourcePath = Path.Combine(projectRoot, "Assets", "file.mat.json");
		File.WriteAllText(sourcePath, "{}");
		File.WriteAllText(sourcePath + ".meta", "{}");

		var pipeline = new TrackingProjectAssetPipelineService();
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			pipeline.ResetCounters();
			projectService.MoveAssetSourceToFolder("Assets/file.mat.json", "Assets/Target");

			Assert.That(pipeline.RefreshProjectCalls, Is.EqualTo(0));
			Assert.That(pipeline.RefreshProjectIncrementalCalls, Is.EqualTo(0));
			Assert.That(pipeline.RemoveDeletedSourceCalls, Is.EqualTo(1));
			Assert.That(pipeline.ReimportSourceCalls, Is.EqualTo(1));
			Assert.That(pipeline.LoadDatabaseCalls, Is.EqualTo(1));
			Assert.That(pipeline.LastRemovedSourcePath, Is.EqualTo("Assets/file.mat.json"));
			Assert.That(pipeline.LastReimportedSourcePath, Is.EqualTo("Assets/Target/file.mat.json"));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void MoveFolderToFolder_UsesTargetedIndexRefreshInsteadOfFullProjectRefresh()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineMoveFolderTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "MoveFolderTests");
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets", "Data"));
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets", "Target"));

		var sourcePath = Path.Combine(projectRoot, "Assets", "Data", "file.data.json");
		File.WriteAllText(sourcePath, "{}");
		File.WriteAllText(sourcePath + ".meta", "{}");

		var pipeline = new TrackingProjectAssetPipelineService
		{
			NextRefreshProjectIncrementalResult = CreateAssetDatabase(
				CreateAssetEntry(Guid.NewGuid(), "hash", "Assets/Data/file.data.json"))
		};
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			pipeline.ResetCounters();
			projectService.MoveFolderToFolder("Assets/Data", "Assets/Target");

			Assert.That(pipeline.RefreshProjectCalls, Is.EqualTo(0));
			Assert.That(pipeline.RefreshProjectIncrementalCalls, Is.EqualTo(0));
			Assert.That(pipeline.RemoveDeletedSourceCalls, Is.EqualTo(1));
			Assert.That(pipeline.ReimportSourceCalls, Is.EqualTo(1));
			Assert.That(pipeline.LoadDatabaseCalls, Is.EqualTo(1));
			Assert.That(pipeline.LastRemovedSourcePath, Is.EqualTo("Assets/Data/file.data.json"));
			Assert.That(pipeline.LastReimportedSourcePath, Is.EqualTo("Assets/Target/Data/file.data.json"));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void OpenProject_UsesIncrementalRefresh()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineOpenProjectRefreshTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "OpenProjectRefreshTests");

		var pipeline = new TrackingProjectAssetPipelineService();
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			Assert.That(pipeline.RefreshProjectIncrementalCalls, Is.EqualTo(1));
			Assert.That(pipeline.RefreshProjectCalls, Is.EqualTo(0));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void OpenProject_RebuildsAssetDatabaseWhenLibraryIsMissing()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineOpenProjectRebuildTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "OpenProjectRebuildTests");
		Directory.Delete(Path.Combine(projectRoot, "Library"), recursive: true);

		var pipeline = new TrackingProjectAssetPipelineService();
		var notifications = new EditorNotificationService();
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry(), notifications);

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			Assert.That(pipeline.RebuildProjectCalls, Is.EqualTo(1));
			Assert.That(pipeline.RefreshProjectIncrementalCalls, Is.EqualTo(0));
			Assert.That(Directory.Exists(Path.Combine(projectRoot, "Library")), Is.True);
			Assert.That(notifications.TryDequeue(out var notification), Is.True);
			Assert.That(notification.Kind, Is.EqualTo(EditorNotificationKind.Info));
			Assert.That(notification.Message, Does.Contain("Library folder was missing"));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void OpenProject_LoadsGameplayProjectPathFromManifest()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineOpenProjectGameplayTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "GameplayDiscoveryTests");

		var pipeline = new TrackingProjectAssetPipelineService();
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			Assert.That(projectService.GameplayProjectRelativePath, Is.EqualTo("Gameplay/GameplayDiscoveryTests.Gameplay.csproj"));
			Assert.That(projectService.GameplayProjectPath, Is.EqualTo(Path.Combine(projectRoot, "Gameplay", "GameplayDiscoveryTests.Gameplay.csproj")));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void OpenProject_RejectsProjectWithoutManifest()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineLegacyProjectTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets"));

		var projectService = new EditorProjectService(new TrackingProjectAssetPipelineService(), new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.False);
			Assert.That(errorMessage, Does.Contain(EditorProjectManifestFile.FileName));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void OpenProject_RebuildsLibraryAndPreservesAssetsWhenLibraryIsMissing()
	{
		var notifications = new EditorNotificationService();
		using var environment = new EditorProjectTestEnvironment(notifications);
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		environment.ProjectService.CloseProject();
		Directory.Delete(Path.Combine(environment.ProjectRootPath, "Library"), recursive: true);

		Assert.That(environment.ProjectService.OpenProject(environment.ProjectRootPath, out var errorMessage), Is.True, errorMessage);

		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId.Value, out var rebuiltAsset), Is.True);
		Assert.That(rebuiltAsset.RelativeSourcePath, Is.EqualTo(originalAsset.RelativeSourcePath));
		Assert.That(Directory.Exists(Path.Combine(environment.ProjectRootPath, "Library")), Is.True);
		Assert.That(File.Exists(Path.Combine(environment.ProjectRootPath, "Library", AssetPipelinePaths.SqliteFileName)), Is.True);
		Assert.That(Directory.Exists(Path.Combine(environment.ProjectRootPath, "Library", AssetPipelinePaths.ImportedFolderName)), Is.True);
		Assert.That(Directory.Exists(Path.Combine(environment.ProjectRootPath, "Library", AssetPipelinePaths.ArtifactsFolderName)), Is.True);
		Assert.That(notifications.TryDequeue(out var notification), Is.True);
		Assert.That(notification.Kind, Is.EqualTo(EditorNotificationKind.Info));
	}

	[Test]
	public void ReloadAssetDatabase_UsesIncrementalRefresh()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineReloadRefreshTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "ReloadRefreshTests");

		var pipeline = new TrackingProjectAssetPipelineService();
		var projectService = new EditorProjectService(pipeline, new TestAssetInstanceRegistry());

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			pipeline.ResetCounters();
			projectService.ReloadAssetDatabase();

			Assert.That(pipeline.RefreshProjectIncrementalCalls, Is.EqualTo(1));
			Assert.That(pipeline.RefreshProjectCalls, Is.EqualTo(0));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void ReloadAssetDatabase_PreservesEngineMount()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineMountedRefreshTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "MountedRefreshTests");
		var engineAsset = CreateAssetEntry(Guid.NewGuid(), "engine-hash");
		var engineMount = new DirectoryAssetMount("engine", "Engine", Path.GetTempPath(), true,
			new AssetDatabase { Assets = [engineAsset] });
		var provider = Substitute.For<IEngineAssetMountProvider>();
		provider.GetMounts().Returns([engineMount]);
		var projectService = new EditorProjectService(
			new TrackingProjectAssetPipelineService(), new TestAssetInstanceRegistry(), engineAssetMountProvider: provider);

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);
			projectService.ReloadAssetDatabase();

			Assert.That(projectService.CurrentAssetCatalog.GetAsset(engineAsset.Id).Mount.Id, Is.EqualTo("engine"));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot)) Directory.Delete(projectRoot, recursive: true);
		}
	}

	[Test]
	public void ReloadAssetMounts_InvalidatesInstancesFromReplacedMount()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineMountReplacementTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "MountReplacementTests");
		var engineAssetId = Guid.NewGuid();
		var firstMount = new DirectoryAssetMount("engine", "Engine", Path.Combine(Path.GetTempPath(), "engine-v1"), true,
			new AssetDatabase { Assets = [CreateAssetEntry(engineAssetId, "first")] });
		var secondMount = new DirectoryAssetMount("engine", "Engine", Path.Combine(Path.GetTempPath(), "engine-v2"), true,
			new AssetDatabase { Assets = [CreateAssetEntry(engineAssetId, "second")] });
		IReadOnlyList<IAssetMount> currentMounts = [firstMount];
		var provider = Substitute.For<IEngineAssetMountProvider>();
		provider.GetMounts().Returns(_ => currentMounts);
		var registry = new TestAssetInstanceRegistry();
		var projectService = new EditorProjectService(
			new TrackingProjectAssetPipelineService(), registry, engineAssetMountProvider: provider);

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);
			registry.Register(engineAssetId, new object());
			currentMounts = [secondMount];

			projectService.ReloadAssetMounts();

			Assert.That(registry.GetInstance(engineAssetId, typeof(object)), Is.Null);
			Assert.That(projectService.CurrentAssetCatalog.GetAsset(engineAssetId).Mount.RootPath,
				Is.EqualTo(secondMount.RootPath));
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot)) Directory.Delete(projectRoot, recursive: true);
		}
	}

	[Test]
	public void ReloadAssetDatabase_InvalidatesChangedAssetsAndDependentsOnly()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineReloadInvalidationTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "ReloadInvalidationTests");

		var changedAssetId = Guid.NewGuid();
		var unchangedAssetId = Guid.NewGuid();
		var dependentAssetId = Guid.NewGuid();
		var pipeline = new TrackingProjectAssetPipelineService
		{
			NextRefreshProjectIncrementalResult = CreateAssetDatabase(
				CreateAssetEntry(changedAssetId, "hash-a"),
				CreateAssetEntry(unchangedAssetId, "hash-static"),
				CreateAssetEntry(dependentAssetId, "hash-dependent")),
		};
		pipeline.DependentInvalidations[changedAssetId] = [dependentAssetId];

		var registry = new TestAssetInstanceRegistry();
		registry.Register(changedAssetId, new object());
		registry.Register(unchangedAssetId, new object());
		registry.Register(dependentAssetId, new object());

		var projectService = new EditorProjectService(pipeline, registry);

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);

			pipeline.NextRefreshProjectIncrementalResult = CreateAssetDatabase(
				CreateAssetEntry(changedAssetId, "hash-b"),
				CreateAssetEntry(unchangedAssetId, "hash-static"),
				CreateAssetEntry(dependentAssetId, "hash-dependent"));

			registry.Register(changedAssetId, new object());
			registry.Register(unchangedAssetId, new object());
			registry.Register(dependentAssetId, new object());

			var refreshResult = projectService.ReloadAssetDatabase();

			Assert.That(refreshResult.InvalidatedAssetIds, Is.EquivalentTo(new[] { changedAssetId, dependentAssetId }));
			Assert.That(registry.GetInstance(changedAssetId, typeof(object)), Is.Null);
			Assert.That(registry.GetInstance(dependentAssetId, typeof(object)), Is.Null);
			Assert.That(registry.GetInstance(unchangedAssetId, typeof(object)), Is.Not.Null);
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void RefreshAssetSource_PreservingRuntimeAsset_KeepsEditedAssetAndInvalidatesDependents()
	{
		var projectRoot = Path.Combine(Path.GetTempPath(), "WolfEnginePreserveMaterialTests", Guid.NewGuid().ToString("N"));
		CreateManifestBackedProjectStructure(projectRoot, "PreserveMaterialTests");

		var materialAssetId = Guid.NewGuid();
		var dependentAssetId = Guid.NewGuid();
		var pipeline = new TrackingProjectAssetPipelineService
		{
			NextRefreshProjectIncrementalResult = CreateAssetDatabase(
				CreateAssetEntry(materialAssetId, "material-hash", "Assets/Materials/Test.mat.json"),
				CreateAssetEntry(dependentAssetId, "dependent-hash")),
		};
		pipeline.DependentInvalidations[materialAssetId] = [dependentAssetId];

		var registry = new TestAssetInstanceRegistry();
		var liveMaterial = new object();
		registry.Register(materialAssetId, liveMaterial);
		registry.Register(dependentAssetId, new object());
		var projectService = new EditorProjectService(pipeline, registry);

		try
		{
			Assert.That(projectService.OpenProject(projectRoot, out var errorMessage), Is.True, errorMessage);
			registry.Register(materialAssetId, liveMaterial);
			registry.Register(dependentAssetId, new object());

			projectService.RefreshAssetSource("Assets/Materials/Test.mat.json", materialAssetId);

			Assert.That(registry.GetInstance(materialAssetId, typeof(object)), Is.SameAs(liveMaterial));
			Assert.That(registry.GetInstance(dependentAssetId, typeof(object)), Is.Null);
		}
		finally
		{
			projectService.CloseProject();
			if (Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	[Test]
	public void ReopenProject_WithUnchangedAssets_DoesNotReimportSources()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var asset), Is.True);

		var absoluteMetaPath = environment.ProjectService.GetAbsolutePath(asset.RelativeSourcePath) + ".meta";
		var originalMetaWriteTime = File.GetLastWriteTimeUtc(absoluteMetaPath);

		WaitForTimestampTick();
		environment.ProjectService.CloseProject();

		Assert.That(environment.ProjectService.OpenProject(environment.ProjectRootPath, out var errorMessage), Is.True, errorMessage);
		Assert.That(File.GetLastWriteTimeUtc(absoluteMetaPath), Is.EqualTo(originalMetaWriteTime));
	}

	[Test]
	public void ReopenProject_WithExternallyModifiedSource_ReimportsOnlyChangedSource()
	{
		using var environment = new EditorProjectTestEnvironment();
		var firstResult = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		var secondResult = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(firstResult.Success && secondResult.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(firstResult.AssetId!.Value, out var firstAsset), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(secondResult.AssetId!.Value, out var secondAsset), Is.True);

		var changedSourcePath = environment.ProjectService.GetAbsolutePath(firstAsset.RelativeSourcePath);
		var unchangedMetaPath = environment.ProjectService.GetAbsolutePath(secondAsset.RelativeSourcePath) + ".meta";
		var unchangedMetaWriteTime = File.GetLastWriteTimeUtc(unchangedMetaPath);
		var changedMaterial = environment.MaterialStore.LoadAsset(changedSourcePath);
		changedMaterial.MaterialType = MaterialAssetType.AlphaBlend;

		WaitForTimestampTick();
		environment.MaterialStore.SaveAsset(changedSourcePath, changedMaterial);
		var changedMetaPath = changedSourcePath + ".meta";
		var previousChangedMetaWriteTime = File.GetLastWriteTimeUtc(changedMetaPath);

		WaitForTimestampTick();
		environment.ProjectService.CloseProject();
		Assert.That(environment.ProjectService.OpenProject(environment.ProjectRootPath, out var errorMessage), Is.True, errorMessage);

		Assert.That(environment.ProjectService.TryGetAsset(firstResult.AssetId.Value, out var refreshedChangedAsset), Is.True);
		Assert.That(refreshedChangedAsset.GetRequiredSummary<MaterialAssetSummary>().MaterialType, Is.EqualTo(MaterialAssetType.AlphaBlend));
		Assert.That(File.GetLastWriteTimeUtc(changedMetaPath), Is.GreaterThan(previousChangedMetaWriteTime));
		Assert.That(File.GetLastWriteTimeUtc(unchangedMetaPath), Is.EqualTo(unchangedMetaWriteTime));
	}

	[Test]
	public void ReloadAssetDatabase_ProcessesAddedChangedAndDeletedSourcesIncrementally()
	{
		using var environment = new EditorProjectTestEnvironment();
		var changedResult = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		var deletedResult = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), "Assets/Data");
		Assert.That(changedResult.Success && deletedResult.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(changedResult.AssetId!.Value, out var changedAsset), Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(deletedResult.AssetId!.Value, out var deletedAsset), Is.True);

		var changedSourcePath = environment.ProjectService.GetAbsolutePath(changedAsset.RelativeSourcePath);
		var deletedSourcePath = environment.ProjectService.GetAbsolutePath(deletedAsset.RelativeSourcePath);
		var deletedMetaPath = deletedSourcePath + ".meta";
		var newSourcePath = environment.ProjectService.GetAbsolutePath("Assets/Materials/Externally Added.mat.json");
		var changedMaterial = environment.MaterialStore.LoadAsset(changedSourcePath);
		changedMaterial.MaterialType = MaterialAssetType.AlphaTest;
		var newMaterial = environment.MaterialStore.CreateDefault(MaterialAssetType.AlphaBlend);

		WaitForTimestampTick();
		environment.MaterialStore.SaveAsset(changedSourcePath, changedMaterial);
		environment.MaterialStore.SaveAsset(newSourcePath, newMaterial);
		File.Delete(deletedSourcePath);
		File.Delete(deletedMetaPath);

		environment.ProjectService.ReloadAssetDatabase();

		Assert.That(environment.ProjectService.TryGetAsset(changedResult.AssetId.Value, out var refreshedChangedAsset), Is.True);
		Assert.That(refreshedChangedAsset.GetRequiredSummary<MaterialAssetSummary>().MaterialType, Is.EqualTo(MaterialAssetType.AlphaTest));
		Assert.That(environment.ProjectService.CurrentAssetDatabase.Assets.Any(asset => asset.RelativeSourcePath == deletedAsset.RelativeSourcePath), Is.False);
		Assert.That(environment.ProjectService.CurrentAssetDatabase.Assets.Any(asset => asset.RelativeSourcePath == "Assets/Materials/Externally Added.mat.json"), Is.True);
		Assert.That(File.Exists(newSourcePath + ".meta"), Is.True);
	}

	[Test]
	public void ReloadAssetDatabase_InvalidatesDataAssetWhenOnlySerializedPropertiesChange()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.DataAssetCreator.CreateDataAsset(typeof(RenderConfig), "Assets/Data");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var asset), Is.True);

		environment.Registry.Register(asset.Id, new RenderConfig());
		var sourcePath = environment.ProjectService.GetAbsolutePath(asset.RelativeSourcePath);
		var config = new DataAssetStore().LoadAsset(sourcePath).Asset as RenderConfig;
		Assert.That(config, Is.Not.Null);
		config!.Bloom = new BloomConfig { Intensity = 2.0f };

		WaitForTimestampTick();
		new DataAssetStore().SaveAsset(sourcePath, typeof(RenderConfig), config);

		var refreshResult = environment.ProjectService.ReloadAssetDatabase();

		Assert.That(refreshResult.InvalidatedAssetIds, Does.Contain(asset.Id));
		Assert.That(environment.Registry.GetInstance(asset.Id, typeof(RenderConfig)), Is.Null);
	}

	[Test]
	public void ReopenProject_WithInvalidAddedSource_StillOpensAndKeepsValidAssets()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var validAsset), Is.True);

		var invalidSourcePath = environment.ProjectService.GetAbsolutePath("Assets/Materials/Broken.mat.json");
		Directory.CreateDirectory(Path.GetDirectoryName(invalidSourcePath)!);
		File.WriteAllText(invalidSourcePath, "{ invalid json");

		environment.ProjectService.CloseProject();
		Assert.That(environment.ProjectService.OpenProject(environment.ProjectRootPath, out var errorMessage), Is.True, errorMessage);

		Assert.That(environment.ProjectService.TryGetAsset(validAsset.Id, out _), Is.True);
		Assert.That(environment.ProjectService.CurrentAssetDatabase.Assets.Any(asset => asset.RelativeSourcePath == "Assets/Materials/Broken.mat.json"), Is.False);
	}

	[Test]
	public void ReopenProject_WithExistingSourceThatNowFailsImport_KeepsPreviousIndexedAsset()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var originalAsset), Is.True);

		var sourcePath = environment.ProjectService.GetAbsolutePath(originalAsset.RelativeSourcePath);
		WaitForTimestampTick();
		File.WriteAllText(sourcePath, "{ invalid json");

		environment.ProjectService.CloseProject();
		Assert.That(environment.ProjectService.OpenProject(environment.ProjectRootPath, out var errorMessage), Is.True, errorMessage);

		Assert.That(environment.ProjectService.TryGetAsset(originalAsset.Id, out var refreshedAsset), Is.True);
		Assert.That(refreshedAsset.SourceId, Is.EqualTo(originalAsset.SourceId));
		Assert.That(refreshedAsset.RelativeSourcePath, Is.EqualTo(originalAsset.RelativeSourcePath));
	}

	[Test]
	public void ReloadAssetDatabase_RecreatesMissingMetaFile()
	{
		using var environment = new EditorProjectTestEnvironment();
		var result = environment.MaterialCreator.CreateMaterial("Assets/Materials");
		Assert.That(result.Success, Is.True);
		Assert.That(environment.ProjectService.TryGetAsset(result.AssetId!.Value, out var asset), Is.True);

		var absoluteSourcePath = environment.ProjectService.GetAbsolutePath(asset.RelativeSourcePath);
		var absoluteMetaPath = absoluteSourcePath + ".meta";
		File.Delete(absoluteMetaPath);

		environment.ProjectService.ReloadAssetDatabase();

		Assert.That(File.Exists(absoluteMetaPath), Is.True);
		Assert.That(environment.ProjectService.CurrentAssetDatabase.Assets.Any(candidate => candidate.RelativeSourcePath == asset.RelativeSourcePath), Is.True);
	}

	private sealed class TemporaryAssetsRoot : IDisposable
	{
		public TemporaryAssetsRoot()
		{
			var root = Path.Combine(Path.GetTempPath(), "WolfEngineAssetsWindowTests", Guid.NewGuid().ToString("N"), "Assets");
			Directory.CreateDirectory(root);
			AssetsPath = root;
		}

		public string AssetsPath { get; }

		public void Dispose()
		{
			var projectRoot = Directory.GetParent(AssetsPath)?.Parent?.FullName;
			if (string.IsNullOrWhiteSpace(projectRoot) == false && Directory.Exists(projectRoot))
			{
				Directory.Delete(projectRoot, recursive: true);
			}
		}
	}

	private static AssetDatabaseEntry CreateAsset(
		string relativeSourcePath,
		string name,
		AssetType assetType,
		Guid? sourceId = null)
	{
		return new AssetDatabaseEntry
		{
			Id = Guid.NewGuid(),
			SourceId = sourceId ?? Guid.NewGuid(),
			Type = assetType,
			Name = name,
			NodeKey = "main",
			RelativeSourcePath = relativeSourcePath,
			RelativeAssetPath = relativeSourcePath
		};
	}

	private sealed class EditorProjectTestEnvironment : IDisposable
	{
		public EditorProjectTestEnvironment(IEditorNotificationService? notificationService = null)
		{
			ParentDirectory = Path.Combine(Path.GetTempPath(), "WolfEngineAssetsWindowProjectTests", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(ParentDirectory);

			Registry = new TestAssetInstanceRegistry();
			AssetDatabase.SetInstanceRegistry(Registry);

			var pipelineService = new ProjectAssetPipelineService(
				new AssetPipelineIndex(),
				new AssetMetadataStore(),
				Substitute.For<Importing.IImageLoader>(),
				new DataAssetStore(),
				new MaterialAssetStore(),
				Substitute.For<IThreeDFileImporter>(),
				Substitute.For<ITextureGpuCompressionService>());
			PipelineService = pipelineService;
			ProjectService = new EditorProjectService(pipelineService, Registry, notificationService);
			if (ProjectService.CreateProject(ParentDirectory, "Project", out var errorMessage) == false)
			{
				throw new AssertionException(errorMessage);
			}

			MaterialCreator = new MaterialAssetCreator(ProjectService, new MaterialAssetStore(), new AssetMetadataStore(), PipelineService);
			DataAssetCreator = new DataAssetCreator(ProjectService, new DataAssetStore(), new AssetMetadataStore(), PipelineService);
		}

		public string ParentDirectory { get; }
		public string ProjectRootPath => Path.Combine(ParentDirectory, "Project");
		public TestAssetInstanceRegistry Registry { get; }
		public IProjectAssetPipelineService PipelineService { get; }
		public IEditorProjectService ProjectService { get; }
		public IMaterialAssetCreator MaterialCreator { get; }
		public IDataAssetCreator DataAssetCreator { get; }
		public MaterialAssetStore MaterialStore { get; } = new();

		public void Dispose()
		{
			ProjectService.CloseProject();
			AssetDatabase.ClearInstanceRegistry();
			if (Directory.Exists(ParentDirectory))
			{
				Directory.Delete(ParentDirectory, recursive: true);
			}
		}
	}

	private sealed class TestAssetInstanceRegistry : IAssetInstanceRegistry
	{
		private readonly Dictionary<Guid, object> _instances = new();

		public void Register(Guid assetId, object instance)
		{
			_instances[assetId] = instance;
		}

		public object? GetInstance(Guid assetId, Type expectedType)
		{
			if (_instances.TryGetValue(assetId, out var instance) == false)
			{
				return null;
			}

			return expectedType.IsInstanceOfType(instance) ? instance : null;
		}

		public void RefreshProject(string projectRootPath, AssetDatabase database)
		{
		}

		public void InvalidateAssets(IEnumerable<Guid> assetIds)
		{
			foreach (var assetId in assetIds)
			{
				_instances.Remove(assetId);
			}
		}

		public void Clear()
		{
			_instances.Clear();
		}

		public void ClearCachedInstances()
		{
			_instances.Clear();
		}
	}

	private sealed class TrackingProjectAssetPipelineService : IProjectAssetPipelineService
	{
		public int RefreshProjectCalls { get; private set; }
		public int RebuildProjectCalls { get; private set; }
		public int RefreshProjectIncrementalCalls { get; private set; }
		public int RemoveDeletedSourceCalls { get; private set; }
		public int RemoveDeletedSourcesUnderFolderCalls { get; private set; }
		public int ReimportSourceCalls { get; private set; }
		public int LoadDatabaseCalls { get; private set; }
		public string? LastRemovedSourcePath { get; private set; }
		public string? LastRemovedFolderPath { get; private set; }
		public string? LastReimportedSourcePath { get; private set; }

		public void InitializeProject(string projectRootPath)
		{
			Directory.CreateDirectory(Path.Combine(projectRootPath, "Assets"));
			Directory.CreateDirectory(Path.Combine(projectRootPath, "Library"));
		}

		public AssetDatabase RefreshProject(string projectRootPath)
		{
			RefreshProjectCalls++;
			return new AssetDatabase();
		}

		public AssetDatabase RebuildProject(string projectRootPath)
		{
			RebuildProjectCalls++;
			InitializeProject(projectRootPath);
			return new AssetDatabase();
		}

		public AssetDatabase RefreshProjectIncremental(string projectRootPath)
		{
			RefreshProjectIncrementalCalls++;
			return NextRefreshProjectIncrementalResult ?? new AssetDatabase();
		}

		public IReadOnlyCollection<Guid> ExpandInvalidationClosure(string projectRootPath, IEnumerable<Guid> changedNodeIds)
		{
			var results = changedNodeIds
				.Where(nodeId => nodeId != Guid.Empty)
				.ToHashSet();
			foreach (var nodeId in results.ToArray())
			{
				if (DependentInvalidations.TryGetValue(nodeId, out var dependentNodeIds) == false)
				{
					continue;
				}

				foreach (var dependentNodeId in dependentNodeIds)
				{
					results.Add(dependentNodeId);
				}
			}

			return results.ToArray();
		}

		public void RemoveDeletedSource(string projectRootPath, string relativeSourcePath)
		{
			RemoveDeletedSourceCalls++;
			LastRemovedSourcePath = relativeSourcePath;
		}

		public void RemoveDeletedSourcesUnderFolder(string projectRootPath, string relativeFolderPath)
		{
			RemoveDeletedSourcesUnderFolderCalls++;
			LastRemovedFolderPath = relativeFolderPath;
		}

		public AssetSourceImportStatus ReimportSource(string projectRootPath, string relativeSourcePath)
		{
			ReimportSourceCalls++;
			LastReimportedSourcePath = relativeSourcePath;

			return AssetSourceImportStatus.Imported;
		}

		public AssetDatabase LoadDatabase(string projectRootPath)
		{
			LoadDatabaseCalls++;
			return new AssetDatabase();
		}

		public bool TryGetAsset(string projectRootPath, Guid nodeId, out AssetDatabaseEntry asset)
		{
			asset = null!;
			return false;
		}

		public bool TryGetPrimaryNodeIdForRelativeSourcePath(string projectRootPath, string relativeSourcePath, out Guid nodeId)
		{
			nodeId = Guid.Empty;
			return false;
		}

		public void AssignSceneCellAssetIds(
			string projectRootPath,
			string relativeScenePath,
			EditorSceneAssetFile sceneAsset,
			string globalCellPath,
			IReadOnlyDictionary<Int2, string> spatialCellPaths)
		{
		}

		public AssetImportResult ImportExternalSource(string projectRootPath, string absoluteSourcePath)
		{
			return new AssetImportResult();
		}

		public void InstantiateImportedModel(string projectRootPath, Guid modelNodeId, World world, Vector3? spawnPosition = null)
		{
		}

		public Entity InstantiatePrefab(string projectRootPath, Guid prefabNodeId, EditorScene scene, Vector3? spawnPosition = null)
		{
			return default;
		}

		public void ResetCounters()
		{
			RefreshProjectCalls = 0;
			RebuildProjectCalls = 0;
			RefreshProjectIncrementalCalls = 0;
			RemoveDeletedSourceCalls = 0;
			RemoveDeletedSourcesUnderFolderCalls = 0;
			ReimportSourceCalls = 0;
			LoadDatabaseCalls = 0;
			LastRemovedSourcePath = null;
			LastRemovedFolderPath = null;
			LastReimportedSourcePath = null;
		}

		public AssetDatabase? NextRefreshProjectIncrementalResult { get; set; }
		public Dictionary<Guid, List<Guid>> DependentInvalidations { get; } = new();
	}

	private static void WaitForTimestampTick()
	{
		Thread.Sleep(1100);
	}

	private static AssetDatabase CreateAssetDatabase(params AssetDatabaseEntry[] assets)
	{
		return new AssetDatabase
		{
			Assets = assets.ToList()
		};
	}

	private static AssetDatabaseEntry CreateAssetEntry(Guid assetId, string contentHash, string? relativeSourcePath = null)
	{
		relativeSourcePath ??= $"Assets/{assetId:N}.glb";
		return new AssetDatabaseEntry
		{
			Id = assetId,
			SourceId = assetId,
			Type = AssetType.Mesh,
			Name = assetId.ToString("N"),
			NodeKey = "main",
			RelativeSourcePath = relativeSourcePath,
			RelativeAssetPath = relativeSourcePath,
			RelativeMetaPath = $"{relativeSourcePath}.meta",
			Artifacts =
			[
				new AssetArtifactRecord
				{
					NodeId = assetId,
					ArtifactKey = "mesh",
					Kind = "RuntimeMesh",
					RelativePath = $"Library/Artifacts/{assetId:N}.mesh.bin",
					ContentHash = contentHash
				}
			]
		};
	}

	private static void CreateManifestBackedProjectStructure(string projectRoot, string projectName)
	{
		Directory.CreateDirectory(projectRoot);
		Directory.CreateDirectory(Path.Combine(projectRoot, "Assets"));
		Directory.CreateDirectory(Path.Combine(projectRoot, "Library"));
		ProjectGameplayScaffolder.Scaffold(projectRoot, projectName);
		EditorProjectManifestFile.Save(projectRoot, new EditorProjectManifest
		{
			GameplayProjectRelativePath = ProjectGameplayScaffolder.GetGameplayProjectRelativePath(projectName)
		});
	}
}
