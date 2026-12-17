namespace WolfEngine.Rendering.Abstraction;

internal interface IGpuSubmissionTimeline
{
	ulong LastSubmittedId { get; }
	ulong CompletedId { get; }

	void PumpCompleted();
}
