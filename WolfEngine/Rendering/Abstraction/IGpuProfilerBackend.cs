using WolfEngine.Profiling;

namespace WolfEngine.Rendering.Abstraction;

internal interface IGpuProfilerDevice
{
	IGpuProfilerBackend GpuProfilerBackend { get; }
}

internal interface IGpuProfilerBackend
{
	bool IsSupported { get; }
	string? UnsupportedReason { get; }
}

internal interface IGpuProfilerCaptureBackend : IGpuProfilerBackend
{
	void Attach(IGfxCommandList commandList, GpuProfilePassCapture passCapture);
}
