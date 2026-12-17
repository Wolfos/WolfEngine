namespace WolfEngine.ECS;

/// <summary>
/// Refers to a started coroutine. It stays safe to use after the coroutine ends: it then reports that it isn't
/// running, and <see cref="Cancel"/> does nothing.
/// </summary>
public readonly struct CoroutineHandle : IEquatable<CoroutineHandle>
{
	private readonly CoroutineRecord? _record;
	private readonly int _generation;

	internal CoroutineHandle(CoroutineRecord record, int generation)
	{
		_record = record;
		_generation = generation;
	}

	/// <summary>Whether the coroutine hasn't finished yet. A cancelled one runs until its body has unwound.</summary>
	public bool IsRunning => _record is not null && _record.Generation == _generation;

	/// <summary>The coroutine's name while it runs, otherwise null.</summary>
	public string? Name => IsRunning ? _record!.Name : null;

	/// <summary>
	/// Cancels the coroutine. The await it is suspended at throws <see cref="OperationCanceledException"/> before this
	/// returns, so its <c>finally</c> blocks have run. Call it on the main thread.
	/// </summary>
	public void Cancel()
	{
		if (IsRunning == false)
		{
			return;
		}

		_record!.Scheduler.Cancel(_record);
	}

	public bool Equals(CoroutineHandle other) => ReferenceEquals(_record, other._record) && _generation == other._generation;

	public override bool Equals(object? obj) => obj is CoroutineHandle other && Equals(other);

	public override int GetHashCode() => HashCode.Combine(_record, _generation);

	public static bool operator ==(CoroutineHandle left, CoroutineHandle right) => left.Equals(right);

	public static bool operator !=(CoroutineHandle left, CoroutineHandle right) => left.Equals(right) == false;
}
