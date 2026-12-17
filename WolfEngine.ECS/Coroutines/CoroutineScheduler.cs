using System.Runtime.ExceptionServices;

namespace WolfEngine.ECS;

/// <summary>
/// Runs one world's coroutines on the main thread: async methods that wait for frames, game or real time, a
/// condition or a physics step. Get it from <see cref="World.Coroutines"/>, or start coroutines with
/// <see cref="WorldCoroutineExtensions.StartCoroutine(World, string, Func{Coroutine, Task})"/>.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="WorldManager"/> advances it right after the world's <see cref="IUpdate"/> systems, and resumes
/// <see cref="Coroutine.NextPhysicsUpdate"/> waits after its <see cref="IPhysicsUpdate"/> systems. Both happen only
/// when the update runs the <see cref="SystemExecutionGroup.Gameplay"/> group, so coroutines hold still in the
/// editor's Edit mode and while Play mode is paused in the editor.
/// </para>
/// <para>
/// Every coroutine is cancelled when its world is removed or replaced, before the gameplay module's
/// <c>OnUnloading</c> is called; when Play mode stops; when the gameplay assembly reloads; and, for one started with
/// an owner, when that entity is destroyed. An exception a coroutine doesn't catch goes to the handler set with
/// <see cref="IWorldManager.SetCoroutineExceptionHandler"/>, with the coroutine's name. Without one, it is thrown
/// from the call that ran the coroutine, once that call has finished its work.
/// </para>
/// </remarks>
public sealed class CoroutineScheduler
{
	private const int MaxCancellationDrainPasses = 8;

	private readonly CoroutineSynchronizationContext _context;
	private readonly Stack<CoroutineRecord> _pool = new();
	private readonly List<CoroutineRecord> _running = new();
	private readonly List<CoroutineHandle> _ownerCheckScratch = new();
	private List<WaitEntry> _frameWaits = new();
	private List<WaitEntry> _frameWaitsResuming = new();
	private List<WaitEntry> _physicsWaits = new();
	private List<WaitEntry> _physicsWaitsResuming = new();
	private List<Exception>? _unhandled;
	private int _ownerThreadId;
	private int _depth;
	private bool _cancellingAll;

	internal CoroutineScheduler(World world)
	{
		World = world;
		_context = new CoroutineSynchronizationContext(this);
	}

	/// <summary>The world whose coroutines these are.</summary>
	public World World { get; }

	/// <summary>How many coroutines are running, including ones being cancelled.</summary>
	public int Count => _running.Count;

	/// <summary>Seconds of game time this scheduler has advanced; it stops while the world is paused.</summary>
	public double GameTime { get; private set; }

	/// <summary>Seconds of real time this scheduler has advanced: the host's frame time, paused or not.</summary>
	public double RealTime { get; private set; }

	internal bool IsOwnerThread => _ownerThreadId == 0 || _ownerThreadId == Environment.CurrentManagedThreadId;

	/// <summary>
	/// Starts a coroutine. Its body runs at once, up to its first await, and the rest on the main thread as its waits
	/// complete.
	/// </summary>
	/// <param name="name">Shown in diagnostics and exception reports, such as <c>"Open gate"</c>.</param>
	public CoroutineHandle Start(string name, Func<Coroutine, Task> body)
	{
		return StartCore(default, false, name, body);
	}

	/// <summary>
	/// Starts a coroutine that is cancelled when <paramref name="owner"/> is destroyed, at the next coroutine update
	/// or before it would resume, whichever comes first.
	/// </summary>
	public CoroutineHandle Start(Entity owner, string name, Func<Coroutine, Task> body)
	{
		if (World.IsAlive(owner) == false)
		{
			throw new ArgumentException("A coroutine's owner must be a live entity of its world.", nameof(owner));
		}

		return StartCore(owner, true, name, body);
	}

