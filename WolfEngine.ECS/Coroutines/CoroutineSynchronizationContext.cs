namespace WolfEngine.ECS;

/// <summary>
/// The main-thread context of one world's coroutines. It is current while the scheduler runs coroutine code, so a
/// coroutine awaiting a <see cref="Task"/> that completes elsewhere, such as <see cref="Task.Run(Action)"/>, resumes
/// on the main thread at the world's next coroutine update. Posting is thread-safe.
/// </summary>
internal sealed class CoroutineSynchronizationContext : SynchronizationContext
{
	private readonly CoroutineScheduler _scheduler;
	private readonly object _gate = new();
	private List<PostedCallback> _pending = new();
	private List<PostedCallback> _draining = new();
	private bool _isDraining;

	public CoroutineSynchronizationContext(CoroutineScheduler scheduler)
	{
		_scheduler = scheduler;
	}

	public override void Post(SendOrPostCallback callback, object? state)
	{
		ArgumentNullException.ThrowIfNull(callback);

		lock (_gate)
		{
			_pending.Add(new PostedCallback(callback, state));
		}
	}

	public override void Send(SendOrPostCallback callback, object? state)
	{
		ArgumentNullException.ThrowIfNull(callback);

		if (_scheduler.IsOwnerThread == false)
		{
			throw new NotSupportedException("Coroutines can't Send from another thread; Post instead.");
		}

		callback(state);
	}

	public override SynchronizationContext CreateCopy() => this;

	public bool HasPending
	{
		get
		{
			lock (_gate)
			{
				return _pending.Count > 0;
			}
		}
	}

	/// <summary>
	/// Runs the callbacks posted before this call. Those they post run at the next drain. A drain started by one of
	/// the callbacks does nothing.
	/// </summary>
	public void Drain()
	{
		if (_isDraining)
		{
			return;
		}

		lock (_gate)
		{
			(_pending, _draining) = (_draining, _pending);
		}

		_isDraining = true;
		try
		{
			for (var index = 0; index < _draining.Count; index++)
			{
				var posted = _draining[index];
				try
				{
					posted.Callback(posted.State);
				}
				catch (Exception exception)
				{
					_scheduler.Report("posted continuation", exception);
				}
			}
		}
		finally
		{
			_draining.Clear();
			_isDraining = false;
		}
	}

	private readonly record struct PostedCallback(SendOrPostCallback Callback, object? State);
}
