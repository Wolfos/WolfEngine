using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Input;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor;

[EditorOnly]
internal struct EditorCameraMover : IEntityComponent
{
	public RenderViewId View;
	public float MoveSpeed;
	public float LookSensitivity;
	public float Yaw;
	public float Pitch;
	public bool Initialized;
}

internal class EditorCameraSystem: IUpdate
{
	/// <summary>Speed multiplier the moment the speed boost key is pressed.</summary>
	public const float BoostStartMultiplier = 2.0f;

	/// <summary>Speed multiplier reached after holding the speed boost key for <see cref="BoostRampEndSeconds"/>.</summary>
	public const float BoostMaxMultiplier = 15.0f;

	/// <summary>How long the speed boost key is held before the speed starts ramping up.</summary>
	public const float BoostRampStartSeconds = 1.0f;

	/// <summary>How long the speed boost key is held before the speed reaches <see cref="BoostMaxMultiplier"/>.</summary>
	public const float BoostRampEndSeconds = 10.0f;

	/// <summary>How far the camera can look up or down, in radians: just short of straight up or down.</summary>
	public const float MaxPitch = 1.55f;

	private readonly IInputSystem _inputSystem;
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly object _inputSync = new();
	private readonly Dictionary<RenderViewId, CameraPose> _cameraPoses = new();
	private bool _moveForwardHeld;
	private bool _moveBackHeld;
	private bool _moveLeftHeld;
	private bool _moveRightHeld;
	private bool _moveUpHeld;
	private bool _moveDownHeld;
	private bool _speedBoost;
	private bool _isLooking;
	private Vector2 _lookDelta;
	private RenderViewId _activeInputView = RenderViewId.None;
	private Vector2 _frameLookDelta;
	private Vector3 _frameMoveInput;
	private float _speedBoostHeldSeconds;
	private float _frameSpeedMultiplier = 1.0f;

	private readonly record struct CameraPose(World World, Entity Entity, Vector3 Position, Vector3 Forward);

