namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>
	/// Types committed text into the running game, the way the platform's text input does: it reaches a focused
	/// gameplay UI text field, and gameplay never sees it.
	/// </summary>
	public Task TypeGameplayTextAsync(string text, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.State != EditorPlayState.Playing)
			{
				throw new InvalidOperationException("Text input is only available while Play mode is running.");
			}

			_inputSystem.AddTextInput(text);
		}, cancellationToken);
}
