namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task TypeGameplayTextAsync(string text, CancellationToken cancellationToken) =>
		GetRunningEditor().TypeGameplayTextAsync(text, cancellationToken);
}
