using WolfEngine.Input;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor;

/// <summary>
/// Decides when a gameplay cursor lock may take effect in the editor. Play mode allows it while the game runs. Pausing
/// or stopping Play mode releases the cursor, and so does Escape, the way Unity's editor does, so the editor stays
/// usable. A left click in the game view takes the cursor back. A new play session starts without a lock request.
/// </summary>
internal sealed class PlayModeCursorLock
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

	/// <summary>
	/// The pointer context gameplay gets this frame. The game view has the pointer while it is focused, hovered or
	/// holding a press, and also while the game has locked the cursor: then the editor's own pointer position means
	/// nothing, such as after Play was clicked in the toolbar, and gameplay owns the mouse. Without that, a held button
	/// was let go every frame while the pointer sat outside the view, so blocking with the right button ended as it began.
	/// </summary>
	public PointerInputContext CreatePointerContext(bool gameplayEnabled, in SceneViewportUiState viewport)
	{
		var locked = _cursorLock.IsLocked;

		return new PointerInputContext(
			gameplayEnabled,
			viewport.Visible && viewport.PointerAvailable,
			viewport.Visible && (viewport.Focused || viewport.PointerAvailable || viewport.PointerCaptured || locked),
			viewport.ImageMin,
			viewport.ImageMax - viewport.ImageMin);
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
