using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using NSubstitute;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

[TestFixture]
[NonParallelizable]
public sealed class EditorCameraPoseMemoryTests
{
	private const string ProjectPath = "/project";

	private string? _previousPreferencesPath;
	private string _preferencesDirectory = null!;
	private string _preferencesPath = null!;

	[SetUp]
	public void SetUpPreferences()
	{
		_previousPreferencesPath = Environment.GetEnvironmentVariable("WOLF_EDITOR_PREFERENCES_PATH");
		_preferencesDirectory = Path.Combine(Path.GetTempPath(), "WolfEngine.EditorCameraPose.Tests", Guid.NewGuid().ToString("N"));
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
	public void PoseLeftOnShutdown_IsRestoredWhenTheSceneReopensAfterRestart()
	{
		var sceneId = Guid.NewGuid();
		var (world, camera, memory) = CreateMemory(ProjectPath);
		memory.Update(CreateScene(sceneId));
		PlaceCamera(world, camera, new Vector3(12.0f, 3.0f, -40.0f), yaw: 1.2f, pitch: 0.3f);

		memory.Persist();
		ReloadPreferencesFromDisk();
		var (restartedWorld, restartedCamera, restartedMemory) = CreateMemory(ProjectPath);
		Assert.That(restartedMemory.Update(CreateScene(Guid.Empty)), Is.False, "The empty startup scene has no pose.");

		Assert.That(restartedMemory.Update(CreateScene(sceneId)), Is.True);

		var transform = restartedWorld.GetComponent<LocalTransform>(restartedCamera);
		var mover = restartedWorld.GetComponent<EditorCameraMover>(restartedCamera);
		Assert.That(transform.LocalPosition, Is.EqualTo(new Vector3(12.0f, 3.0f, -40.0f)));
		Assert.That(mover.Yaw, Is.EqualTo(1.2f).Within(1e-4f));
		Assert.That(mover.Pitch, Is.EqualTo(0.3f).Within(1e-4f));
		Assert.That(mover.Initialized, Is.True);
		Assert.That(EditorCameraSystem.TryGetYawPitch(transform.LocalRotation, out var yaw, out var pitch), Is.True);
		Assert.That(yaw, Is.EqualTo(1.2f).Within(1e-4f));
		Assert.That(pitch, Is.EqualTo(0.3f).Within(1e-4f));
	}

	[Test]
	public void SwitchingScenes_KeepsEachScenesPose()
	{
		var firstSceneId = Guid.NewGuid();
		var secondSceneId = Guid.NewGuid();
		var (world, camera, memory) = CreateMemory(ProjectPath);
		memory.Update(CreateScene(firstSceneId));
		PlaceCamera(world, camera, new Vector3(1.0f, 2.0f, 3.0f), yaw: 0.5f, pitch: 0.0f);

		Assert.That(memory.Update(CreateScene(secondSceneId)), Is.False, "The second scene has not been visited yet.");
		Assert.That(world.GetComponent<LocalTransform>(camera).LocalPosition, Is.EqualTo(new Vector3(1.0f, 2.0f, 3.0f)));
		PlaceCamera(world, camera, new Vector3(-5.0f, 0.0f, 9.0f), yaw: -0.5f, pitch: 0.2f);

		Assert.That(memory.Update(CreateScene(firstSceneId)), Is.True);
		Assert.That(world.GetComponent<LocalTransform>(camera).LocalPosition, Is.EqualTo(new Vector3(1.0f, 2.0f, 3.0f)));

		Assert.That(memory.Update(CreateScene(secondSceneId)), Is.True);
		Assert.That(world.GetComponent<LocalTransform>(camera).LocalPosition, Is.EqualTo(new Vector3(-5.0f, 0.0f, 9.0f)));
	}

	[Test]
	public void PosesAreKeptPerProject()
	{
		var sceneId = Guid.NewGuid();
		EditorPreferences.SetEditorCameraPose(
			"/other-project",
			sceneId,
			new EditorCameraPosePreference
			{
				Position = new Vector3(100.0f, 0.0f, 0.0f)
			});
		var (world, camera, memory) = CreateMemory(ProjectPath);

		Assert.That(memory.Update(CreateScene(sceneId)), Is.False);
		Assert.That(world.GetComponent<LocalTransform>(camera).LocalPosition, Is.EqualTo(Vector3.Zero));
	}

	[Test]
	public void UnsavedScene_IsNotRemembered()
	{
		var (world, camera, memory) = CreateMemory(ProjectPath);
		memory.Update(CreateScene(Guid.Empty));
		PlaceCamera(world, camera, new Vector3(4.0f, 5.0f, 6.0f), yaw: 0.0f, pitch: 0.0f);

		memory.Persist();

		Assert.That(File.Exists(_preferencesPath), Is.False);
		Assert.That(EditorPreferences.GetEditorCameraPose(ProjectPath, Guid.Empty), Is.Null);
	}

	private static (World World, Entity Camera, EditorCameraPoseMemory Memory) CreateMemory(string projectPath)
	{
		var projectService = Substitute.For<IEditorProjectService>();
		projectService.HasOpenProject.Returns(true);
		projectService.ProjectRootPath.Returns(projectPath);
		var world = new World(WorldTag.Editor);
		var camera = world.CreateEntity("Editor Camera", Matrix4x4.Identity);
		world.AddComponent(camera, new EditorCameraMover { View = RenderViewId.Primary });

		return (world, camera, new EditorCameraPoseMemory(projectService, world, camera));
	}

	private static EditorScene CreateScene(Guid assetId)
	{
		return new EditorScene
		{
			World = new World(WorldTag.Authoring),
			AssetId = assetId
		};
	}

	private static void PlaceCamera(World world, Entity camera, Vector3 position, float yaw, float pitch)
	{
		world.SetLocalPosition(camera, position);
		world.SetLocalRotation(camera, EditorCameraSystem.GetRotation(yaw, pitch));
	}

	private void ReloadPreferencesFromDisk()
	{
		var options = new JsonSerializerOptions
		{
			IncludeFields = true,
			Converters = { new JsonStringEnumConverter() }
		};
		_ = JsonSerializer.Deserialize<EditorPreferences>(File.ReadAllText(_preferencesPath), options);
	}
}