	/// <summary>
	/// Cancels every running coroutine; each one's <c>finally</c> blocks have run when this returns, unless it is
	/// waiting for something that ignores cancellation, such as a <see cref="Task"/> that doesn't observe
	/// <see cref="Coroutine.CancellationToken"/>. Continuations that cancellation posts to the world's context run
	/// before this returns. Coroutines can't be started while this runs. Hosts call it when the world unloads; the
	/// scheduler stays usable afterwards.
	/// </summary>
	public void CancelAll()
	{
		RequireOwnerThread();
		if (_running.Count == 0)
		{
			return;
		}

		var running = new CoroutineHandle[_running.Count];
		for (var index = 0; index < running.Length; index++)
		{
			var record = _running[index];
			running[index] = new CoroutineHandle(record, record.Generation);
		}

		var previous = Enter();
		var wasCancellingAll = _cancellingAll;
		_cancellingAll = true;
		try
		{
			foreach (var handle in running)
			{
				handle.Cancel();
			}

			// A task that observes the cancellation token completes now, but its continuation is posted rather than
			// run inline. The world won't update again, so those continuations run here.
			for (var pass = 0; pass < MaxCancellationDrainPasses && _context.HasPending; pass++)
			{
				_context.Drain();
			}

			CompleteFinishedOtherWaits();
		}
		finally
		{
			_cancellingAll = wasCancellingAll;
			Exit(previous);
		}
	}

	/// <summary>Lists the running coroutines into <paramref name="coroutines"/>, replacing its contents.</summary>
	internal void GetRunning(List<CoroutineInfo> coroutines)
	{
		ArgumentNullException.ThrowIfNull(coroutines);

		coroutines.Clear();
		foreach (var record in _running)
		{
			var wait = record.Continuation is null ? CoroutineWait.Other : record.Wait;
			var remaining = wait switch
			{
				CoroutineWait.Delay => record.WakeTime - GameTime,
				CoroutineWait.DelayRealtime => record.WakeTime - RealTime,
				_ => 0.0
			};

			coroutines.Add(new CoroutineInfo(
				record.Name,
				record.HasOwner ? record.Owner : default,
				wait,
				(float)Math.Max(remaining, 0.0),
				(float)(RealTime - record.StartRealTime),
				record.Cancellation.IsCancellationRequested));
		}
	}

	/// <summary>
	/// Advances game and real time by <paramref name="deltaTime"/>, cancels coroutines whose owner is gone, runs
	/// continuations posted to the world's context and resumes the frame waits registered before this call.
	/// </summary>
	internal void Update(float deltaTime)
	{
		BindOwnerThread();
		var previous = Enter();
		try
		{
			RealTime += deltaTime;
			if (World.IsPaused == false)
			{
				GameTime += deltaTime;
			}

			// Swapped before anything runs, so a wait registered during this update resumes at the next one.
			(_frameWaits, _frameWaitsResuming) = (_frameWaitsResuming, _frameWaits);

			CancelCoroutinesOfDestroyedOwners();

			_context.Drain();

			for (var index = 0; index < _frameWaitsResuming.Count; index++)
			{
				var entry = _frameWaitsResuming[index];
				if (IsCurrent(entry) == false)
				{
					continue;
				}

				var record = entry.Record;
				if (IsOwnerGone(record))
				{
					Cancel(record);
					continue;
				}

				if (IsReady(record))
				{
					Resume(record);
				}
				else
				{
					_frameWaits.Add(entry);
				}
			}

			CompleteFinishedOtherWaits();
		}
		finally
		{
			_frameWaitsResuming.Clear();
			Exit(previous);
		}
	}

	/// <summary>Resumes the <see cref="Coroutine.NextPhysicsUpdate"/> waits registered before this step.</summary>
	internal void PhysicsUpdate()
	{
		BindOwnerThread();
		if (_physicsWaits.Count == 0)
		{
			return;
		}

		var previous = Enter();
		try
		{
			(_physicsWaits, _physicsWaitsResuming) = (_physicsWaitsResuming, _physicsWaits);
			for (var index = 0; index < _physicsWaitsResuming.Count; index++)
			{
				var entry = _physicsWaitsResuming[index];
				if (IsCurrent(entry) == false)
				{
					continue;
				}

				if (IsOwnerGone(entry.Record))
				{
					Cancel(entry.Record);
					continue;
				}

				Resume(entry.Record);
			}
		}
		finally
		{
			_physicsWaitsResuming.Clear();
			Exit(previous);
		}
	}

	internal void Cancel(CoroutineRecord record)
	{
		RequireOwnerThread();
		if (record.Cancellation.IsCancellationRequested)
		{
			return;
		}

		var previous = Enter();
		try
		{
			try
			{
				record.Cancellation.Cancel();
			}
			catch (Exception exception)
			{
				// A callback registered on the token threw; the coroutine is cancelled regardless.
				Report(record.Name, exception);
			}

			if (record.Continuation is not null)
			{
				Resume(record);
			}
		}
		finally
		{
			Exit(previous);
		}
	}

