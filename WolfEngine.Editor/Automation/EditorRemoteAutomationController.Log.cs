namespace WolfEngine.Editor.Automation;

/// <summary>One entry of the editor's Log window.</summary>
/// <param name="Sequence">Its place in the log; pass the last one seen to read only newer entries.</param>
/// <param name="Kind">Info, Warning or Error.</param>
/// <param name="Details">The exception and its stack trace, for an error that has one.</param>
internal sealed record AutomationLogEntry(long Sequence, string Kind, string Message, string? Details);

/// <summary>Log automation: read what the Log window shows, including the details of gameplay exceptions.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private readonly UI.IEditorLogStore? _logStore;

	/// <summary>The log's entries after <paramref name="afterSequence"/>, oldest first, at most <paramref name="limit"/> of the newest.</summary>
	public Task<IReadOnlyList<AutomationLogEntry>> GetLogEntriesAsync(long afterSequence, int limit, CancellationToken cancellationToken) =>
		Enqueue<IReadOnlyList<AutomationLogEntry>>(() =>
		{
			if (_logStore is null)
			{
				throw new InvalidOperationException("The editor has no log buffer to read.");
			}

			return _logStore.GetSnapshot()
				.Where(entry => entry.Sequence > afterSequence)
				.TakeLast(Math.Max(1, limit))
				.Select(entry => new AutomationLogEntry(entry.Sequence, entry.Kind.ToString(), entry.Message, entry.Details))
				.ToList();
		}, cancellationToken);
}
