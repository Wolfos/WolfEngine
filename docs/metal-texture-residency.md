# Metal texture residency and GPU timings

The Metal descriptor table owns a persistent residency set on supported devices running macOS 15
or iOS 18 and later. It tracks shader-read-only textures by allocation. Creating a second view
keeps one allocation in the set. Releasing the last view removes it. Reusing a descriptor slot
can therefore change how that slot's texture is declared.

The command list commits pending membership changes just before submitting a command buffer
that uses bindless textures. The GPU retirement queue must still keep textures alive through
their last use. Residency alone does not provide synchronization. Render targets, depth textures
and writable textures continue to use encoder declarations for hazard tracking.

Set `WOLF_METAL_RESIDENCY_SETS=0` before launch to force encoder declarations for every live
texture view. This is also the fallback when the device cannot create a set. For comparisons,
restart the editor between runs, load scenes in the same order, match the viewport size and
camera, and keep material previews closed. Check the pass lists for extra views.

## Reading the GPU profiler

The GPU tab and automation reports use the same frame timestamps on Metal and D3D12.

- **GPU elapsed** (`elapsedGpuTime`) runs from the first sampled start to the last sampled end.
  The spike view ranks frames by that interval when available.
- **Measured passes** (`measuredGpuWork`) sums the scope durations. Overlapping scopes count
  separately, so the sum can exceed the elapsed interval.
- **Unaccounted** (`unaccountedGpuTime`) adds the gaps between covered intervals. Gaps can
  include queue stalls, driver overhead and work without samples. A gap next to a pass does
  not establish that the pass caused it.

A frame without a valid timeline contributes no elapsed or gap sample. Each statistic is
computed from per-frame values. Subtracting separately aggregated medians gives a different
result. Work before the first timestamp and after the last, including presentation, falls
outside the interval. Measure frame throughput separately with profiling disabled because
timestamp sampling itself can change scheduling and cost.
