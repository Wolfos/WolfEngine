namespace WolfEngine.ECS;

/// <summary>What a coroutine is suspended on.</summary>
internal enum CoroutineWait
{
	/// <summary>Something the scheduler doesn't track, such as a <see cref="Task"/>; or it is running.</summary>
	Other,
	NextFrame,
	Delay,
	DelayRealtime,
	Until,
	NextPhysicsUpdate
}

/// <summary>One running coroutine, as listed by <see cref="CoroutineScheduler.GetRunning"/> for diagnostics.</summary>
/// <param name="Owner">The entity whose destruction cancels it, or <c>default</c>.</param>
/// <param name="WaitRemaining">Seconds left of a <see cref="CoroutineWait.Delay"/> or <see cref="CoroutineWait.DelayRealtime"/>; otherwise zero.</param>
/// <param name="RunningTime">Real seconds since it started.</param>
/// <param name="IsCancelling">Cancelled, but still waiting for something the scheduler can't interrupt.</param>
internal readonly record struct CoroutineInfo(
	string Name,
	Entity Owner,
	CoroutineWait Wait,
	float WaitRemaining,
	float RunningTime,
	bool IsCancelling);
