using WolfEngine.Input;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor;

/// <summary>
/// Decides when a gameplay cursor lock may take effect in the editor. Play mode allows it while the game runs. Pausing
/// or stopping Play mode releases the cursor, and so does Escape, the way Unity's editor does, so the editor stays
/// usable. A left click in the game view takes the cursor back. A new play session starts without a lock request.
/// </summary>
public sealed class PlayModeCursorLock
{
	private readonly CursorLockState _cursorLock;
	private readonly IEditorPlaySession _playSession;
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly object _sync = new();
	private bool _escapePressed;
	private bool _clickPressed;
	private bool _releasedByUser;
	private bool _wasPlaying;

	public PlayModeCursorLock(
		CursorLockState cursorLock,
		IInputSystem inputSystem,
		IEditorPlaySession playSession,
		EditorViewportStateBus viewportStateBus)
	{
		_cursorLock = cursorLock ?? throw new ArgumentNullException(nameof(cursorLock));
		_playSession = playSession ?? throw new ArgumentNullException(nameof(playSession));
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		ArgumentNullException.ThrowIfNull(inputSystem);

		_cursorLock.SetHostAllowsLock(false);
		inputSystem.RegisterButton(
			new InputAction("Editor Release Cursor", InputActionType.Button, [InputActionBinding.KeyEscape]),
			OnEscape);
		inputSystem.RegisterButton(
			new InputAction("Editor Capture Cursor", InputActionType.Button, [InputActionBinding.MouseButtonLeft]),
			OnClick);
	}

	/// <summary>Whether the user released the cursor with Escape during this play session and hasn't clicked back in.</summary>
	public bool ReleasedByUser
	{
		get
		{
			lock (_sync)
			{
				return _releasedByUser;
			}
		}
	}

	/// <summary>Editor thread, once per frame after input was processed: updates whether the lock may take effect.</summary>
	public void Update()
	{
		var playing = _playSession.State == EditorPlayState.Playing;
		bool allowed;
		lock (_sync)
		{
			if (playing && _wasPlaying == false)
			{
				_releasedByUser = false;
			}

			if (_escapePressed && _cursorLock.IsLocked)
			{
				_releasedByUser = true;
			}

			if (_clickPressed && _releasedByUser && _viewportStateBus.GetUiState(RenderViewId.Primary).PointerAvailable)
			{
				_releasedByUser = false;
			}

			_escapePressed = false;
			_clickPressed = false;
			allowed = playing && _releasedByUser == false;
		}

		if (_playSession.State == EditorPlayState.Edit)
		{
			_cursorLock.SetLockRequested(false);
		}

		_wasPlaying = _playSession.IsActive;
		_cursorLock.SetHostAllowsLock(allowed);
	}

	private void OnEscape(InputActionCallback<bool> callback)
	{
		if (callback.Value == false)
		{
			return;
		}

		lock (_sync)
		{
			_escapePressed = true;
		}
	}

	private void OnClick(InputActionCallback<bool> callback)
	{
		if (callback.Value == false)
		{
			return;
		}

		lock (_sync)
		{
			_clickPressed = true;
		}
	}
}
