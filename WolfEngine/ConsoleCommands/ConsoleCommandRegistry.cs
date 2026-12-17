using System.Text;

namespace WolfEngine.ConsoleCommands;

/// <summary>
/// The console commands that can be run, by name, and the parser that runs a typed line. The engine registers one as
/// a service, with the built-in <c>help</c> command. Hosts that show a console add their own, such as the editor's
/// <c>clear</c>.
/// </summary>
/// <remarks>
/// Registering returns a handle that removes exactly that command, so whoever registered a command also removes it.
/// A gameplay module's commands are registered and removed by the engine with the module's services, so a reloaded
/// gameplay assembly leaves no command of the old one behind. Registration is thread-safe; commands run on the thread
/// that calls <see cref="Execute"/>, which is the main thread in the editor.
/// </remarks>
public sealed class ConsoleCommandRegistry
{
	private readonly object _sync = new();
	private readonly Dictionary<string, ConsoleCommand> _commands = new(StringComparer.OrdinalIgnoreCase);
	private ConsoleCommand[]? _sorted;

	public ConsoleCommandRegistry()
	{
		Register(new HelpCommand());
	}

	/// <summary>Counts every register and remove, so a UI can tell when its cached list is stale.</summary>
	internal long Revision { get; private set; }

	/// <summary>Every registered command, sorted by name.</summary>
	public IReadOnlyList<ConsoleCommand> Commands
	{
		get
		{
			lock (_sync)
			{
				_sorted ??= _commands.Values
					.OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
					.ToArray();

				return _sorted;
			}
		}
	}

	/// <summary>
	/// Adds <paramref name="command"/>. Dispose the returned handle to remove it again; that removes only this command,
	/// even if another with the same name was registered after it was removed.
	/// </summary>
	/// <exception cref="ArgumentException">The name is empty or has whitespace or quotes, or the parameters are invalid.</exception>
	/// <exception cref="InvalidOperationException">A command with that name is already registered.</exception>
	internal IDisposable Register(ConsoleCommand command)
	{
		ArgumentNullException.ThrowIfNull(command);
		var name = command.Name;
		Validate(command, name);

		lock (_sync)
		{
			if (_commands.TryGetValue(name, out var existing))
			{
				throw new InvalidOperationException(
					$"Console command '{name}' is already registered by {existing.GetType().FullName}.");
			}

			_commands.Add(name, command);
			_sorted = null;
			Revision++;
		}

		return new Registration(this, name, command);
	}

	/// <summary>The command called <paramref name="name"/>, ignoring case.</summary>
	public bool TryGet(string name, out ConsoleCommand command)
	{
		ArgumentNullException.ThrowIfNull(name);

		lock (_sync)
		{
			return _commands.TryGetValue(name, out command!);
		}
	}

	/// <summary>
	/// Parses <paramref name="line"/> as a command name and its arguments, checks them against the command's parameters
	/// and runs it against <paramref name="target"/>. Never throws for a bad line or a failing command; the result says
	/// what went wrong.
	/// </summary>
	internal ConsoleCommandResult Execute(string line, ConsoleCommandTarget target)
	{
		ArgumentNullException.ThrowIfNull(line);
		ArgumentNullException.ThrowIfNull(target.Services);

		if (TryTokenize(line, out var tokens, out var tokenizeError) == false)
		{
			return ConsoleCommandResult.Failure(tokenizeError);
		}

		if (tokens.Count == 0)
		{
			return ConsoleCommandResult.Failure("Type a command. Type 'help' to list them.");
		}

		var name = tokens[0];
		if (TryGet(name, out var command) == false)
		{
			return ConsoleCommandResult.Failure($"Unknown command '{name}'. Type 'help' to list the commands.");
		}

		var argumentTokens = tokens.GetRange(1, tokens.Count - 1);
		if (TryBindArguments(command, argumentTokens, out var arguments, out var bindError) == false)
		{
			return ConsoleCommandResult.Failure($"{bindError}{Environment.NewLine}Usage: {command.Usage}");
		}

		var context = new ConsoleCommandContext(this, target, arguments);
		try
		{
			return command.Execute(context) ?? ConsoleCommandResult.Success();
		}
		catch (ConsoleCommandException exception)
		{
			return ConsoleCommandResult.Failure(exception.Message);
		}
		catch (Exception exception)
		{
			return ConsoleCommandResult.Failure($"'{command.Name}' failed: {exception.Message}", exception);
		}
	}

