namespace WolfEngine.Editor.Automation;

/// <summary>What one console command returned.</summary>
/// <param name="Command">The command as it was run.</param>
/// <param name="Succeeded">False when the command was unknown, its arguments were wrong, or it failed.</param>
/// <param name="Output">What the command printed, or the error.</param>
/// <param name="PlayState">The editor's Play state when the command ran: Edit, Playing or Paused.</param>
/// <param name="Commands">Every command that could be run at that moment, sorted.</param>
internal sealed record AutomationConsoleCommandResult(
	string Command,
	bool Succeeded,
	string Output,
	string PlayState,
	IReadOnlyList<string> Commands);

/// <summary>Console automation: run a command as if it were typed into the Console window.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private readonly EditorConsole _console;

	/// <summary>
	/// Runs <paramref name="command"/> through the editor console, between frames, and adds it and its result to the
	/// Console window's transcript.
	/// </summary>
	public Task<AutomationConsoleCommandResult> RunConsoleCommandAsync(string command, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			ArgumentNullException.ThrowIfNull(command);

			var result = _console.Execute(command);
			var commands = _console.Registry.Commands
				.Select(registered => registered.Name)
				.ToList();

			return new AutomationConsoleCommandResult(
				command.Trim(),
				result.Succeeded,
				result.Output,
				_playSession.State.ToString(),
				commands);
		}, cancellationToken);
}
