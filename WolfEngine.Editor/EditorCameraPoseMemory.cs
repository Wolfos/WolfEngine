using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor;

/// <summary>
/// Remembers where the editor camera was in each scene of each project, and puts it back when that scene opens
/// again, including the scene the editor reopens on startup. Poses are kept in <see cref="EditorPreferences"/> by
/// scene asset GUID, so an unsaved scene has none.
/// </summary>
internal sealed class EditorCameraPoseMemory
{
	private readonly IEditorProjectService _projectService;
	private readonly World _world;
	private readonly Entity _camera;
	private string? _sceneProjectPath;
	private Guid _sceneAssetId;

	public EditorCameraPoseMemory(IEditorProjectService projectService, World world, Entity camera)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_world = world ?? throw new ArgumentNullException(nameof(world));
		_camera = camera;
	}

	/// <summary>
	/// Call once a frame, outside editor operations. When the authoring scene is another scene than last time, keeps
	/// the camera's pose for the scene it leaves and moves the camera to where it was left in the scene it enters.
	/// </summary>
	/// <returns>Whether the camera was moved to a remembered pose.</returns>
	public bool Update(EditorScene authoringScene)
	{
		ArgumentNullException.ThrowIfNull(authoringScene);

		var projectPath = _projectService.HasOpenProject
			? _projectService.ProjectRootPath
			: null;
		var assetId = authoringScene.AssetId;
		if (assetId == _sceneAssetId &&
		    string.Equals(projectPath, _sceneProjectPath, StringComparison.Ordinal))
		{
			return false;
		}

		var rememberedOutgoing = TryRememberCurrentPose();
		_sceneProjectPath = projectPath;
		_sceneAssetId = assetId;
		var restored = TryRestorePose();

		if (rememberedOutgoing)
		{
			EditorPreferences.Save();
		}

		return restored;
	}

	/// <summary>Writes the camera's pose in the current scene to the preferences file, as the editor closes.</summary>
	public void Persist()
	{
		if (TryRememberCurrentPose())
		{
			EditorPreferences.Save();
		}
	}

	private bool TryRememberCurrentPose()
	{
		if (string.IsNullOrWhiteSpace(_sceneProjectPath) ||
		    _sceneAssetId == Guid.Empty ||
		    _world.IsAlive(_camera) == false)
		{
			return false;
		}

		var transform = _world.GetComponent<LocalTransform>(_camera);
		var position = transform.LocalPosition;
		if (IsFinite(position) == false ||
		    EditorCameraSystem.TryGetYawPitch(transform.LocalRotation, out var yaw, out var pitch) == false)
		{
			return false;
		}

		EditorPreferences.SetEditorCameraPose(
			_sceneProjectPath,
			_sceneAssetId,
			new EditorCameraPosePreference
			{
				Position = position,
				Yaw = yaw,
				Pitch = pitch
			});

		return true;
	}

	private bool TryRestorePose()
	{
		if (string.IsNullOrWhiteSpace(_sceneProjectPath) ||
		    _sceneAssetId == Guid.Empty ||
		    _world.IsAlive(_camera) == false)
		{
			return false;
		}

		var pose = EditorPreferences.GetEditorCameraPose(_sceneProjectPath, _sceneAssetId);
		if (pose is null ||
		    IsFinite(pose.Position) == false ||
		    float.IsFinite(pose.Yaw) == false ||
		    float.IsFinite(pose.Pitch) == false)
		{
			return false;
		}

		var pitch = Math.Clamp(pose.Pitch, -EditorCameraSystem.MaxPitch, EditorCameraSystem.MaxPitch);
		_world.SetLocalPosition(_camera, pose.Position);
		_world.SetLocalRotation(_camera, EditorCameraSystem.GetRotation(pose.Yaw, pitch));

		if (_world.HasComponent<EditorCameraMover>(_camera))
		{
			ref var mover = ref _world.GetComponent<EditorCameraMover>(_camera);
			mover.Yaw = pose.Yaw;
			mover.Pitch = pitch;
			mover.Initialized = true;
		}

		return true;
	}

	private static bool IsFinite(Vector3 value)
	{
		return float.IsFinite(value.X) &&
			float.IsFinite(value.Y) &&
			float.IsFinite(value.Z);
	}
}
