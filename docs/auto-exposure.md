# Auto exposure

WolfEngine has one exposure per view: a linear multiplier that tonemapping applies to the HDR scene, that FSR3 normalises its inputs by and, with auto exposure, that the bloom threshold is measured against. It is either the manual value `RenderConfig.Tonemapping.Exposure` or, with `RenderConfig.AutoExposure.Enabled`, metered from the image every frame.

Auto exposure is what lets one scene hold a torch-lit cellar and a sunlit valley. With a manual value one of them is always black or white.

## Settings

`AutoExposureConfig`, on the render config and overridable by [render volumes](render-volumes.md):

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | off | Off uses `Tonemapping.Exposure`, so existing scenes keep their look. |
| `MinEv100` | -4 | Darkest EV100 the meter settles on. A darker scene is shown darker rather than brightened further, which keeps night and dungeons dark. |
| `MaxEv100` | 18 | Brightest EV100 the meter settles on. On WolfEngine's scale, a sun of 1 to 4, a sunlit scene meters around 0 to 2; with physical units, a 100,000 lux sun, around 15. |
| `Compensation` | 0 | Stops added after metering. Positive brightens. |
| `AdaptationSpeedUp` | 3 | Rate per second of the exponential approach when the scene gets brighter. |
| `AdaptationSpeedDown` | 1 | The same when it gets darker. Eyes adapt to light faster than to dark. |
| `LowPercentile`, `HighPercentile` | 0.5, 0.95 | The meter averages the pixels between these fractions of the histogram, so a dark corner or the sun does not swing the exposure. |

EV100 follows the definitions HDRP uses, so values carry over from Unity scenes: a scene of average luminance `L` meters at `log2(L * 100 / 12.5)`, and EV100 `e` is the exposure `1 / (1.2 * 2^e)`. `ExposureMath` has the conversions.

## How it runs

`AutoExposurePass` adds its nodes right before temporal resolve, so FSR3 reads this frame's exposure and the lighting buffer already holds everything the image shows apart from bloom:

1. **Auto Exposure Clear** zeroes a 256x1 `R32Uint` histogram.
2. **Auto Exposure Histogram** bins every pixel's log2 luminance, using group-shared bins and then one atomic add per bin and group. Bin 0 counts black pixels, and bins 1 to 255 span log2 luminance -12 to 18 (EV100 -9 to 21). A non-finite pixel, such as an fp16 sun disc that overflowed, lands in the top bin.
3. **Auto Exposure** meters the histogram, clamps the result to `MinEv100..MaxEv100`, eases last frame's EV100 toward it by `1 - exp(-dt * speed)`, and writes the view's 1x1 `Rg32Float` exposure: the multiplier, compensation included, in x and the adapted EV100 in y.

Only step 3 runs in manual mode, writing the manual value, so every consumer always reads the one texture. Last frame's EV100 is kept in a ping-pong `ViewHistory` on the view (`RenderViewState.ExposureHistory`). It is the viewer's adaptation rather than anything of the world's, so it survives a resize and a scene load: leaving a dungeon scene for a daylight one starts dazzled and eases into the light. Only the view's first frame, or one after the scene view was hidden, snaps to the metered value. Switching from manual to auto adapts from the manual exposure's EV100.

The adaptation step uses the view's `SceneFrameDeltaSeconds`, the real time since the view last rendered, so it keeps adapting while the game is paused.

## Consumers

- **Tonemapping** multiplies the scene by `exposure.x`.
- **Bloom**, with auto exposure on, compares its threshold with the exposed brightness, so a sunlit scene does not bloom everywhere and a dark one still blooms. The prefilter's output stays in scene units like the image it is added to. With a manual exposure, which is constant, the threshold keeps applying to scene values as it always has, so existing scenes bloom as before.
- **FSR3** binds the exposure texture wherever it used to bind its frame info as the exposure, so its reactivity, luma instability, accumulation and RCAS work on the image as it is displayed. The luma pyramid still writes FSR3's own estimate into the frame info, which nothing reads now.

## Diagnostics

`RenderGraph.RequestExposureReadback` copies the primary view's exposure to a staging buffer, and `GetExposureReadback` returns it a frame later. The read waits for the GPU once, so it is for diagnostics, not every frame. The automation tools `set_auto_exposure` and `get_exposure_state` use it.

## Limits

- The lighting buffer is fp16, so a physically lit scene clips around 65,000 nits. A 265,000 lux sun lights a white surface to about 84,000, so the brightest highlights clip before exposure. At the other end, fp16 loses precision below about 0.00006 and the histogram counts nothing darker than log2 luminance -12 (EV100 -9). On WolfEngine's scale, with a sun of 3, a night or a dungeon lit physically relative to that sun, 12 to 15 stops darker, falls below both, so such scenes keep a scale of their own: a dungeon Unity shows at EV100 0 imports with HDRP's values (see [Unity import](unity-import.md)). Pre-exposing the lighting passes by last frame's exposure would remove both limits and is not done yet.
- Metering is unweighted: the centre of the screen counts as much as the edges.
