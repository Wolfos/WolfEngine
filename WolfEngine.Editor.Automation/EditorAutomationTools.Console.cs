using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "run_console_command"), Description("Run a console command as if it were typed into the editor's Console window, such as 'help' or 'time 7.5', and return whether it succeeded, its output or error, the Play state and every command that could be run. Gameplay commands exist only in Play mode, where they run against the Play-mode world. The command and its result appear in the Console window.")]
	public Task<AutomationConsoleCommandResult> RunConsoleCommand(
		[Description("The command line: the command name, then its arguments separated by spaces. Quote an argument that contains spaces.")] string command,
		CancellationToken cancellationToken = default) =>
		_controller.RunConsoleCommandAsync(command, cancellationToken);
}