	/// <summary>
	/// The names of the commands that start with <paramref name="prefix"/>, ignoring case, sorted. Used for tab
	/// completion of the first word.
	/// </summary>
	internal IReadOnlyList<string> CompleteName(string prefix)
	{
		ArgumentNullException.ThrowIfNull(prefix);

		var matches = new List<string>();
		foreach (var command in Commands)
		{
			if (command.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			{
				matches.Add(command.Name);
			}
		}

		return matches;
	}

	/// <summary>
	/// Splits a line into words at whitespace. Double quotes group words into one, and <c>\"</c> inside quotes is a
	/// quote.
	/// </summary>
	internal static bool TryTokenize(string line, out List<string> tokens, out string error)
	{
		ArgumentNullException.ThrowIfNull(line);

		tokens = new List<string>();
		error = string.Empty;
		var current = new StringBuilder();
		var inQuotes = false;
		var hasToken = false;
		for (var index = 0; index < line.Length; index++)
		{
			var character = line[index];
			if (inQuotes)
			{
				if (character == '\\' &&
				    index + 1 < line.Length &&
				    line[index + 1] == '"')
				{
					current.Append('"');
					index++;
				}
				else if (character == '"')
				{
					inQuotes = false;
				}
				else
				{
					current.Append(character);
				}

				continue;
			}

			if (character == '"')
			{
				inQuotes = true;
				hasToken = true;
			}
			else if (char.IsWhiteSpace(character))
			{
				if (hasToken)
				{
					tokens.Add(current.ToString());
					current.Clear();
					hasToken = false;
				}
			}
			else
			{
				current.Append(character);
				hasToken = true;
			}
		}

		if (inQuotes)
		{
			error = "A quote is not closed.";

			return false;
		}

		if (hasToken)
		{
			tokens.Add(current.ToString());
		}

		return true;
	}

	private static bool TryBindArguments(
		ConsoleCommand command,
		List<string> tokens,
		out ConsoleArguments arguments,
		out string error)
	{
		var parameters = command.Parameters;
		var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
		arguments = new ConsoleArguments(values, tokens);
		error = string.Empty;

		if (tokens.Count > parameters.Count)
		{
			error = parameters.Count == 0
				? $"'{command.Name}' takes no arguments."
				: $"'{command.Name}' takes at most {parameters.Count} argument{(parameters.Count == 1 ? "" : "s")}.";

			return false;
		}

		for (var index = 0; index < parameters.Count; index++)
		{
			var parameter = parameters[index];
			if (index >= tokens.Count)
			{
				if (parameter.IsOptional)
				{
					break;
				}

				error = $"Missing argument '{parameter.Name}'.";

				return false;
			}

			if (ConsoleArguments.TryParse(tokens[index], parameter.Kind, out var value) == false)
			{
				error = $"'{tokens[index]}' is not {DescribeKind(parameter.Kind)} for '{parameter.Name}'.";

				return false;
			}

			values[parameter.Name] = value;
		}

		return true;
	}

	internal static string DescribeKind(ConsoleArgumentKind kind)
	{
		return kind switch
		{
			ConsoleArgumentKind.Integer => "a whole number",
			ConsoleArgumentKind.Float => "a number",
			ConsoleArgumentKind.Boolean => "true or false",
			_ => "text"
		};
	}

	private static void Validate(ConsoleCommand command, string name)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			throw new ArgumentException($"Console command {command.GetType().FullName} has no name.", nameof(command));
		}

