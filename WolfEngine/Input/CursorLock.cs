namespace WolfEngine.Input;

/// <summary>
/// Lets gameplay hide the mouse cursor and lock it in place, for mouse look. While the cursor is locked the platform
/// keeps reporting <see cref="InputActionBinding.MouseDelta"/>, but the pointer itself stays put and is hidden.
/// </summary>
/// <remarks>
/// Gameplay only asks; the host decides whether the lock may take effect. A built game allows it while it runs. In the
/// editor, Play mode allows it while the game runs, and releases it when Play mode pauses or stops, or when the user
/// presses Escape, so the editor stays usable. A click in the game view takes it back.
/// </remarks>
public interface ICursorLockService
{
	/// <summary>Whether gameplay asked for the cursor to be locked.</summary>
	bool LockRequested { get; }

	/// <summary>
	/// Whether the cursor is locked now: gameplay asked for it and the host allows it. Gate mouse look on this, so moving
	/// the mouse over an editor panel or a menu does not turn the camera.
	/// </summary>
	bool IsLocked { get; }

	/// <summary>Asks for the cursor to be locked and hidden, or released. Safe to call every frame and from any thread.</summary>
	void SetLockRequested(bool locked);
}

/// <summary>
/// The shared cursor lock state: what gameplay asked for, what the host allows, and so what the platform applies. The
/// platform input handler reads <see cref="IsLocked"/> on its own thread each time it processes window events.
/// </summary>
internal sealed class CursorLockState : ICursorLockService
{
	private volatile bool _lockRequested;
	private volatile bool _hostAllowsLock = true;

	public bool LockRequested => _lockRequested;

	/// <summary>Whether the host lets the lock take effect. A built game leaves this on; the editor turns it off outside running Play mode.</summary>
	public bool HostAllowsLock => _hostAllowsLock;

	public bool IsLocked => _lockRequested && _hostAllowsLock;

	public void SetLockRequested(bool locked)
	{
		_lockRequested = locked;
	}

	/// <summary>Host: allows or forbids the lock, whatever gameplay asks.</summary>
	public void SetHostAllowsLock(bool allowed)
	{
		_hostAllowsLock = allowed;
	}
}
