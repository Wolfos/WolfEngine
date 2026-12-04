namespace WolfEngine.ECS;

/// <summary>Starts coroutines on a world. See <see cref="CoroutineScheduler"/>.</summary>
public static class WorldCoroutineExtensions
{
	/// <summary>
	/// Starts a coroutine on <paramref name="world"/>. It is cancelled when the world unloads.
	/// </summary>
	/// <example>
	/// <code>
	/// world.StartCoroutine("Open gate", async coroutine =>
	/// {
	/// 	await coroutine.Delay(2.0f);
	/// 	OpenGate(coroutine.World);
	/// });
	/// </code>
	/// </example>
	public static CoroutineHandle StartCoroutine(this World world, string name, Func<Coroutine, Task> body)
	{
		ArgumentNullException.ThrowIfNull(world);

		return world.Coroutines.Start(name, body);
	}

	/// <summary>
	/// Starts a coroutine on <paramref name="world"/> that is also cancelled when <paramref name="owner"/> is
	/// destroyed.
	/// </summary>
	public static CoroutineHandle StartCoroutine(this World world, Entity owner, string name, Func<Coroutine, Task> body)
	{
		ArgumentNullException.ThrowIfNull(world);

		return world.Coroutines.Start(owner, name, body);
	}
}