	public EditorCameraSystem(IInputSystem inputSystem, EditorViewportStateBus viewportStateBus)
	{
		_inputSystem = inputSystem;
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));

		inputSystem.RegisterButton(NewAction("MoveForward", InputActionBinding.KeyW), OnMoveForward);
		inputSystem.RegisterButton(NewAction("MoveBack", InputActionBinding.KeyS), OnMoveBack);
		inputSystem.RegisterButton(NewAction("MoveLeft", InputActionBinding.KeyA), OnMoveLeft);
		inputSystem.RegisterButton(NewAction("MoveRight", InputActionBinding.KeyD), OnMoveRight);
		inputSystem.RegisterButton(NewAction("MoveUp", InputActionBinding.KeyE), OnMoveUp);
		inputSystem.RegisterButton(NewAction("MoveDown", InputActionBinding.KeyQ), OnMoveDown);
		inputSystem.RegisterButton(NewAction("SpeedBoost", InputActionBinding.KeyLeftShift), OnSpeedUp);
		inputSystem.RegisterButton(NewAction("LookEnable", InputActionBinding.MouseButtonRight), OnLookButton);
		inputSystem.RegisterAxis2D(NewAxis2DAction("LookDelta", InputActionBinding.MouseDelta), OnLookDelta);
	}

	private static InputAction NewAction(string name, InputActionBinding binding)
	{
		return new InputAction
		{
			Name = name,
			Type = InputActionType.Button,
			Bindings = new[] { binding }
		};
	}

	private static InputAction NewAxis2DAction(string name, InputActionBinding binding)
	{
		return new InputAction
		{
			Name = name,
			Type = InputActionType.Axis2D,
			Bindings = new[] { binding }
		};
	}

	private void OnMoveForward(InputActionCallback<bool> callback) { lock (_inputSync) _moveForwardHeld = callback.Value; }
	private void OnMoveLeft(InputActionCallback<bool> callback) { lock (_inputSync) _moveLeftHeld = callback.Value; }
	private void OnMoveRight(InputActionCallback<bool> callback) { lock (_inputSync) _moveRightHeld = callback.Value; }
	private void OnMoveBack(InputActionCallback<bool> callback) { lock (_inputSync) _moveBackHeld = callback.Value; }
	private void OnMoveUp(InputActionCallback<bool> callback) { lock (_inputSync) _moveUpHeld = callback.Value; }
	private void OnMoveDown(InputActionCallback<bool> callback) { lock (_inputSync) _moveDownHeld = callback.Value; }
	private void OnSpeedUp(InputActionCallback<bool> callback) { lock (_inputSync) _speedBoost = callback.Value; }
	private void OnLookButton(InputActionCallback<bool> callback) { lock (_inputSync) _isLooking = callback.Value; }

	private void OnLookDelta(InputActionCallback<Vector2> callback)
	{
		lock (_inputSync)
		{
			if (_isLooking)
			{
				_lookDelta += callback.Value;
			}
		}
	}

	/// <summary>Routes this frame's input once before the world manager visits any editor worlds.</summary>
	/// <param name="deltaTime">Seconds since the previous frame, used to time how long the speed boost is held.</param>
	public void BeginFrame(float deltaTime)
	{
		bool looking;
		lock (_inputSync) looking = _isLooking;

		var inputView = RenderViewId.None;
		if (looking && !_viewportStateBus.IsGizmoDragging())
		{
			foreach (var view in _viewportStateBus.GetViews())
			{
				var state = _viewportStateBus.GetUiState(view);
				if (state.Visible && state.RightMousePressStartedHere)
				{
					inputView = view;
					if (state.Focused) break;
				}
			}
		}

		lock (_inputSync)
		{
			_frameLookDelta = inputView.IsValid ? _lookDelta : Vector2.Zero;
			_lookDelta = Vector2.Zero;
			_frameMoveInput = inputView.IsValid ? GetMoveInput() : Vector3.Zero;
			_activeInputView = inputView;

			// The boost only builds up while it moves a viewport camera; releasing shift or the
			// right mouse button starts it over.
			if (inputView.IsValid &&
			    _speedBoost)
			{
				_speedBoostHeldSeconds += deltaTime;
				_frameSpeedMultiplier = GetSpeedBoostMultiplier(_speedBoostHeldSeconds);
			}
			else
			{
				_speedBoostHeldSeconds = 0.0f;
				_frameSpeedMultiplier = 1.0f;
			}
		}
	}

	public void Update(float deltaTime, World world)
	{
		foreach (var entry in world.View<LocalTransform, EditorCameraMover>())
		{
			ref var transform = ref entry.First;
			ref var mover = ref entry.Second;
			var view = mover.View.IsValid ? mover.View : RenderViewId.Primary;
			var viewportControlActive = view == _activeInputView;

			EnsureDefaults(ref mover);
			EnsureOrientationFromTransform(ref mover, transform);

			if (viewportControlActive && _frameLookDelta != Vector2.Zero)
			{
				mover.Yaw += _frameLookDelta.X * mover.LookSensitivity;
				mover.Pitch += _frameLookDelta.Y * mover.LookSensitivity;
				mover.Pitch = Math.Clamp(mover.Pitch, -MaxPitch, MaxPitch);
			}

			var rotation = GetRotation(mover.Yaw, mover.Pitch);
			world.SetLocalRotation(entry.Entity, rotation);

			var forward = Vector3.Transform(Vector3.UnitZ, rotation);
			var right = Vector3.Transform(Vector3.UnitX, rotation);
			var up = Vector3.Transform(Vector3.UnitY, rotation);

			var moveInput = viewportControlActive ? _frameMoveInput : Vector3.Zero;
			var move = right * moveInput.X + up * moveInput.Y + forward * moveInput.Z;
			var speed = mover.MoveSpeed * _frameSpeedMultiplier;

			world.Translate(entry.Entity, move * speed * deltaTime, true);
			_cameraPoses[view] = new CameraPose(world, entry.Entity, transform.LocalPosition, forward);
		}
	}

	public bool TryGetCameraPose(out Vector3 position, out Vector3 forward) =>
		TryGetCameraPose(RenderViewId.Primary, out position, out forward);

	public bool TryGetCameraPose(RenderViewId view, out Vector3 position, out Vector3 forward)
	{
		if (_cameraPoses.TryGetValue(view, out var pose) && pose.World.IsAlive(pose.Entity))
		{
			position = pose.Position;
			forward = pose.Forward;
			return true;
		}
		position = default;
		forward = Vector3.UnitZ;
		return false;
	}

	/// <param name="lens">Optional field of view and clip planes for the view's camera; unset values are kept.</param>
	public bool TrySetCameraPose(RenderViewId view, Vector3 position, Vector3 target, EditorCameraLens lens = default)
	{
		var direction = target - position;
		if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) ||
		    !float.IsFinite(direction.X) || !float.IsFinite(direction.Y) || !float.IsFinite(direction.Z) ||
		    direction.LengthSquared() < 1e-8f)
			throw new ArgumentException("Camera position and target must be finite and distinct.");
		if (!_cameraPoses.TryGetValue(view, out var pose) || !pose.World.IsAlive(pose.Entity)) return false;
		var forward = Vector3.Normalize(direction);
		var up = MathF.Abs(Vector3.Dot(forward, Vector3.UnitY)) > 0.999f ? Vector3.UnitZ : Vector3.UnitY;
		var right = Vector3.Normalize(Vector3.Cross(up, forward));
		up = Vector3.Cross(forward, right);
		var rotation = new Matrix4x4(right.X, right.Y, right.Z, 0, up.X, up.Y, up.Z, 0,
			forward.X, forward.Y, forward.Z, 0, 0, 0, 0, 1);
		pose.World.SetLocalPosition(pose.Entity, position);
		pose.World.SetLocalRotation(pose.Entity, Quaternion.CreateFromRotationMatrix(rotation));
		pose.World.GetComponent<EditorCameraMover>(pose.Entity).Initialized = false;
		if (pose.World.HasComponent<Camera>(pose.Entity))
		{
			lens.ApplyTo(ref pose.World.GetComponent<Camera>(pose.Entity));
		}

		_cameraPoses[view] = new CameraPose(pose.World, pose.Entity, position, forward);
		return true;
	}

	public WorldTag GetTag() => WorldTag.Editor;

	/// <summary>
	/// The move speed multiplier after holding the speed boost key for <paramref name="heldSeconds"/>: it holds at
	/// <see cref="BoostStartMultiplier"/> for <see cref="BoostRampStartSeconds"/>, then rises linearly to
	/// <see cref="BoostMaxMultiplier"/> at <see cref="BoostRampEndSeconds"/> and stays there.
	/// </summary>
	public static float GetSpeedBoostMultiplier(float heldSeconds)
	{
		var rampProgress = (heldSeconds - BoostRampStartSeconds) / (BoostRampEndSeconds - BoostRampStartSeconds);
		rampProgress = Math.Clamp(rampProgress, 0.0f, 1.0f);

		return BoostStartMultiplier + (BoostMaxMultiplier - BoostStartMultiplier) * rampProgress;
	}

	private Vector3 GetMoveInput()
	{
		return new Vector3(
			(_moveRightHeld ? 1.0f : 0.0f) - (_moveLeftHeld ? 1.0f : 0.0f),
			(_moveUpHeld ? 1.0f : 0.0f) - (_moveDownHeld ? 1.0f : 0.0f),
			(_moveForwardHeld ? 1.0f : 0.0f) - (_moveBackHeld ? 1.0f : 0.0f));
	}

	private static void EnsureDefaults(ref EditorCameraMover mover)
	{
		if (mover.MoveSpeed <= 0.0f)
		{
			mover.MoveSpeed = 5.0f;
		}

		if (mover.LookSensitivity <= 0.0f)
		{
			mover.LookSensitivity = 0.0025f;
		}
	}

	private static void EnsureOrientationFromTransform(ref EditorCameraMover mover, LocalTransform localTransform)
	{
		if (mover.Initialized)
		{
			return;
		}

		if (TryGetYawPitch(localTransform.LocalRotation, out var yaw, out var pitch))
		{
			mover.Yaw = yaw;
			mover.Pitch = pitch;
		}

		mover.Initialized = true;
	}

	/// <summary>The yaw and pitch, in radians, that point the camera the way <paramref name="rotation"/> does.</summary>
	public static bool TryGetYawPitch(Quaternion rotation, out float yaw, out float pitch)
	{
		var forward = Vector3.Transform(Vector3.UnitZ, rotation);
		if (forward == Vector3.Zero ||
		    float.IsFinite(forward.LengthSquared()) == false)
		{
			yaw = 0.0f;
			pitch = 0.0f;
			return false;
		}

		forward = Vector3.Normalize(forward);
		yaw = MathF.Atan2(forward.X, forward.Z);
		pitch = -MathF.Asin(Math.Clamp(forward.Y, -1.0f, 1.0f));
		return true;
	}

	/// <summary>The camera rotation for a yaw and pitch, in radians, as the camera controls build it.</summary>
	public static Quaternion GetRotation(float yaw, float pitch)
	{
		return Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0.0f);
	}
}

/// <summary>
/// Lens overrides for an editor camera, so automation can match a gameplay camera's projection. Each unset value
/// keeps the camera's current one.
/// </summary>
internal readonly record struct EditorCameraLens(float? Fov, float? NearPlane, float? FarPlane)
{
	public void ApplyTo(ref Camera camera)
	{
		if (Fov is null &&
		    NearPlane is null &&
		    FarPlane is null)
		{
			return;
		}

		if (NearPlane is float nearPlane)
		{
			camera.NearPlane = nearPlane;
		}

		if (FarPlane is float farPlane)
		{
			camera.FarPlane = farPlane;
		}

		camera.SetPerspective(Fov ?? camera.Fov);
	}
}
