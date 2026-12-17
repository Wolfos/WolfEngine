namespace WolfEngine.Rendering.UI;

/// <summary>
/// The UI frame the window shows, kept until a newer one replaces it. A frame with no new UI redraws this one rather
/// than presenting a cleared window: the render thread takes the newest pending UI frame, so while it waits for the
/// GPU it can take the next editor frame's UI too, and that next frame then finds nothing pending.
/// </summary>
internal sealed class HeldUiFrame
{
	private UiFrameData _frame = UiFrameData.Empty;

	// The commands as the producer published them. Viewport sentinels are resolved in place, so a frame drawn again
	// gets these back first and resolves against the outputs of the frame drawing it.
	private UiDrawCommand[] _publishedCommands = Array.Empty<UiDrawCommand>();

	public UiFrameData Current => _frame;

	/// <summary>
	/// Takes the provider's newest frame if there is one, otherwise restores the held frame's commands for another
	/// draw. Returns the frame to draw, with its viewport sentinels unresolved.
	/// </summary>
	public UiFrameData Advance(IUiFrameProvider provider)
	{
		ArgumentNullException.ThrowIfNull(provider);

		if (provider.TryConsumeLatest(out var latest))
		{
			Replace(latest);
		}
		else
		{
			Array.Copy(_publishedCommands, _frame.Commands, _frame.CommandCount);
		}

		return _frame;
	}

	private void Replace(UiFrameData frame)
	{
		_frame.Release();
		_frame = frame;

		var count = frame.CommandCount;
		if (_publishedCommands.Length < count)
		{
			_publishedCommands = new UiDrawCommand[Math.Max(count, _publishedCommands.Length * 2)];
		}

		Array.Copy(frame.Commands, _publishedCommands, count);
	}
}
