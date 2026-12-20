using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace WolfEngine.Utility;

internal interface IMainThreadDispatcher
{
	bool IsMainThread { get; }

	/// <summary>
	/// Raised on the queueing thread after work was queued for the main thread, so a main thread that sleeps between
	/// frames can wake and run it rather than make the caller wait for its next timer tick.
	/// </summary>
	event Action? WorkQueued;

	/// <summary>
	/// Makes the calling thread the main thread: the one that runs queued work, and whose own calls to
	/// <see cref="Invoke(Action)"/> run inline. The renderer calls this from the thread it renders on.
	/// </summary>
	void BindToCurrentThread();

	void ExecutePending();
	void Invoke(Action action);
	T Invoke<T>(Func<T> action);
}

internal sealed class MainThreadDispatcher : IMainThreadDispatcher
{
	private sealed class WorkItem
	{
		public Action Action { get; }
		public ManualResetEventSlim Done { get; }
		public Exception? Exception { get; set; }

		public WorkItem(Action action)
		{
			Action = action;
			Done = new ManualResetEventSlim(false);
		}
	}

	private int _mainThreadId;
	private readonly ConcurrentQueue<WorkItem> _pending = new();

	public MainThreadDispatcher()
	{
		_mainThreadId = Environment.CurrentManagedThreadId;
	}

	public event Action? WorkQueued;

	public bool IsMainThread => Environment.CurrentManagedThreadId == Volatile.Read(ref _mainThreadId);

	public void BindToCurrentThread()
	{
		Volatile.Write(ref _mainThreadId, Environment.CurrentManagedThreadId);
	}

	public void ExecutePending()
	{
		while (_pending.TryDequeue(out var item))
		{
			try
			{
				item.Action();
			}
			catch (Exception ex)
			{
				item.Exception = ex;
			}
			finally
			{
				item.Done.Set();
			}
		}
	}

	public void Invoke(Action action)
	{
		if (action is null)
		{
			throw new ArgumentNullException(nameof(action));
		}

		if (IsMainThread)
		{
			action();
			return;
		}

		var item = new WorkItem(action);
		_pending.Enqueue(item);
		WorkQueued?.Invoke();
		item.Done.Wait();

		Rethrow(item);
	}

	public T Invoke<T>(Func<T> action)
	{
		if (action is null)
		{
			throw new ArgumentNullException(nameof(action));
		}

		if (IsMainThread)
		{
			return action();
		}

		T result = default!;
		var item = new WorkItem(() => result = action());
		_pending.Enqueue(item);
		WorkQueued?.Invoke();
		item.Done.Wait();

		Rethrow(item);
		return result;
	}

	/// <summary>
	/// Rethrows on the calling thread while keeping the stack trace from the main thread. A plain
	/// <c>throw item.Exception</c> resets it, which reports every failure as originating here and hides
	/// the frame that actually failed.
	/// </summary>
	private static void Rethrow(WorkItem item)
	{
		if (item.Exception is null)
		{
			return;
		}

		ExceptionDispatchInfo.Capture(item.Exception).Throw();
	}
}
