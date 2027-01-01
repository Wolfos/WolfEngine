using WolfEngine.Profiling;

namespace WolfEngine.Rendering.Backend.Metal;

internal static class MetalStageTimestamps
{
	private const ulong NanosecondsPerSecond = 1_000_000_000;

	internal static void Append(List<GpuProfileScope> scopes, string? computeName, ReadOnlySpan<ulong> samples)
	{
		var start = samples[0];
		var end = samples[1];
		if (IsValid(start, end) == false) return;

		var name = computeName ?? "Vertex stage";
		scopes.Add(GpuProfileScope.FromTimestamps(name, start, end, NanosecondsPerSecond));
		if (computeName is not null) return;

		// When no fragments run Metal can leave both counters untouched. A pooled
		// buffer can then contain a plausible pair from an earlier frame. Fragments
		// can overlap vertex work but cannot start before this encoder's vertices.
		var fragmentStart = samples[2];
		var fragmentEnd = samples[3];
		if (fragmentStart < start || IsValid(fragmentStart, fragmentEnd) == false) return;

		scopes.Add(GpuProfileScope.FromTimestamps(
			"Fragment stage",
			fragmentStart,
			fragmentEnd,
			NanosecondsPerSecond));
	}

	private static bool IsValid(ulong start, ulong end)
	{
		return start != 0 && end >= start && end != ulong.MaxValue;
	}
}
