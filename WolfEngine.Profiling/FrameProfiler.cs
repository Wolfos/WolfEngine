using System.Diagnostics;

namespace WolfEngine.Profiling;

/// <summary>
/// The engine's CPU frame profiler and its <see cref="IFrameProfiler"/>. Engine code measures through
/// <see cref="Instance"/>; gameplay gets the same instance as its <see cref="IFrameProfiler"/> service.
/// </summary>
internal sealed class FrameProfiler : IFrameProfiler
{
	private static readonly double TickToMs = 1000.0 / Stopwatch.Frequency;

	private readonly Dictionary<int, ThreadFrameData> _threadFrames = new();
	private readonly object _sync = new();
	private readonly TimeProvider _clock;
	private readonly ThreadLocal<ProfilerState> _state = new(() => new ProfilerState());
	private int _enabled = 1;
	private int _collectionGeneration;
	private long _pausedTimestamp;
	private readonly Action _endSample;

	public FrameProfiler(TimeProvider? clock = null)
	{
		_clock = clock ?? TimeProvider.System;
		_endSample = EndSample;
	}

	public bool Enabled
	{
		get => Volatile.Read(ref _enabled) != 0;
		set
		{
			lock (_sync)
			{
				if (Enabled == value) return;
				_pausedTimestamp = _clock.GetTimestamp();
				foreach (var data in _threadFrames.Values)
				{
					if (value) data.Spikes.Clear();
					else data.Spikes.TryGet(_pausedTimestamp, out _);
				}
				Interlocked.Increment(ref _collectionGeneration);
				Volatile.Write(ref _enabled, value ? 1 : 0);
			}
		}
	}

	public static FrameProfiler Instance { get; } = new();

	/// <summary>
	/// A thread's frame that takes longer than this, or a gap longer than this between two of its frames, is described
	/// to <see cref="StallObserver"/>. Zero, the default, reports nothing.
	/// </summary>
	public double StallThresholdMilliseconds { get; set; }

	/// <summary>Receives a description of each stall: the thread, how long it took and its slowest scopes.</summary>
	public Action<string>? StallObserver { get; set; }

	public void BeginFrame(string name = "Frame")
	{
		var generation = Volatile.Read(ref _collectionGeneration);
		if (!Enabled) return;
		var state = _state.Value!;
		var startTicks = Stopwatch.GetTimestamp();
		ReportGap(state, startTicks);
		state.CollectionGeneration = generation;
		state.FrameActive = true;
		state.StartGcPause = GC.GetTotalPauseDuration();
		state.StartJitTime = System.Runtime.JitInfo.GetCompilationTime(currentThread: true);
		state.Root = new ProfileNode(name)
		{
			StartTicks = startTicks,
			StartAllocatedBytes = GC.GetAllocatedBytesForCurrentThread()
		};
		state.Stack.Clear();
		state.Stack.Push(state.Root);
	}

	public void EndFrame()
	{
		var state = _state.Value!;
		if (state.FrameActive == false)
		{
			return;
		}

		if (!Enabled || state.CollectionGeneration != Volatile.Read(ref _collectionGeneration))
		{
			state.Stack.Clear();
			state.FrameActive = false;
			return;
		}

		state.Root.EndTicks = Stopwatch.GetTimestamp();
		state.Root.EndAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();
		state.Stack.Clear();
		state.FrameActive = false;
		state.LastEndTicks = state.Root.EndTicks;
		ReportSlowFrame(state);

		var thread = Thread.CurrentThread;
		var threadId = thread.ManagedThreadId;
		var threadName = string.IsNullOrWhiteSpace(thread.Name) ? $"Thread {threadId}" : thread.Name;
		lock (_sync)
		{
			if (!Enabled || state.CollectionGeneration != _collectionGeneration) return;
			if (!_threadFrames.TryGetValue(threadId, out var data))
			{
				data = new(threadId, threadName, _clock);
				_threadFrames.Add(threadId, data);
			}
			data.LastFrameRoot = state.Root;
			data.Spikes.Add(new ThreadFrame(threadId, threadName, state.Root), state.Root.DurationMs, _clock.GetTimestamp());
		}
	}

