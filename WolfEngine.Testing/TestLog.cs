using WolfEngine.Logging;

namespace WolfEngine.Testing;

/// <summary>
/// The messages a <see cref="GameplayTestHost"/>'s gameplay and engine wrote to <see cref="ILogService"/>, in the order
/// they were written.
/// </summary>
public sealed class TestLog : ILogSink
{
	private readonly object _sync = new();
	private readonly List<string> _infos = [];
	private readonly List<string> _warnings = [];
	private readonly List<string> _errors = [];

	internal TestLog()
	{
	}

	/// <summary>The messages logged with <see cref="ILogService.Info"/>.</summary>
	public IReadOnlyList<string> Infos
	{
		get
		{
			lock (_sync)
			{
				return _infos.ToArray();
			}
		}
	}

	/// <summary>The messages logged with <see cref="ILogService.Warning"/>.</summary>
	public IReadOnlyList<string> Warnings
	{
		get
		{
			lock (_sync)
			{
				return _warnings.ToArray();
			}
		}
	}

	/// <summary>
	/// The messages logged with either <c>ILogService.Error</c> overload. For an error logged with an exception, it is the
	/// message without the exception.
	/// </summary>
	public IReadOnlyList<string> Errors
	{
		get
		{
			lock (_sync)
			{
				return _errors.ToArray();
			}
		}
	}

	/// <summary>Forgets every message logged so far.</summary>
	public void Clear()
	{
		lock (_sync)
		{
			_infos.Clear();
			_warnings.Clear();
			_errors.Clear();
		}
	}

	void ILogSink.Write(in LogEntry entry)
	{
		lock (_sync)
		{
			switch (entry.Kind)
			{
				case LogMessageKind.Warning:
					_warnings.Add(entry.Message);
					break;

				case LogMessageKind.Error:
					_errors.Add(entry.Message);
					break;

				default:
					_infos.Add(entry.Message);
					break;
			}
		}
	}
}