		foreach (var character in name)
		{
			if (char.IsWhiteSpace(character) ||
			    character == '"')
			{
				throw new ArgumentException($"Console command name '{name}' can't contain whitespace or quotes.", nameof(command));
			}
		}

		var parameters = command.Parameters ??
		                 throw new ArgumentException($"Console command '{name}' has null parameters.", nameof(command));
		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var sawOptional = false;
		foreach (var parameter in parameters)
		{
			if (parameter is null ||
			    string.IsNullOrWhiteSpace(parameter.Name))
			{
				throw new ArgumentException($"Console command '{name}' has a parameter without a name.", nameof(command));
			}

			if (names.Add(parameter.Name) == false)
			{
				throw new ArgumentException($"Console command '{name}' has two parameters called '{parameter.Name}'.", nameof(command));
			}

			if (parameter.IsOptional)
			{
				sawOptional = true;
			}
			else if (sawOptional)
			{
				throw new ArgumentException(
					$"Console command '{name}' has required parameter '{parameter.Name}' after an optional one.",
					nameof(command));
			}
		}
	}

	private void Unregister(string name, ConsoleCommand command)
	{
		lock (_sync)
		{
			if (_commands.TryGetValue(name, out var registered) == false ||
			    ReferenceEquals(registered, command) == false)
			{
				return;
			}

			_commands.Remove(name);
			_sorted = null;
			Revision++;
		}
	}

	private sealed class Registration : IDisposable
	{
		private ConsoleCommandRegistry? _registry;
		private readonly string _name;
		private readonly ConsoleCommand _command;

		public Registration(ConsoleCommandRegistry registry, string name, ConsoleCommand command)
		{
			_registry = registry;
			_name = name;
			_command = command;
		}

		public void Dispose()
		{
			var registry = Interlocked.Exchange(ref _registry, null);
			registry?.Unregister(_name, _command);
		}
	}

	/// <summary><c>help</c> lists every command; <c>help &lt;command&gt;</c> describes one and its arguments.</summary>
	private sealed class HelpCommand : ConsoleCommand
	{
		public override string Name => "help";

		public override string Help => "Lists the commands, or describes one.";

		public override IReadOnlyList<ConsoleCommandParameter> Parameters { get; } =
		[
			new("command", ConsoleArgumentKind.Text, "The command to describe.", IsOptional: true)
		];

		public override ConsoleCommandResult Execute(ConsoleCommandContext context)
		{
			if (context.Arguments.Has("command"))
			{
				return Describe(context.Registry, context.Arguments.GetText("command"));
			}

			var commands = context.Registry.Commands;
			var width = 0;
			foreach (var command in commands)
			{
				width = Math.Max(width, command.Usage.Length);
			}

			var output = new StringBuilder();
			foreach (var command in commands)
			{
				output.Append(command.Usage.PadRight(width + 2));
				output.AppendLine(command.Help);
			}

			if (context.World is null)
			{
				output.AppendLine("Gameplay commands are added while the game runs in Play mode.");
			}

			return ConsoleCommandResult.Success(output.ToString().TrimEnd());
		}

		private static ConsoleCommandResult Describe(ConsoleCommandRegistry registry, string name)
		{
			if (registry.TryGet(name, out var command) == false)
			{
				return ConsoleCommandResult.Failure($"Unknown command '{name}'.");
			}

			var output = new StringBuilder();
			output.AppendLine(command.Usage);
			output.AppendLine(command.Help);
			foreach (var parameter in command.Parameters)
			{
				output.Append("  ");
				output.Append(parameter.Name);
				output.Append(" (");
				output.Append(DescribeKind(parameter.Kind));
				if (parameter.IsOptional)
				{
					output.Append(", optional");
				}

				output.Append(')');
				if (string.IsNullOrWhiteSpace(parameter.Help) == false)
				{
					output.Append(": ");
					output.Append(parameter.Help);
				}

				output.AppendLine();
			}

			return ConsoleCommandResult.Success(output.ToString().TrimEnd());
		}
	}
}
