using Microsoft.Extensions.DependencyInjection;
using WolfEngine.Audio;
using WolfEngine.ConsoleCommands;
using WolfEngine.Gameplay;
using WolfEngine.Logging;

namespace WolfEngine.Editor;

/// <summary>
/// The gameplay module's services for the current Play session. They are created when gameplay first binds to a
/// runtime world and kept across scene loads. <see cref="Release"/> disposes them when Play mode stops, and
/// <see cref="Acquire"/> replaces them when the gameplay assembly was reloaded, so no service outlives the assembly
/// its types come from. The module's console commands are added to the engine's <see cref="ConsoleCommandRegistry"/>
/// with its services and removed with them, so the console never runs a handler of an unloaded assembly.
/// </summary>
internal sealed class EditorGameplayServices
{
	private readonly IServiceProvider _engineServices;
	private GameplayServices? _current;
	private long _generation;

	public EditorGameplayServices(IServiceProvider engineServices)
	{
		_engineServices = engineServices ?? throw new ArgumentNullException(nameof(engineServices));
	}

	/// <summary>Whether a Play session's services exist.</summary>
	public bool IsActive => _current is not null;

	/// <summary>The current Play session's gameplay services, falling back to the engine's, or null outside Play mode.</summary>
	public IServiceProvider? Provider => _current?.Provider;

	/// <summary>
	/// The services of <paramref name="module"/>, loaded as gameplay assembly <paramref name="generation"/>. Returns the
	/// existing ones while the module and generation are unchanged; otherwise disposes those and creates new ones.
	/// </summary>
	public IServiceProvider Acquire(IGameplayModule module, long generation)
	{
		ArgumentNullException.ThrowIfNull(module);

		if (_current is not null &&
		    _generation == generation &&
		    ReferenceEquals(_current.Module, module))
		{
			return _current.Provider;
		}

		Release();

		_current = GameplayServices.Create(module, _engineServices);
		_generation = generation;
		RegisterConsoleCommands(_current);

		return _current.Provider;
	}

	/// <summary>Disposes the current services, if any. Call it once the gameplay systems using them are detached.</summary>
	public void Release()
	{
		var current = _current;
		_current = null;
		_generation = 0;

		// The layers hold selectors of the gameplay assembly, which may be unloaded next.
		if (current is not null)
		{
			_engineServices.GetService<MusicPlayer>()?.Clear();
		}

		current?.Dispose();
	}

	private void RegisterConsoleCommands(GameplayServices services)
	{
		if (_engineServices.GetService<ConsoleCommandRegistry>() is not { } registry)
		{
			return;
		}

		var errors = services.RegisterConsoleCommands(registry);
		if (errors.Count == 0)
		{
			return;
		}

		var log = _engineServices.GetService<ILogService>();
		foreach (var error in errors)
		{
			log?.Error(error);
		}
	}
}
