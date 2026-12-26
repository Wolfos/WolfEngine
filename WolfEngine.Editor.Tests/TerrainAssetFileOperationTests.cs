using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

/// <summary>A terrain's tile folder is found by the terrain's file name, so file operations must keep the two together.</summary>
[TestFixture]
[NonParallelizable]
public sealed class TerrainAssetFileOperationTests
{
	private string _parentDirectory = string.Empty;
	private IAssetInstanceRegistry _registry = null!;
	private ProjectAssetPipelineService _pipeline = null!;
	private EditorProjectService _projectService = null!;
	private string _terrainPath = string.Empty;
	private Guid _terrainId;

	[SetUp]
	public void SetUp()
	{
		_parentDirectory = Path.Combine(Path.GetTempPath(), "WolfEngineTerrainFileTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_parentDirectory);
		_registry = Substitute.For<IAssetInstanceRegistry>();
		AssetDatabase.SetInstanceRegistry(_registry);

		_pipeline = new ProjectAssetPipelineService(
			new AssetPipelineIndex(),
			new AssetMetadataStore(),
			Substitute.For<Importing.IImageLoader>(),
			new DataAssetStore(),
			new MaterialAssetStore(),
			Substitute.For<IThreeDFileImporter>(),
			Substitute.For<ITextureGpuCompressionService>());
		_projectService = new EditorProjectService(_pipeline, _registry);
		Assert.That(_projectService.CreateProject(_parentDirectory, "Project", out var error), Is.True, error);

		var creator = new TerrainAssetCreator(_projectService, new AssetMetadataStore(), _pipeline);
		var result = creator.CreateTerrainAsset("Assets/Terrain");
		Assert.That(result.Success, Is.True, result.ErrorMessage);
		_terrainId = result.AssetId!.Value;
		Assert.That(_projectService.TryGetAsset(_terrainId, out var asset), Is.True);
		_terrainPath = asset.RelativeSourcePath;
	}

	[TearDown]
	public void TearDown()
	{
		_projectService.CloseProject();
		AssetDatabase.ClearInstanceRegistry();
		Directory.Delete(_parentDirectory, recursive: true);
	}

	[TestCase("Hills")]
	[TestCase("new terrain")]
	public void Rename_TakesTheTileFolderAlong(string newName)
	{
		var renamedPath = _projectService.RenameAssetSource(_terrainPath, newName);

		AssertTerrainMovedTo(renamedPath);
		var folders = Directory.GetDirectories(_projectService.GetAbsolutePath("Assets/Terrain")).Select(Path.GetFileName);
		Assert.That(folders, Is.EqualTo(new[] { newName + ".tiles" }));
	}

	[Test]
	public void Move_TakesTheTileFolderAlong()
	{
		_projectService.CreateFolder("Assets", "Target");

		var movedPath = _projectService.MoveAssetSourceToFolder(_terrainPath, "Assets/Target");

		AssertTerrainMovedTo(movedPath);
		Assert.That(Directory.Exists(GetTilesDirectory(_terrainPath)), Is.False);
	}

	[Test]
	public void Rename_OntoAnExistingTileFolder_MovesNothing()
	{
		Directory.CreateDirectory(GetTilesDirectory("Assets/Terrain/Hills.terrain"));

		Assert.That(() => _projectService.RenameAssetSource(_terrainPath, "Hills"), Throws.InstanceOf<IOException>());

		AssertTerrainMovedTo(_terrainPath);
	}

	[Test]
	public void Delete_RemovesTheTileFolder()
	{
		_projectService.DeleteAssetSource(_terrainPath);

		Assert.That(Directory.Exists(GetTilesDirectory(_terrainPath)), Is.False);
	}

	[Test]
	public void AssetEditor_KeepsRunningWhenATileFileIsMissing()
	{
		_registry.GetInstance(_terrainId, typeof(TerrainAsset))
			.Returns(_ => TerrainAssetSerializer.Read(_projectService.GetAbsolutePath(_terrainPath), "Terrain"));
		Directory.Delete(GetTilesDirectory(_terrainPath), recursive: true);
		_registry.ClearReceivedCalls();
		var editor = new TerrainAssetEditor(
			Substitute.For<ITerrainAssetPersistenceService>(),
			Substitute.For<IEditorUndoRedoService>(),
			Substitute.For<IEditorInteractionState>(),
			Substitute.For<IPropertyDrawerRegistry>(),
			Substitute.For<IEditorSceneWorkspace>(),
			new TerrainFoliageAssetService(_projectService),
			Substitute.For<IIconManager>(),
			Substitute.For<IAssetSelectionService>());

		Assert.That(editor.TryLoadTerrain(_terrainId, out _), Is.False);
		Assert.That(editor.TryLoadTerrain(_terrainId, out _), Is.False);

		// The second frame does not read the files again.
		_registry.Received(1).GetInstance(_terrainId, typeof(TerrainAsset));
	}

	[TestCase(true)]
	[TestCase(false)]
	public void Move_KeepsUnsavedEdits(bool gameplayReload)
	{
		var services = new ServiceCollection();
		services.AddSingleton<ITerrainAssetRuntimeResolver, TerrainAssetRuntimeResolver>();
		services.AddSingleton<IUnsavedAssetEdits>(_ => new TerrainAssetPersistenceService(_projectService));
		using var provider = services.BuildServiceProvider();
		var registry = new EditorAssetInstanceRegistry(provider);
		UseRegistry(registry);
		var persistence = (TerrainAssetPersistenceService)provider.GetRequiredService<IUnsavedAssetEdits>();
		var terrain = AssetDatabase.GetInstance<TerrainAsset>(_terrainId)!;
		terrain.HeightScaleMeters = 123.0f;
		terrain.ResizeMaps(129, 128);
		persistence.RecordPendingTerrainTileStates(terrain.CaptureTileSnapshots(_terrainId));
		_projectService.CreateFolder("Assets", "Target");

		var movedPath = _projectService.MoveAssetSourceToFolder(_terrainPath, "Assets/Target");
		registry.InvalidateAssets([_terrainId]);
		if (gameplayReload)
		{
			registry.ClearCachedInstances();
		}

		Assert.That(AssetDatabase.GetInstance<TerrainAsset>(_terrainId), Is.SameAs(terrain));

		persistence.SaveDirtyTerrainAssets();
		var saved = TerrainAssetSerializer.Read(_projectService.GetAbsolutePath(movedPath), "Terrain");
		Assert.That(saved.HeightmapWidth, Is.EqualTo(129));
		Assert.That(saved.LayerMapWidth, Is.EqualTo(128));
		Assert.That(saved.HeightScaleMeters, Is.EqualTo(123.0f));

		// Once saved, a refresh loads it from disk again.
		registry.InvalidateAssets([_terrainId]);
		Assert.That(AssetDatabase.GetInstance<TerrainAsset>(_terrainId), Is.Not.SameAs(terrain));
	}

	/// <summary>Reopens the project with a registry that loads real terrains.</summary>
	private void UseRegistry(IAssetInstanceRegistry registry)
	{
		var projectRoot = _projectService.ProjectRootPath!;
		_projectService.CloseProject();
		AssetDatabase.SetInstanceRegistry(registry);
		_projectService = new EditorProjectService(_pipeline, registry);
		Assert.That(_projectService.OpenProject(projectRoot, out var error), Is.True, error);
	}

	private void AssertTerrainMovedTo(string relativePath)
	{
		Assert.That(_projectService.TryGetAsset(_terrainId, out var asset), Is.True);
		Assert.That(asset.RelativeSourcePath, Is.EqualTo(relativePath));
		var terrain = TerrainAssetSerializer.Read(_projectService.GetAbsolutePath(relativePath), "Terrain");
		Assert.That(terrain.TileCount, Is.EqualTo(1));
	}

	private string GetTilesDirectory(string relativePath)
	{
		return TerrainAssetSerializer.GetTilesDirectory(_projectService.GetAbsolutePath(relativePath));
	}
}