	internal bool IsWaitComplete(
		CoroutineRecord record,
		int generation,
		CoroutineWait wait,
		float seconds,
		Func<bool>? condition)
	{
		record.RequireGeneration(generation);
		if (record.Cancellation.IsCancellationRequested)
		{
			return true;
		}

		return wait switch
		{
			CoroutineWait.Delay => seconds <= 0.0f,
			CoroutineWait.DelayRealtime => seconds <= 0.0f,
			CoroutineWait.Until => condition!(),
			_ => false
		};
	}

	internal void BeginWait(
		CoroutineRecord record,
		int generation,
		CoroutineWait wait,
		float seconds,
		Func<bool>? condition,
		Action continuation)
	{
		ArgumentNullException.ThrowIfNull(continuation);
		record.RequireGeneration(generation);
		if (IsOwnerThread == false)
		{
			throw new InvalidOperationException(
				$"Coroutine '{record.Name}' awaited on another thread. Await coroutine waits on the main thread, and don't use ConfigureAwait(false) in a coroutine.");
		}

		if (record.Continuation is not null)
		{
			throw new InvalidOperationException($"Coroutine '{record.Name}' can only await one wait at a time.");
		}

		record.Continuation = continuation;
		record.Wait = wait;
		record.Condition = condition;
		record.WakeTime = wait switch
		{
			CoroutineWait.Delay => GameTime + seconds,
			CoroutineWait.DelayRealtime => RealTime + seconds,
			_ => 0.0
		};
		record.WaitId++;

		var entry = new WaitEntry(record, record.WaitId);
		if (wait == CoroutineWait.NextPhysicsUpdate)
		{
			_physicsWaits.Add(entry);
		}
		else
		{
			_frameWaits.Add(entry);
		}
	}

	internal void EndWait(CoroutineRecord record, int generation)
	{
		record.RequireGeneration(generation);
		if (record.ResumeException is { } exception)
		{
			record.ResumeException = null;
			ExceptionDispatchInfo.Throw(exception);
		}

		record.Cancellation.Token.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// Reports and releases the coroutine if its task has completed. Completion is checked rather than subscribed to:
	/// a task continuation never runs inline while the coroutine context is current, so it would arrive late, on a
	/// thread pool thread.
	/// </summary>
	private void CompleteIfFinished(CoroutineRecord record, int generation)
	{
		if (record.Generation != generation ||
		    record.Task is null ||
		    record.Task.IsCompleted == false)
		{
			return;
		}

		var task = record.Task;
		if (task.IsFaulted)
		{
			var exceptions = task.Exception!.InnerExceptions;
			Report(record.Name, exceptions.Count == 1 ? exceptions[0] : task.Exception);
		}

		Release(record);
	}

	internal void Report(string coroutineName, Exception exception)
	{
		if (World.CoroutineExceptionRoute?.Handler is { } handler)
		{
			try
			{
				handler(coroutineName, exception);

				return;
			}
			catch (Exception handlerException)
			{
				// Thrown once the scheduler is done, so the other coroutines still resume this frame.
				exception = new AggregateException(exception, handlerException);
			}
		}

		(_unhandled ??= new List<Exception>()).Add(
			new InvalidOperationException($"Coroutine '{coroutineName}' threw an exception.", exception));
	}

	private CoroutineHandle StartCore(Entity owner, bool hasOwner, string name, Func<Coroutine, Task> body)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(body);
		BindOwnerThread();
		if (_cancellingAll)
		{
			throw new InvalidOperationException(
				$"Coroutine '{name}' can't start while the world's coroutines are being cancelled.");
		}

		var record = Rent();
		record.Name = name;
		record.Owner = owner;
		record.HasOwner = hasOwner;
		record.StartRealTime = RealTime;
		record.RunningIndex = _running.Count;
		_running.Add(record);

		var generation = record.Generation;
		var handle = new CoroutineHandle(record, generation);
		var previous = Enter();
		try
		{
			Task? task;
			try
			{
				task = body(new Coroutine(record, generation));
			}
			catch (Exception exception)
			{
				// A body that isn't async throws here rather than into its task.
				task = Task.FromException(exception);
			}

			record.Task = task ?? Task.FromException(
				new InvalidOperationException($"Coroutine '{name}' returned a null Task."));
			CompleteIfFinished(record, generation);
		}
		finally
		{
			Exit(previous);
		}

		return handle;
	}