	public ProfilerScope Measure(string name)
	{
		var state = _state.Value!;
		if (!Enabled || state.CollectionGeneration != Volatile.Read(ref _collectionGeneration) || !state.FrameActive)
		{
			return default;
		}

		var node = new ProfileNode(name)
		{
			StartTicks = Stopwatch.GetTimestamp(),
			StartAllocatedBytes = GC.GetAllocatedBytesForCurrentThread()
		};
		state.Stack.Peek().Children.Add(node);
		state.Stack.Push(node);
		return new ProfilerScope(_endSample);
	}

    /// <summary>
    /// Records time accumulated over a batch without allocating one scope per item.
    /// Allocation deltas remain attributed to the enclosing measured scope.
    /// </summary>
    public void RecordElapsed(string name, long elapsedTicks)
    {
        var state = _state.Value!;
        if (!Enabled || state.CollectionGeneration != Volatile.Read(ref _collectionGeneration) || !state.FrameActive) return;
        var node = new ProfileNode(name) { EndTicks = elapsedTicks };
        state.Stack.Peek().Children.Add(node);
    }

	public IReadOnlyList<ThreadFrame> GetLastFrames() => GetFrames(spike: false);

	/// <summary>Returns the slowest completed frame per thread in the last five seconds.
	/// While disabled, the window stays frozen at the time collection stopped.</summary>
	public IReadOnlyList<ThreadFrame> GetSpikeFrames() => GetFrames(spike: true);

	private IReadOnlyList<ThreadFrame> GetFrames(bool spike)
	{
		lock (_sync)
		{
			var timestamp = Enabled ? _clock.GetTimestamp() : _pausedTimestamp;
			var frames = new List<ThreadFrame>(_threadFrames.Count);
			foreach (var data in _threadFrames.Values)
			{
				if (spike)
				{
					if (data.Spikes.TryGet(timestamp, out var frame)) frames.Add(frame);
				}
				else if (data.LastFrameRoot is { } root)
				{
					frames.Add(new ThreadFrame(data.ThreadId, data.ThreadName, root));
				}
			}
			return frames;
		}
	}

	private void ReportGap(ProfilerState state, long startTicks)
	{
		var threshold = StallThresholdMilliseconds;
		if (threshold <= 0.0 || StallObserver is not { } observer || state.LastEndTicks == 0)
		{
			return;
		}

		var gapMs = (startTicks - state.LastEndTicks) * TickToMs;
		if (gapMs > threshold)
		{
			observer($"[Stall] {CurrentThreadName()}: {gapMs:F0} ms between frames, outside any profiled frame.");
		}
	}

	private void ReportSlowFrame(ProfilerState state)
	{
		var root = state.Root;
		var threshold = StallThresholdMilliseconds;
		if (threshold <= 0.0 || StallObserver is not { } observer || root.DurationMs <= threshold)
		{
			return;
		}

		var builder = new System.Text.StringBuilder();
		builder.Append($"[Stall] {CurrentThreadName()}: {root.Name} took {root.DurationMs:F0} ms");
		// Time no scope accounts for: the runtime pausing every thread to collect garbage, or compiling methods this
		// thread runs for the first time.
		var gcPauseMs = (GC.GetTotalPauseDuration() - state.StartGcPause).TotalMilliseconds;
		var jitMs = (System.Runtime.JitInfo.GetCompilationTime(currentThread: true) - state.StartJitTime).TotalMilliseconds;
		builder.Append($" (GC pauses {gcPauseMs:F0} ms, JIT on this thread {jitMs:F0} ms)");
		// Scopes that are a sizeable part of the frame, so the report names where the time went without listing
		// every pass.
		var minimumMs = Math.Max(5.0, root.DurationMs * 0.02);
		AppendSlowScopes(builder, [root], minimumMs, depth: 1);
		observer(builder.ToString());
	}

