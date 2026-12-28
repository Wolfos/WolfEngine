using WolfEngine.Profiling;

namespace WolfEngine.Editor.Automation;

internal static class GpuProfileSummary
{
	internal static GpuFrameProfileResult Create(
		IReadOnlyList<GpuProfileFrame> frames,
		long editorFrameSequence,
		long renderFrameSequence)
	{
		return new GpuFrameProfileResult(
			frames.Count,
			frames.Select(frame => frame.FrameIndex).ToArray(),
			SummarizeGpuFrames(frames),
			editorFrameSequence,
			renderFrameSequence)
		{
			MeasuredGpuWork = SummarizeTimings(frames.Select(frame => frame.DurationMs)),
			ElapsedGpuTime = SummarizeTimings(frames.Select(frame => frame.ElapsedMs).OfType<double>()),
			UnaccountedGpuTime = SummarizeTimings(frames.Select(frame => frame.UnaccountedMs).OfType<double>())
		};
	}

	private static IReadOnlyList<GpuPassProfileResult> SummarizeGpuFrames(IReadOnlyList<GpuProfileFrame> frames)
	{
		return frames
			.SelectMany(frame => frame.Passes)
			.GroupBy(pass => pass.Name, StringComparer.Ordinal)
			.OrderBy(group => group.Key, StringComparer.Ordinal)
			.Select(passGroup => new GpuPassProfileResult(
				passGroup.Key,
				SummarizeTimings(passGroup.Select(pass => pass.DurationMs)),
				passGroup
					.SelectMany(pass => pass.Scopes)
					.GroupBy(scope => scope.Name, StringComparer.Ordinal)
					.OrderBy(group => group.Key, StringComparer.Ordinal)
					.Select(scopeGroup => new GpuScopeProfileResult(
						scopeGroup.Key,
						SummarizeTimings(scopeGroup.Select(scope => scope.DurationMs))))
					.ToArray()))
			.ToArray();
	}

	private static GpuTimingStatistics SummarizeTimings(IEnumerable<double> samples)
	{
		var sorted = samples.OrderBy(sample => sample).ToArray();
		if (sorted.Length == 0)
		{
			return new GpuTimingStatistics(0, 0.0, 0.0, 0.0);
		}

		var middle = sorted.Length / 2;
		var median = (sorted.Length & 1) == 0
			? (sorted[middle - 1] + sorted[middle]) * 0.5
			: sorted[middle];
		var p95 = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
		return new GpuTimingStatistics(sorted.Length, median, p95, sorted[^1]);
	}
}