	private void Resume(CoroutineRecord record)
	{
		var continuation = record.Continuation!;
		var generation = record.Generation;
		record.Continuation = null;
		record.Condition = null;
		record.WaitId++;

		try
		{
			continuation();
		}
		catch (Exception exception)
		{
			// Async state machines catch their own exceptions; this is only a guard for hand-written awaiters.
			Report(record.Name, exception);
		}

		CompleteIfFinished(record, generation);
	}

	/// <summary>
	/// Completes the coroutines that finished outside <see cref="Resume"/>: those resumed by a posted continuation, or
	/// that ran on to completion on another thread.
	/// </summary>
	private void CompleteFinishedOtherWaits()
	{
		for (var index = _running.Count - 1; index >= 0; index--)
		{
			if (index >= _running.Count)
			{
				continue;
			}

			var record = _running[index];
			if (record.Continuation is null)
			{
				CompleteIfFinished(record, record.Generation);
			}
		}
	}

	private bool IsReady(CoroutineRecord record)
	{
		switch (record.Wait)
		{
			case CoroutineWait.Delay:
				return GameTime >= record.WakeTime;

			case CoroutineWait.DelayRealtime:
				return RealTime >= record.WakeTime;

			case CoroutineWait.Until:
				try
				{
					return record.Condition!();
				}
				catch (Exception exception)
				{
					record.ResumeException = exception;

					return true;
				}

			default:
				return true;
		}
	}

	private void CancelCoroutinesOfDestroyedOwners()
	{
		_ownerCheckScratch.Clear();
		foreach (var record in _running)
		{
			if (IsOwnerGone(record) && record.Cancellation.IsCancellationRequested == false)
			{
				_ownerCheckScratch.Add(new CoroutineHandle(record, record.Generation));
			}
		}

		foreach (var handle in _ownerCheckScratch)
		{
			handle.Cancel();
		}

		_ownerCheckScratch.Clear();
	}

	private bool IsOwnerGone(CoroutineRecord record)
	{
		return record.HasOwner && World.IsAlive(record.Owner) == false;
	}

	private static bool IsCurrent(WaitEntry entry)
	{
		return entry.Record.WaitId == entry.WaitId && entry.Record.Continuation is not null;
	}

	private CoroutineRecord Rent()
	{
		if (_pool.TryPop(out var record))
		{
			return record;
		}

		return new CoroutineRecord(this);
	}

	private void Release(CoroutineRecord record)
	{
		var index = record.RunningIndex;
		var last = _running.Count - 1;
		if (index != last)
		{
			var moved = _running[last];
			_running[index] = moved;
			moved.RunningIndex = index;
		}

		_running.RemoveAt(last);

		record.RunningIndex = -1;
		record.Generation++;
		record.Name = string.Empty;
		record.Owner = default;
		record.HasOwner = false;
		record.Task = null;
		record.Continuation = null;
		record.Condition = null;
		record.ResumeException = null;
		if (record.Cancellation.TryReset() == false)
		{
			record.Cancellation.Dispose();
			record.Cancellation = new CancellationTokenSource();
		}

		_pool.Push(record);
	}

	private SynchronizationContext? Enter()
	{
		_depth++;
		var previous = SynchronizationContext.Current;
		SynchronizationContext.SetSynchronizationContext(_context);

		return previous;
	}

	private void Exit(SynchronizationContext? previous)
	{
		SynchronizationContext.SetSynchronizationContext(previous);
		_depth--;
		if (_depth > 0 ||
		    _unhandled is null ||
		    _unhandled.Count == 0)
		{
			return;
		}

		var unhandled = _unhandled.ToArray();
		_unhandled.Clear();
		if (unhandled.Length == 1)
		{
			ExceptionDispatchInfo.Throw(unhandled[0]);
		}

		throw new AggregateException("Coroutines threw exceptions.", unhandled);
	}

	private void BindOwnerThread()
	{
		RequireOwnerThread();
		_ownerThreadId = Environment.CurrentManagedThreadId;
	}

	private void RequireOwnerThread()
	{
		if (IsOwnerThread)
		{
			return;
		}

		throw new InvalidOperationException(
			$"World {World.Id}'s coroutines run on thread {_ownerThreadId}; this call came from thread {Environment.CurrentManagedThreadId}.");
	}

	private readonly record struct WaitEntry(CoroutineRecord Record, long WaitId);
}
