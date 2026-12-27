# Unreleased

This page lists the breaking changes since the last release and how to update a game for each of them.
Changes that do not affect existing game code are not listed.

## Indirect light is no longer amplified

Ray traced diffuse global illumination used to boost every bounce by up to four times to make up for light that the
probes lost, and its probes took the sky's light from any direction in which they found nothing within
`MaxRayDistance`. Rooms came out too bright and took on the colour of their walls. Both are gone, so interiors and
shaded streets are darker than before and match a path traced reference closely.

No code has to change, but check the render configs of your scenes:

- **Set `DiffuseGlobalIllumination.RecursiveBounceEnergy` to 1.** It is now exactly the share of light that carries over
  to the next bounce, and 1 is physically correct. The default was 0.5 and is now 1, but a saved render config keeps its
  old value, which loses half the light at every bounce.
- `DiffuseGlobalIllumination.MaxRayDistance` no longer limits the light a probe gathers, only how far a probe looks for
  surfaces when it moves away from geometry. A value raised to keep the sky out of large rooms can go back to the
  default.
- `FinalGather.FireflyClamp` no longer clamps sunlight that bounces off a surface or light straight from the sky, only
  emissive and probe light. A value raised for a bright sun can go back to the default.
- `DiffuseGlobalIllumination.ProbeMinFrontfaceDistance` is raised to `ViewBias` plus 15% of `ProbeSpacing` if it is
  lower.

If a room is now too dark, light it: `Lighting.IndirectLightMinimum` sets a floor for indirect light, and the exposure
settings decide how far the camera adapts to a dark room.
