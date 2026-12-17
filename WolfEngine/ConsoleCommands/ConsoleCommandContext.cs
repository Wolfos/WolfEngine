using System.Globalization;
using WolfEngine.ECS;

namespace WolfEngine.ConsoleCommands;

/// <summary>What a console command runs against: its arguments, the running game world and the services.</summary>
public sealed class ConsoleCommandContext
{
	internal ConsoleCommandContext(ConsoleCommandRegistry registry, ConsoleCommandTarget target, ConsoleArguments arguments)
	{
		Registry = registry;
		World = target.World;
		Services = target.Services;
		Arguments = arguments;
	}

	/// <summary>The registry the command was run from, to list or look up other commands.</summary>
	public ConsoleCommandRegistry Registry { get; }

	/// <summary>
	/// The running game's world: the Play-mode world in the editor. Null while the editor is in Edit mode; use
	/// <see cref="RequireWorld"/> in a command that needs it.
	/// </summary>
	public World? World { get; }

	/// <summary>
	/// The gameplay module's services, then the engine's, while the game runs; the engine's alone in Edit mode. Gameplay
	/// commands usually take what they need as constructor parameters instead.
	/// </summary>
	public IServiceProvider Services { get; }

	/// <summary>The typed arguments, parsed as the command's parameters describe.</summary>
	public ConsoleArguments Arguments { get; }

	/// <summary>The running game's world.</summary>
	/// <exception cref="ConsoleCommandException">The game isn't running, so there is no world.</exception>
	public World RequireWorld()
	{
		return World ?? throw new ConsoleCommandException("This command needs the running game. Enter Play mode first.");
	}
}

/// <summary>
/// What the host runs commands against, given to <see cref="ConsoleCommandRegistry.Execute"/>. The editor passes the
/// Play-mode world, or no world in Edit mode.
/// </summary>
/// <param name="World">The running game's world, or null when the game isn't running.</param>
/// <param name="Services">Resolves gameplay and engine services.</param>
internal readonly record struct ConsoleCommandTarget(World? World, IServiceProvider Services);

/// <summary>
/// A failure a command reports by throwing, such as from <see cref="ConsoleCommandContext.RequireWorld"/>. The console
/// shows its message only, without a stack trace.
/// </summary>
public sealed class ConsoleCommandException : Exception
{
	public ConsoleCommandException(string message)
		: base(message)
	{
	}
}

/// <summary>The parsed arguments of one console command, by parameter name.</summary>
public sealed class ConsoleArguments
{
	private readonly Dictionary<string, object> _values;

	internal ConsoleArguments(Dictionary<string, object> values, IReadOnlyList<string> tokens)
	{
		_values = values;
		Tokens = tokens;
	}

	/// <summary>The arguments as typed, unquoted, without the command name.</summary>
	public IReadOnlyList<string> Tokens { get; }

	/// <summary>Whether the argument was given. Required ones always are.</summary>
	public bool Has(string name)
	{
		return _values.ContainsKey(name);
	}

	/// <summary>A <see cref="ConsoleArgumentKind.Text"/> argument.</summary>
	public string GetText(string name)
	{
		return Get<string>(name);
	}

	/// <summary>An <see cref="ConsoleArgumentKind.Integer"/> argument.</summary>
	public int GetInteger(string name)
	{
		return Get<int>(name);
	}

	/// <summary>A <see cref="ConsoleArgumentKind.Float"/> argument.</summary>
	public float GetFloat(string name)
	{
		return Get<float>(name);
	}

	/// <summary>A <see cref="ConsoleArgumentKind.Boolean"/> argument.</summary>
	public bool GetBoolean(string name)
	{
		return Get<bool>(name);
	}

	/// <summary>An optional argument, or <paramref name="fallback"/> when it was left out.</summary>
	public T GetOrDefault<T>(string name, T fallback)
	{
		if (_values.ContainsKey(name) == false)
		{
			return fallback;
		}

		return Get<T>(name);
	}

	private T Get<T>(string name)
	{
		ArgumentNullException.ThrowIfNull(name);

		if (_values.TryGetValue(name, out var value) == false)
		{
			throw new InvalidOperationException($"Argument '{name}' was not given. Check Has(\"{name}\") for optional arguments.");
		}

		if (value is not T typed)
		{
			throw new InvalidOperationException($"Argument '{name}' is {value.GetType().Name}, not {typeof(T).Name}.");
		}

		return typed;
	}

	internal static bool TryParse(string token, ConsoleArgumentKind kind, out object value)
	{
		switch (kind)
		{
			case ConsoleArgumentKind.Text:
				value = token;

				return true;

			case ConsoleArgumentKind.Integer:
				var integerParsed = int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer);
				value = integer;

				return integerParsed;

			case ConsoleArgumentKind.Float:
				var floatParsed = float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number);
				value = number;

				return floatParsed && float.IsFinite(number);

			case ConsoleArgumentKind.Boolean:
				return TryParseBoolean(token, out value);

			default:
				value = token;

				return false;
		}
	}

	private static bool TryParseBoolean(string token, out object value)
	{
		switch (token.ToLowerInvariant())
		{
			case "true":
			case "on":
			case "1":
			case "yes":
				value = true;

				return true;

			case "false":
			case "off":
			case "0":
			case "no":
				value = false;

				return true;

			default:
				value = false;

				return false;
		}
	}
}