	/// <summary>
	/// Lists the children of <paramref name="parents"/> that took at least <paramref name="minimumMs"/>. Siblings with
	/// the same name, such as one scope per shadow cascade or per pipeline created, are listed once with their total
	/// and count, so many short ones that add up to a stall still show.
	/// </summary>
	private static void AppendSlowScopes(System.Text.StringBuilder builder, List<ProfileNode> parents, double minimumMs, int depth)
	{
		if (depth > 10)
		{
			return;
		}

		var groups = new List<(string Name, List<ProfileNode> Nodes, double TotalMs)>();
		foreach (var parent in parents)
		{
			foreach (var child in parent.Children)
			{
				var index = groups.FindIndex(group => string.Equals(group.Name, child.Name, StringComparison.Ordinal));
				if (index < 0)
				{
					groups.Add((child.Name, [child], child.DurationMs));
				}
				else
				{
					var group = groups[index];
					group.Nodes.Add(child);
					groups[index] = (group.Name, group.Nodes, group.TotalMs + child.DurationMs);
				}
			}
		}

		foreach (var (name, nodes, totalMs) in groups)
		{
			if (totalMs < minimumMs)
			{
				continue;
			}

			builder.AppendLine();
			builder.Append(' ', depth * 2).Append(name).Append(' ').Append(totalMs.ToString("F0")).Append(" ms");
			if (nodes.Count > 1)
			{
				builder.Append(" (").Append(nodes.Count).Append(" times)");
			}

			AppendSlowScopes(builder, nodes, minimumMs, depth + 1);
		}
	}

	private static string CurrentThreadName()
	{
		var thread = Thread.CurrentThread;
		return string.IsNullOrWhiteSpace(thread.Name) ? $"Thread {thread.ManagedThreadId}" : thread.Name;
	}

	private void EndSample()
	{
		var state = _state.Value!;
		if (!Enabled || state.CollectionGeneration != Volatile.Read(ref _collectionGeneration) ||
		    !state.FrameActive || state.Stack.Count <= 1)
		{
			return;
		}

		var node = state.Stack.Pop();
		node.EndTicks = Stopwatch.GetTimestamp();
		node.EndAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();
	}

	private sealed class ProfilerState
	{
		public bool FrameActive;
		public int CollectionGeneration;
		public long LastEndTicks;
		public TimeSpan StartGcPause;
		public TimeSpan StartJitTime;
		public ProfileNode Root = new("Frame");
		public Stack<ProfileNode> Stack = new();
	}

	private sealed class ThreadFrameData
	{
		public ThreadFrameData(int threadId, string threadName, TimeProvider clock)
		{
			ThreadId = threadId;
			ThreadName = threadName;
			Spikes = new SpikeFrameWindow<ThreadFrame>(clock);
		}

		public int ThreadId { get; }
		public string ThreadName { get; }
		public ProfileNode? LastFrameRoot { get; set; }
		public SpikeFrameWindow<ThreadFrame> Spikes { get; }
	}

	public sealed class ProfileNode
	{
		public ProfileNode(string name)
		{
			Name = name;
			Children = new List<ProfileNode>();
		}

		public string Name { get; }
		public long StartTicks { get; set; }
		public long EndTicks { get; set; }
		public long StartAllocatedBytes { get; set; }
		public long EndAllocatedBytes { get; set; }
		public List<ProfileNode> Children { get; }
		public double DurationMs => (EndTicks - StartTicks) * TickToMs;
		public long AllocatedBytes => Math.Max(0, EndAllocatedBytes - StartAllocatedBytes);
	}

	public readonly struct ThreadFrame
	{
		public ThreadFrame(int threadId, string threadName, ProfileNode root)
		{
			ThreadId = threadId;
			ThreadName = threadName;
			Root = root;
		}

		public int ThreadId { get; }
		public string ThreadName { get; }
		public ProfileNode Root { get; }
	}
}
