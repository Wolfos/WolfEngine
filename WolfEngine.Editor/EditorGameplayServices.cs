using WolfEngine.Gameplay;

namespace WolfEngine.Editor;

/// <summary>
/// The gameplay module's services for the current Play session. They are created when gameplay first binds to a
/// runtime world and kept across scene loads. <see cref="Release"/> disposes them when Play mode stops, and
/// <see cref="Acquire"/> replaces them when the gameplay assembly was reloaded, so no service outlives the assembly
/// its types come from.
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

		return _current.Provider;
	}

	/// <summary>Disposes the current services, if any. Call it once the gameplay systems using them are detached.</summary>
	public void Release()
	{
		var current = _current;
		_current = null;
		_generation = 0;
		current?.Dispose();
	}
}
