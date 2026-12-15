namespace WolfEngine.ECS;

/// <summary>
/// The running coroutine, passed to its body. Its methods return the things a coroutine can wait for; await them in
/// the body that received this value, on the main thread.
/// </summary>
/// <remarks>
/// <para>
/// Each awaitable is a struct, and waits are kept in pooled lists, so awaiting them allocates nothing once the
/// scheduler has warmed up. Starting a coroutine allocates its <see cref="Task"/> and state machine.
/// </para>
/// <para>
/// When the coroutine is cancelled, the await it is suspended at throws <see cref="OperationCanceledException"/>
/// straight away, so <c>finally</c> blocks run before the world unloads. Any later await of this value throws
/// immediately too, so a <c>finally</c> block can't wait.
/// </para>
/// </remarks>
public readonly struct Coroutine
{
	private readonly CoroutineRecord? _record;
	private readonly int _generation;

	internal Coroutine(CoroutineRecord record, int generation)
	{
		_record = record;
		_generation = generation;
	}

	/// <summary>The world the coroutine runs on.</summary>
	public World World => Record.Scheduler.World;

	/// <summary>The name it was started with, shown in diagnostics and exception reports.</summary>
	public string Name => Record.Name;

	/// <summary>The entity whose destruction cancels it, or <c>default</c> when it has none.</summary>
	public Entity Owner => Record.Owner;

	/// <summary>
	/// Cancelled when the coroutine is: by <see cref="CoroutineHandle.Cancel"/>, when its world unloads or is
	/// replaced, when Play mode stops or the gameplay assembly reloads, or when its owner entity is destroyed. Pass it
	/// to other asynchronous work the coroutine awaits, such as <see cref="Task.Delay(int, CancellationToken)"/>, so
	/// that work ends with it.
	/// </summary>
	public CancellationToken CancellationToken => Record.Cancellation.Token;

	/// <summary>Resumes after the next frame's systems have updated, whether or not the world is paused.</summary>
	public CoroutineAwaitable NextFrame()
	{
		return new CoroutineAwaitable(Record, _generation, CoroutineWait.NextFrame, 0.0f, null);
	}

	/// <summary>
	/// Resumes once <paramref name="seconds"/> of game time have passed. Game time stops while any
	/// <see cref="PauseReason"/> is held on the world, so a paused game holds the delay.
	/// </summary>
	/// <param name="seconds">Zero or less completes without waiting.</param>
	public CoroutineAwaitable Delay(float seconds)
	{
		return new CoroutineAwaitable(Record, _generation, CoroutineWait.Delay, RequireSeconds(seconds), null);
	}

	/// <summary>
	/// Resumes once <paramref name="seconds"/> of real time have passed. Real time is the host's frame time and keeps
	/// running while the game is paused, so menus can fade over a paused world.
	/// </summary>
	/// <param name="seconds">Zero or less completes without waiting.</param>
	public CoroutineAwaitable DelayRealtime(float seconds)
	{
		return new CoroutineAwaitable(Record, _generation, CoroutineWait.DelayRealtime, RequireSeconds(seconds), null);
	}

	/// <summary>
	/// Resumes once <paramref name="condition"/> returns true. It is checked now, then once per frame after the
	/// world's systems, paused or not. An exception it throws is rethrown at the await.
	/// </summary>
	/// <remarks>
	/// A lambda that captures locals allocates each time it is created; in a loop, create it once outside the loop.
	/// </remarks>
	public CoroutineAwaitable Until(Func<bool> condition)
	{
		ArgumentNullException.ThrowIfNull(condition);

		return new CoroutineAwaitable(Record, _generation, CoroutineWait.Until, 0.0f, condition);
	}

	/// <summary>
	/// Resumes after the world's next fixed physics step. Physics doesn't step while the world is paused, so neither
	/// does this.
	/// </summary>
	public CoroutineAwaitable NextPhysicsUpdate()
	{
		return new CoroutineAwaitable(Record, _generation, CoroutineWait.NextPhysicsUpdate, 0.0f, null);
	}

	private CoroutineRecord Record
	{
		get
		{
			if (_record is null)
			{
				throw new InvalidOperationException("This Coroutine is default; use the one passed to the coroutine's body.");
			}

			_record.RequireGeneration(_generation);

			return _record;
		}
	}

	private static float RequireSeconds(float seconds)
	{
		if (float.IsNaN(seconds))
		{
			throw new ArgumentOutOfRangeException(nameof(seconds), "A delay can't be NaN.");
		}

		return MathF.Max(seconds, 0.0f);
	}
}
