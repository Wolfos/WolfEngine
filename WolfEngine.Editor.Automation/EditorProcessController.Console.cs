namespace WolfEngine.Editor.Automation;

public sealed partial class EditorProcessController
{
	public Task<AutomationConsoleCommandResult> RunConsoleCommandAsync(string command, CancellationToken cancellationToken) =>
		GetRunningEditor().RunConsoleCommandAsync(command, cancellationToken);
}
