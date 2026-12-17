namespace WolfEngine.ECS;

/// <summary>
/// The scheduler's state for one coroutine. Records are pooled: <see cref="Generation"/> changes each time one is
/// released, which invalidates every <see cref="Coroutine"/> and <see cref="CoroutineHandle"/> made for it.
/// </summary>
internal sealed class CoroutineRecord
{
	public CoroutineRecord(CoroutineScheduler scheduler)
	{
		Scheduler = scheduler;
	}

	public CoroutineScheduler Scheduler { get; }

	public int Generation;
	public string Name = string.Empty;
	public Entity Owner;
	public bool HasOwner;
	public CancellationTokenSource Cancellation = new();
	public double StartRealTime;
	public Task? Task;

	/// <summary>Where <see cref="CoroutineScheduler"/>'s running list holds this record, for removal in place.</summary>
	public int RunningIndex = -1;

	/// <summary>The suspended body, while it waits for one of the scheduler's own waits.</summary>
	public Action? Continuation;
	public CoroutineWait Wait;
	public double WakeTime;
	public Func<bool>? Condition;

	/// <summary>Thrown at the await instead of resuming normally, such as an exception from an Until condition.</summary>
	public Exception? ResumeException;

	/// <summary>
	/// Identifies the current wait. Wait lists keep the id they were given, so an entry left behind by a cancelled or
	/// resumed wait is recognised as stale. It only ever grows, across pooled reuse too.
	/// </summary>
	public long WaitId;

	public void RequireGeneration(int generation)
	{
		if (Generation != generation)
		{
			throw new InvalidOperationException("This coroutine has finished; its Coroutine value can't be used any more.");
		}
	}
}
