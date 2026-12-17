using WolfEngine.ECS;

namespace WolfEngine.Gameplay;

/// <summary>
/// Starts coroutines on the loaded gameplay world, for code that has services rather than a world, such as a gameplay
/// service or a UI controller. Each coroutine belongs to the world that was loaded when it started and is cancelled
/// when that world unloads, like one started with <see cref="WorldCoroutineExtensions.StartCoroutine(World, string, Func{Coroutine, Task})"/>.
/// </summary>
public interface ICoroutineService
{
	/// <summary>The gameplay world coroutines start on, or null while no scene is loaded.</summary>
	World? World { get; }

	/// <summary>Starts a coroutine on <see cref="World"/>.</summary>
	/// <exception cref="InvalidOperationException">No gameplay world is loaded.</exception>
	CoroutineHandle Start(string name, Func<Coroutine, Task> body);

	/// <summary>Starts a coroutine on <see cref="World"/> that is also cancelled when <paramref name="owner"/> is destroyed.</summary>
	/// <exception cref="InvalidOperationException">No gameplay world is loaded.</exception>
	CoroutineHandle Start(Entity owner, string name, Func<Coroutine, Task> body);
}

/// <summary>The engine's <see cref="ICoroutineService"/>. Hosts bind it to each gameplay world they load.</summary>
internal sealed class CoroutineService : ICoroutineService
{
	public World? World { get; private set; }

	/// <summary>
	/// Makes <paramref name="world"/> the world coroutines start on. Hosts call it before the gameplay module creates
	/// a world's systems, and with null once the world's coroutines are cancelled.
	/// </summary>
	public void Bind(World? world)
	{
		World = world;
	}

	public CoroutineHandle Start(string name, Func<Coroutine, Task> body)
	{
		return RequireWorld().Coroutines.Start(name, body);
	}

	public CoroutineHandle Start(Entity owner, string name, Func<Coroutine, Task> body)
	{
		return RequireWorld().Coroutines.Start(owner, name, body);
	}

	private World RequireWorld()
	{
		return World ?? throw new InvalidOperationException(
			"No gameplay world is loaded, so there is nothing to run a coroutine on.");
	}
}
