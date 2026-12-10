# Metal shader stack memory

On Apple GPUs a shader that needs stack memory costs far more than it looks. The driver cannot grow a
thread's stack while it runs, so it reserves the stack for every thread the GPU can hold at once. On an
M3 Max that is about 120 MB of memory for each KB of stack a thread needs. The reservation lives in the
process's footprint, which is what iOS kills apps by, but Metal's `currentAllocatedSize`, the Metal HUD
and Xcode's resource views do not count it.

The reservation follows the largest stack of any shader the process has run, not their sum. Compute
shaders and render pipelines have separate reservations, and the two add up. It shrinks only when the GPU
goes idle, so a renderer keeps it for its whole run.

## What needs stack

- **Calls the Metal compiler does not inline.** Each call saves the caller's live values and its
  arguments. Slang passes structs by pointer, which also puts them in memory. A helper called in a loop,
  such as the 4x4 taps of bicubic terrain height sampling, can cost several KB per thread. `-Os`, `-O2`
  and `-O3` all leave such calls in place.
- **Ray queries.** A minimal kernel that traces one ray already needs about 5.5 KB per thread, the state
  the ray tracing hardware keeps during traversal. That is the price of using ray tracing at all.
- **Values kept alive across a ray query,** and registers that spill in large kernels.
- **Dynamically indexed local arrays.**

## Keeping it small

- Mark helpers `[ForceInline]` when they are called in loops or from large kernels. Slang inlines them
  itself, so the result does not depend on Apple's compiler. Inline the whole call chain: inlining only
  the outer functions leaves calls to the inner ones, and the larger function then needs more stack, not
  less. `Terrain/terrain_height_sampling.slang` is the example; inlining it cut Bistro's footprint by
  700 MB and the terrain GBuffer pass from 3.4 to 3.0 ms.
- Keep less alive across a ray query: trace first, then shade from what the trace returned.

## Measuring

`MetalShaderStackTests` compiles every declared engine compute kernel, runs each once with an empty
dispatch (no thread executes, but the driver still sizes the reservation) and fails when kernels without
ray tracing need more than 3 KB per thread, or ray tracing kernels more than 9 KB. It lists the kernels
that grew the reservation, in the order they ran. Render pipelines are not covered.

To see the reservation in a running process, look at the unmapped graphics memory. The driver allocates it
in 8 MB regions:

```sh
footprint -p <pid> | grep "unmapped) (graphics)"
vmmap -w <pid> | grep '^owned unmapped (graphics)' | grep -c 8192K
```
