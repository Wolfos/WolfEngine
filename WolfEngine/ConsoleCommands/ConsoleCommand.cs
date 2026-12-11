namespace WolfEngine.ConsoleCommands;

/// <summary>
/// A command typed into the console, such as <c>time 7.5</c>. Subclass it, or call <see cref="Create"/> for a command
/// that is only a handler, and add it to a <see cref="ConsoleCommandRegistry"/>.
/// </summary>
/// <remarks>
/// <para>
/// Engine code registers commands with <see cref="ConsoleCommandRegistry.Register"/>. Gameplay code registers them as
/// services with <see cref="ConsoleCommandServiceCollectionExtensions.AddConsoleCommand{TCommand}"/>, so a command
/// takes gameplay and engine services as constructor parameters. The host registers a gameplay module's commands when
/// its services are created and removes them when they are disposed: when Play mode stops and before a rebuilt
/// gameplay assembly is loaded. Gameplay commands therefore exist only while the game runs.
/// </para>
/// <para>
/// The registry parses and checks the arguments against <see cref="Parameters"/> before <see cref="Execute"/> runs, so
/// the handler reads typed values from <see cref="ConsoleCommandContext.Arguments"/>. Commands run on the main thread,
/// between frames.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class TimeCommand(GameClock clock) : ConsoleCommand
/// {
/// 	public override string Name => "time";
/// 	public override string Help => "Sets the hour of the day.";
/// 	public override IReadOnlyList&lt;ConsoleCommandParameter&gt; Parameters { get; } =
/// 	[
/// 		new("hour", ConsoleArgumentKind.Float, "Hours since midnight, 0 to 24.")
/// 	];
///
/// 	public override ConsoleCommandResult Execute(ConsoleCommandContext context)
/// 	{
/// 		clock.SetHours(context.Arguments.GetFloat("hour"));
///
/// 		return ConsoleCommandResult.Success($"Time is {clock.Now}.");
/// 	}
/// }
///
/// // In IGameplayModule.ConfigureServices:
/// services.AddConsoleCommand&lt;TimeCommand&gt;();
/// </code>
/// </example>
public abstract class ConsoleCommand
{
	/// <summary>
	/// What is typed to run the command. Names are matched ignoring case, must be unique in a registry, and can't contain
	/// whitespace or quotes.
	/// </summary>
	public abstract string Name { get; }

	/// <summary>One line on what the command does, shown by <c>help</c>.</summary>
	public abstract string Help { get; }

	/// <summary>
	/// The arguments, in the order they are typed. Optional parameters must come after the required ones.
	/// </summary>
	public virtual IReadOnlyList<ConsoleCommandParameter> Parameters => Array.Empty<ConsoleCommandParameter>();

	/// <summary>
	/// Runs the command with arguments that already match <see cref="Parameters"/>. Return
	/// <see cref="ConsoleCommandResult.Failure"/> for an error the user should see. An exception is reported as a
	/// failure too, with its message.
	/// </summary>
	public abstract ConsoleCommandResult Execute(ConsoleCommandContext context);

	/// <summary>How to type the command, such as <c>time &lt;hour&gt;</c>, with optional parameters in brackets.</summary>
	public string Usage
	{
		get
		{
			var parameters = Parameters;
			if (parameters.Count == 0)
			{
				return Name;
			}

			var parts = new string[parameters.Count + 1];
			parts[0] = Name;
			for (var index = 0; index < parameters.Count; index++)
			{
				var parameter = parameters[index];
				parts[index + 1] = parameter.IsOptional
					? $"[{parameter.Name}]"
					: $"<{parameter.Name}>";
			}

			return string.Join(' ', parts);
		}
	}

	/// <summary>A command whose work is <paramref name="handler"/>, for commands that need no class of their own.</summary>
	public static ConsoleCommand Create(
		string name,
		string help,
		Func<ConsoleCommandContext, ConsoleCommandResult> handler,
		params ConsoleCommandParameter[] parameters)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(help);
		ArgumentNullException.ThrowIfNull(handler);
		ArgumentNullException.ThrowIfNull(parameters);

		return new DelegateConsoleCommand(name, help, handler, parameters);
	}

	private sealed class DelegateConsoleCommand : ConsoleCommand
	{
		private readonly string _name;
		private readonly string _help;
		private readonly Func<ConsoleCommandContext, ConsoleCommandResult> _handler;
		private readonly ConsoleCommandParameter[] _parameters;

		public DelegateConsoleCommand(
			string name,
			string help,
			Func<ConsoleCommandContext, ConsoleCommandResult> handler,
			ConsoleCommandParameter[] parameters)
		{
			_name = name;
			_help = help;
			_handler = handler;
			_parameters = parameters.ToArray();
		}

		public override string Name => _name;

		public override string Help => _help;

		public override IReadOnlyList<ConsoleCommandParameter> Parameters => _parameters;

		public override ConsoleCommandResult Execute(ConsoleCommandContext context) => _handler(context);
	}
}

/// <summary>The type an argument is parsed as.</summary>
public enum ConsoleArgumentKind
{
	/// <summary>Any text. Quote it to include spaces: <c>say "hello there"</c>.</summary>
	Text,

	/// <summary>A whole number, such as <c>3</c> or <c>-12</c>.</summary>
	Integer,

	/// <summary>A number with an optional fraction, with a dot as the decimal separator, such as <c>7.5</c>.</summary>
	Float,

	/// <summary><c>true</c>, <c>false</c>, <c>on</c>, <c>off</c>, <c>1</c> or <c>0</c>.</summary>
	Boolean
}

/// <summary>One argument of a <see cref="ConsoleCommand"/>.</summary>
/// <param name="Name">The name <c>help</c> shows and <see cref="ConsoleArguments"/> looks the value up by.</param>
/// <param name="Kind">What the typed text is parsed as.</param>
/// <param name="Help">What the argument means, shown by <c>help &lt;command&gt;</c>.</param>
/// <param name="IsOptional">Whether it may be left out. Optional parameters come after the required ones.</param>
public sealed record ConsoleCommandParameter(
	string Name,
	ConsoleArgumentKind Kind,
	string Help = "",
	bool IsOptional = false);
