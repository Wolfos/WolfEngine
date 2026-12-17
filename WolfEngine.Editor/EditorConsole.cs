using WolfEngine.ConsoleCommands;
using WolfEngine.Logging;

namespace WolfEngine.Editor;

/// <summary>What a line of the console transcript is.</summary>
internal enum ConsoleTranscriptKind
{
	/// <summary>A command as it was typed.</summary>
	Command,

	/// <summary>What a command printed.</summary>
	Output,

	/// <summary>Why a command failed.</summary>
	Error
}

/// <summary>One entry of the console transcript.</summary>
internal readonly record struct ConsoleTranscriptEntry(long Sequence, ConsoleTranscriptKind Kind, string Text);

/// <summary>
/// The editor's console: runs typed commands from the engine's <see cref="ConsoleCommandRegistry"/> and keeps the
/// transcript and the typed-command history that the Console window shows. Automation runs commands through it too,
/// so they appear in the window.
/// </summary>
/// <remarks>
/// <para>
/// Commands run against the Play-mode world and the gameplay module's services while the game runs. In Edit mode they
/// get no world and only the engine's services. No command is refused because of the mode: gameplay commands exist only
/// while the game runs, and engine commands that need the game call <see cref="ConsoleCommandContext.RequireWorld"/>.
/// </para>
/// <para>Adds the <c>clear</c> command, which empties the transcript. Use it from the editor's main thread only.</para>
/// </remarks>
internal sealed class EditorConsole
{
	/// <summary>Transcript entries kept; older ones are dropped.</summary>
	public const int MaxTranscriptEntries = 2000;

	/// <summary>Typed commands kept for the up and down arrows.</summary>
	public const int MaxHistoryEntries = 200;

	private readonly ConsoleCommandRegistry _registry;
	private readonly IEditorPlaySession _playSession;
	private readonly EditorGameplayServices _gameplayServices;
	private readonly IServiceProvider _engineServices;
	private readonly ILogService? _log;
	private readonly List<ConsoleTranscriptEntry> _transcript = new();
	private readonly List<string> _history = new();
	private long _nextSequence;

	internal EditorConsole(
		ConsoleCommandRegistry registry,
		IEditorPlaySession playSession,
		EditorGameplayServices gameplayServices,
		IServiceProvider engineServices,
		ILogService? log)
	{
		_registry = registry ?? throw new ArgumentNullException(nameof(registry));
		_playSession = playSession ?? throw new ArgumentNullException(nameof(playSession));
		_gameplayServices = gameplayServices ?? throw new ArgumentNullException(nameof(gameplayServices));
		_engineServices = engineServices ?? throw new ArgumentNullException(nameof(engineServices));
		_log = log;
		_registry.Register(ConsoleCommand.Create(
			"clear",
			"Clears the console.",
			_ =>
			{
				Clear();

				return ConsoleCommandResult.Success();
			}));
	}

	/// <summary>The commands that can be run.</summary>
	public ConsoleCommandRegistry Registry => _registry;

	/// <summary>The commands run and what they returned, oldest first.</summary>
	public IReadOnlyList<ConsoleTranscriptEntry> Transcript => _transcript;

	/// <summary>Changes whenever the transcript does.</summary>
	public long Revision { get; private set; }

	/// <summary>The commands typed, oldest first, without repeats of the one before.</summary>
	public IReadOnlyList<string> History => _history;

	/// <summary>
	/// Runs <paramref name="line"/> and adds it and its result to the transcript. A command that threw is also logged
	/// with its stack trace.
	/// </summary>
	public ConsoleCommandResult Execute(string line)
	{
		ArgumentNullException.ThrowIfNull(line);

		var trimmed = line.Trim();
		if (trimmed.Length == 0)
		{
			return ConsoleCommandResult.Failure("Type a command. Type 'help' to list them.");
		}

		AddHistory(trimmed);
		Append(ConsoleTranscriptKind.Command, trimmed);

		var world = _playSession.RuntimeScene?.World;
		var services = _gameplayServices.Provider ?? _engineServices;
		var result = _registry.Execute(trimmed, new ConsoleCommandTarget(world, services));
		if (result.Succeeded == false &&
		    world is null &&
		    IsUnknownCommand(trimmed))
		{
			result = ConsoleCommandResult.Failure(
				$"{result.Output}{Environment.NewLine}Gameplay commands are only available while the game runs in Play mode.");
		}

		if (result.Exception is { } exception)
		{
			_log?.Error(result.Output, exception);
		}

		if (result.Output.Length > 0)
		{
			Append(result.Succeeded ? ConsoleTranscriptKind.Output : ConsoleTranscriptKind.Error, result.Output);
		}

		return result;
	}

	/// <summary>Adds text to the transcript without running anything, such as the names Tab completion matched.</summary>
	internal void AppendOutput(string text)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(text);

		Append(ConsoleTranscriptKind.Output, text);
	}

	/// <summary>Empties the transcript. The typed-command history is kept.</summary>
	public void Clear()
	{
		_transcript.Clear();
		Revision++;
	}

	private bool IsUnknownCommand(string line)
	{
		if (ConsoleCommandRegistry.TryTokenize(line, out var tokens, out _) == false ||
		    tokens.Count == 0)
		{
			return false;
		}

		return _registry.TryGet(tokens[0], out _) == false;
	}

	private void AddHistory(string line)
	{
		if (_history.Count > 0 &&
		    string.Equals(_history[^1], line, StringComparison.Ordinal))
		{
			return;
		}

		_history.Add(line);
		if (_history.Count > MaxHistoryEntries)
		{
			_history.RemoveAt(0);
		}
	}

	private void Append(ConsoleTranscriptKind kind, string text)
	{
		_transcript.Add(new ConsoleTranscriptEntry(_nextSequence++, kind, text));
		if (_transcript.Count > MaxTranscriptEntries)
		{
			_transcript.RemoveRange(0, _transcript.Count - MaxTranscriptEntries);
		}

		Revision++;
	}
}
