namespace WolfEngine.Editor.Automation;

public sealed partial class EditorProcessController
{
	public Task TypeGameplayTextAsync(string text, CancellationToken cancellationToken) =>
		GetRunningEditor().TypeGameplayTextAsync(text, cancellationToken);
}
