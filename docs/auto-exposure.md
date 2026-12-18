# Exposure

WolfEngine has one exposure per view: a multiplier that tonemapping applies to the HDR scene, that FSR3 normalises its inputs by and, when automatic, that the bloom threshold is measured against. `RenderConfig.Exposure` sets it, either fixed or adapting to the scene every frame.

Automatic exposure is what lets one scene hold a torch-lit cellar and a sunlit valley. With a fixed exposure one of them is always black or white.

## Stops

Every exposure setting is in stops. A stop doubles the light, so +1 shows the scene twice as bright and -1 half as bright, and 0 shows it as lit: a multiplier of one. WolfEngine's lights are scaled for that, with a sun of 1 to 4.

## Settings

`ExposureConfig`, on the render config and, apart from metering, overridable by [render volumes](render-volumes.md):

| Setting | Default | Meaning |
| --- | --- | --- |
| `Automatic` | off | Adapt to the scene's brightness. Off shows the scene at `Compensation`, so existing scenes keep their look. |
| `Compensation` | 0 | Stops added to the exposure. Positive brightens. With `Automatic` off this is the exposure itself. |
| **Automatic** | | |
| `MinExposure` | -18 | The darkest the exposure goes, so a very bright scene is darkened at most this many stops. |
| `MaxExposure` | 4 | The brightest the exposure goes, so a dark scene is brightened at most this many stops and night and dungeons stay dark. |
| `AdaptToBrightTime` | 1 s | How long the exposure takes to settle after the scene gets brighter. |
| `AdaptToDarkTime` | 3 s | The same when it gets darker. Eyes adapt to light faster than to dark. |
| **Metering** | | |
| `IgnoreDarkest` | 0.5 | Fraction of the darkest pixels the meter leaves out, so a dark corner does not brighten the image. |
| `IgnoreBrightest` | 0.05 | Fraction of the brightest pixels the meter leaves out, so the sun or a lamp does not darken it. |

An automatic exposure of 0 stops is one that shows a scene of average luminance 0.1 as it is lit; each doubling of the scene's luminance takes the exposure a stop lower. The adaptation times are how long an exponential approach takes to cover 95 percent of a change, so most of it happens in the first third.

Internally the meter works in EV100, which follows the usual photographic definitions, with a reflected-light meter calibration of 12.5 and a saturation-based exposure: a scene of average luminance `L` meters at `log2(L * 100 / 12.5)`, and EV100 `e` is the multiplier `1 / (1.2 * 2^e)`. An exposure of `s` stops is EV100 `-log2(1.2) - s`. `ExposureMath` has the conversions.

## How it runs

`AutoExposurePass` adds its nodes right before temporal resolve, so FSR3 reads this frame's exposure and the lighting buffer already holds everything the image shows apart from bloom:

1. **Auto Exposure Clear** zeroes a 256x1 `R32Uint` histogram.
2. **Auto Exposure Histogram** bins every pixel's log2 luminance, using group-shared bins and then one atomic add per bin and group. Bin 0 counts black pixels, and bins 1 to 255 span log2 luminance -12 to 18 (exposures 8.7 to -21.3 stops). A non-finite pixel, such as an fp16 sun disc that overflowed, lands in the top bin.
3. **Auto Exposure** meters the histogram, clamps the result to `MinExposure..MaxExposure`, eases last frame's exposure toward it, and writes the view's 1x1 `Rg32Float` exposure: the multiplier, compensation included, in x and the adapted EV100 in y.

Only step 3 runs with a fixed exposure, writing `2^Compensation`, so every consumer always reads the one texture. Last frame's exposure is kept in a ping-pong `ViewHistory` on the view (`RenderViewState.ExposureHistory`). It is the viewer's adaptation rather than anything of the world's, so it survives a resize and a scene load: leaving a dungeon scene for a daylight one starts dazzled and eases into the light. Only the view's first frame, or one after the scene view was hidden, snaps to the metered value. Switching from fixed to automatic adapts from the fixed exposure.

The adaptation step uses the view's `SceneFrameDeltaSeconds`, the real time since the view last rendered, so it keeps adapting while the game is paused.

## Consumers

- **Tonemapping** multiplies the scene by `exposure.x`.
- **Bloom**, with automatic exposure, compares its threshold with the exposed brightness, so a sunlit scene does not bloom everywhere and a dark one still blooms. The prefilter's output stays in scene units like the image it is added to. With a fixed exposure the threshold applies to scene values, so existing scenes bloom as before.
- **FSR3** binds the exposure texture wherever it used to bind its frame info as the exposure, so its reactivity, luma instability, accumulation and RCAS work on the image as it is displayed. The luma pyramid still writes FSR3's own estimate into the frame info, which nothing reads now.

## Diagnostics

`RenderGraph.RequestExposureReadback` copies the primary view's exposure to a staging buffer, and `GetExposureReadback` returns it a frame later. The read waits for the GPU once, so it is for diagnostics, not every frame. The automation tools `set_exposure` and `get_exposure_state` use it.

## Older projects

Render configs and render volume profiles saved with the earlier settings, a linear `Tonemapping.Exposure` and an `AutoExposure` section in EV100, are rewritten when the project opens, keeping their look: the linear exposure becomes `Compensation` in stops, the EV100 limits become `MinExposure` and `MaxExposure`, the adaptation speeds become times, and the histogram percentiles become the fractions ignored.

## Limits

- The lighting buffer is fp16, so a physically lit scene clips around 65,000 nits. A 265,000 lux sun lights a white surface to about 84,000, so the brightest highlights clip before exposure. At the other end, fp16 loses precision below about 0.00006 and the histogram counts nothing darker than log2 luminance -12. On WolfEngine's scale, with a sun of 3, a night or a dungeon lit physically relative to that sun, 12 to 15 stops darker, falls below both, so such scenes keep a scale of their own, with lighting authored to meter near 0 stops. Pre-exposing the lighting passes by last frame's exposure would remove both limits and is not done yet.
- Metering is unweighted: the centre of the screen counts as much as the edges.
