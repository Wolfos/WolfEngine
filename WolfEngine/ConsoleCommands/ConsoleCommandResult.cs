namespace WolfEngine.ConsoleCommands;

/// <summary>What a console command printed, and whether it succeeded.</summary>
public sealed class ConsoleCommandResult
{
	private ConsoleCommandResult(bool succeeded, string output, Exception? exception)
	{
		Succeeded = succeeded;
		Output = output;
		Exception = exception;
	}

	/// <summary>False when the command was unknown, its arguments were wrong, or it failed.</summary>
	public bool Succeeded { get; }

	/// <summary>The text to show: the command's output, or the error. Can span several lines, and can be empty.</summary>
	public string Output { get; }

	/// <summary>The exception the command threw, if that is why it failed.</summary>
	public Exception? Exception { get; }

	/// <summary>The command worked. <paramref name="output"/> is shown, if there is any.</summary>
	public static ConsoleCommandResult Success(string output = "")
	{
		ArgumentNullException.ThrowIfNull(output);

		return new ConsoleCommandResult(true, output, null);
	}

	/// <summary>The command failed, for the reason in <paramref name="message"/>.</summary>
	public static ConsoleCommandResult Failure(string message)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(message);

		return new ConsoleCommandResult(false, message, null);
	}

	/// <summary>The command threw <paramref name="exception"/>.</summary>
	public static ConsoleCommandResult Failure(string message, Exception exception)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(message);
		ArgumentNullException.ThrowIfNull(exception);

		return new ConsoleCommandResult(false, message, exception);
	}
}
