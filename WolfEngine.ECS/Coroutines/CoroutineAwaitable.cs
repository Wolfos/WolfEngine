using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WolfEngine.ECS;

/// <summary>
/// One wait of a coroutine, returned by the methods of <see cref="Coroutine"/>. Await it once, straight away; it is
/// its own awaiter.
/// </summary>
public readonly struct CoroutineAwaitable : ICriticalNotifyCompletion
{
	private readonly CoroutineRecord _record;
	private readonly int _generation;
	private readonly CoroutineWait _wait;
	private readonly float _seconds;
	private readonly Func<bool>? _condition;

	internal CoroutineAwaitable(
		CoroutineRecord record,
		int generation,
		CoroutineWait wait,
		float seconds,
		Func<bool>? condition)
	{
		_record = record;
		_generation = generation;
		_wait = wait;
		_seconds = seconds;
		_condition = condition;
	}

	[EditorBrowsable(EditorBrowsableState.Never)]
	public CoroutineAwaitable GetAwaiter() => this;

	[EditorBrowsable(EditorBrowsableState.Never)]
	public bool IsCompleted => _record.Scheduler.IsWaitComplete(_record, _generation, _wait, _seconds, _condition);

	[EditorBrowsable(EditorBrowsableState.Never)]
	public void GetResult()
	{
		_record.Scheduler.EndWait(_record, _generation);
	}

	[EditorBrowsable(EditorBrowsableState.Never)]
	public void OnCompleted(Action continuation)
	{
		UnsafeOnCompleted(continuation);
	}

	[EditorBrowsable(EditorBrowsableState.Never)]
	public void UnsafeOnCompleted(Action continuation)
	{
		_record.Scheduler.BeginWait(_record, _generation, _wait, _seconds, _condition, continuation);
	}
}
