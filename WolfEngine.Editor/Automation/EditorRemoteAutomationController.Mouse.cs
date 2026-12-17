using System.Diagnostics;
using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Input;

namespace WolfEngine.Editor.Automation;

/// <summary>What <c>move_mouse</c> or <c>scroll_mouse</c> sent to gameplay.</summary>
/// <param name="Steps">How many separate injections it took; one per editor frame or so for a timed move.</param>
/// <param name="Seconds">Real time from the first injection to the last.</param>
internal sealed record AutomationMouseInputResult(
	string Binding,
	float TotalX,
	float TotalY,
	int Steps,
	float Seconds);

/// <summary>The Play-mode camera the game renders from, and the gameplay cursor lock.</summary>
/// <param name="Yaw">Degrees around world up from +Z, positive towards +X.</param>
/// <param name="Pitch">Degrees, positive looking down.</param>
/// <param name="CursorLockRequested">Whether gameplay asked for the cursor to be locked.</param>
/// <param name="CursorLockAllowed">Whether the editor lets the lock take effect: Play mode running and not released with Escape.</param>
/// <param name="CursorLocked">Whether the lock is in effect.</param>
internal sealed record AutomationGameplayCameraResult(
	string Name,
	string EntityId,
	float X,
	float Y,
	float Z,
	float ForwardX,
	float ForwardY,
	float ForwardZ,
	float Yaw,
	float Pitch,
	float Fov,
	float NearPlane,
	float FarPlane,
	bool CursorLockRequested,
	bool CursorLockAllowed,
	bool CursorLocked);

/// <summary>Mouse input for Play mode, and the gameplay camera and cursor lock it drives.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private const float MouseMoveStepSeconds = 1.0f / 60.0f;

	private readonly CursorLockState _cursorLock;

	/// <summary>
	/// Moves the mouse by a total delta, in the pixels the platform reports, through the gameplay input system. With a
	/// duration the delta is spread over that much real time, one share per step, the way a hand drags the mouse.
	/// </summary>
	public async Task<AutomationMouseInputResult> MoveMouseAsync(
		Vector2 delta,
		float durationSeconds,
		CancellationToken cancellationToken)
	{
		if (float.IsFinite(delta.X) == false ||
		    float.IsFinite(delta.Y) == false)
		{
			throw new InvalidOperationException("The mouse delta must be finite.");
		}

		if (float.IsFinite(durationSeconds) == false || durationSeconds < 0.0f || durationSeconds > 60.0f)
		{
			throw new InvalidOperationException("The duration must be between 0 and 60 seconds.");
		}

		return await InjectRelativeAxisAsync(InputActionBinding.MouseDelta, delta, durationSeconds, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>Turns the mouse wheel by a total amount, in notches, as one or more wheel events in real time.</summary>
	public async Task<AutomationMouseInputResult> ScrollMouseAsync(
		Vector2 scroll,
		float durationSeconds,
		CancellationToken cancellationToken)
	{
		if (float.IsFinite(scroll.X) == false ||
		    float.IsFinite(scroll.Y) == false)
		{
			throw new InvalidOperationException("The scroll amount must be finite.");
		}

		if (float.IsFinite(durationSeconds) == false || durationSeconds < 0.0f || durationSeconds > 60.0f)
		{
			throw new InvalidOperationException("The duration must be between 0 and 60 seconds.");
		}

		return await InjectRelativeAxisAsync(InputActionBinding.MouseScroll, scroll, durationSeconds, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>Reads the camera the Play-mode game renders from, which is its first enabled camera, and the cursor lock.</summary>
	public Task<AutomationGameplayCameraResult> GetGameplayCameraAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.RuntimeScene is not { } runtimeScene)
			{
				throw new InvalidOperationException("The gameplay camera exists in Play mode. Call enter_play_mode first.");
			}

			var world = runtimeScene.World;
			foreach (var entry in world.View<Camera, WorldTransform>())
			{
				var entity = entry.Entity;
				var name = world.HasComponent<NameComponent>(entity)
					? world.GetComponent<NameComponent>(entity).Name
					: string.Empty;
				var transform = entry.Second.LocalToWorld;
				var forward = Vector3.TransformNormal(Vector3.UnitZ, transform);
				forward = forward.LengthSquared() > 1e-8f ? Vector3.Normalize(forward) : Vector3.UnitZ;
				var yaw = float.RadiansToDegrees(MathF.Atan2(forward.X, forward.Z));
				var pitch = float.RadiansToDegrees(MathF.Asin(Math.Clamp(-forward.Y, -1.0f, 1.0f)));
				var position = transform.Translation;
				var entityId = runtimeScene.EntityIds.TryGetValue(entity, out var id)
					? id.ToString("D")
					: string.Empty;

				return new AutomationGameplayCameraResult(
					name,
					entityId,
					position.X,
					position.Y,
					position.Z,
					forward.X,
					forward.Y,
					forward.Z,
					yaw,
					pitch,
					entry.First.Fov,
					entry.First.NearPlane,
					entry.First.FarPlane,
					_cursorLock.LockRequested,
					_cursorLock.HostAllowsLock,
					_cursorLock.IsLocked);
			}

			throw new InvalidOperationException("The Play-mode scene has no enabled Camera with a WorldTransform.");
		}, cancellationToken);

	private async Task<AutomationMouseInputResult> InjectRelativeAxisAsync(
		InputActionBinding binding,
		Vector2 total,
		float durationSeconds,
		CancellationToken cancellationToken)
	{
		var steps = Math.Max(1, (int)MathF.Ceiling(durationSeconds / MouseMoveStepSeconds));
		var stopwatch = Stopwatch.StartNew();
		var sent = Vector2.Zero;
		for (var step = 1; step <= steps; step++)
		{
			if (step > 1)
			{
				var due = TimeSpan.FromSeconds(durationSeconds * (step - 1) / (steps - 1));
				var wait = due - stopwatch.Elapsed;
				if (wait > TimeSpan.Zero)
				{
					await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
				}
			}

			// Each share is what the total says should have been sent by now, so rounding never drifts.
			var target = total * (step / (float)steps);
			var share = target - sent;
			sent = target;
			await Enqueue(() =>
			{
				if (_playSession.State != EditorPlayState.Playing)
				{
					throw new InvalidOperationException("Mouse input reaches gameplay only while Play mode is running.");
				}

				_inputFeed.SetAxis2D(binding, share);
				return true;
			}, cancellationToken).ConfigureAwait(false);
		}

		return new AutomationMouseInputResult(
			binding.ToString(),
			total.X,
			total.Y,
			steps,
			(float)stopwatch.Elapsed.TotalSeconds);
	}
}
