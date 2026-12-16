namespace WolfEngine.Profiling;

/// <summary>
/// Marks gameplay work in the engine's CPU frame profiler, which the editor's Profiler window shows. Each thread records
/// its own frames: the engine begins and ends the main thread's, so gameplay systems only measure scopes inside it.
/// The engine registers an implementation, and a gameplay module can register its own in its place.
/// </summary>
/// <example>
/// <code>
/// public void Update(float deltaTime, World world)
/// {
/// 	using var scope = _profiler.Measure("Combat.Attacks");
/// 	// ...
/// }
/// </code>
/// </example>
public interface IFrameProfiler
{
	/// <summary>
	/// Starts a named scope inside the calling thread's current frame. Dispose the scope to end it; scopes nest. Measures
	/// nothing when the profiler is off or the thread has no frame open.
	/// </summary>
	ProfilerScope Measure(string name);

	/// <summary>
	/// Records <paramref name="elapsedTicks"/> of <see cref="System.Diagnostics.Stopwatch"/> time, accumulated over a batch,
	/// as a child of the current scope, without one scope per item.
	/// </summary>
	void RecordElapsed(string name, long elapsedTicks);

	/// <summary>
	/// Starts a frame on the calling thread, for work on a thread of the game's own, such as a pathfinding worker. The
	/// Profiler window lists the thread under its name. Do not call it on the main thread, whose frames the engine owns.
	/// </summary>
	void BeginFrame(string name = "Frame");

	/// <summary>Ends the calling thread's frame that <see cref="BeginFrame"/> started, and records it.</summary>
	void EndFrame();
}

/// <summary>
/// A section of a frame being measured, from <see cref="IFrameProfiler.Measure"/>. Dispose it, normally with
/// <c>using</c>, to end the section. The default value measures nothing.
/// </summary>
public readonly struct ProfilerScope : IDisposable
{
	private readonly Action? _end;

	/// <summary>
	/// A scope that ends by calling <paramref name="end"/>. An <see cref="IFrameProfiler"/> passes the same cached
	/// delegate every time, so measuring allocates nothing.
	/// </summary>
	/// <param name="end">Called when the scope is disposed; null for a scope that measures nothing.</param>
	public ProfilerScope(Action? end)
	{
		_end = end;
	}

	public void Dispose()
	{
		_end?.Invoke();
	}
}
