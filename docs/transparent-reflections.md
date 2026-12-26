# Traced reflections on transparent surfaces

Opaque surfaces get traced reflections from the G-buffer. Glass and water draw later, in the transparent pass, after lighting, so by default they reflect only the sky probe.

A transparent material can opt in with its **Traced Reflections** checkbox. AlphaBlend and Water materials have it; it is off by default. When the view traces reflections with rays, the nearest surface of such a material in each pixel reflects the scene.

## How it works

1. **Reflection prepass.** After the G-buffer, the transparent pass's mesh draws run again with the `WOLF_REFLECTION_PREPASS` variant of `transparent_forward.slang`.
   - **What is kept:** the nearest front face of a flagged material in front of the opaque scene.
   - **Targets:** its depth, its shading normal, and its instance id with roughness, in an RG32F target. The reflection kernel reads roughness from green, as it does the G-buffer's material target. A surface with a clear coat writes the lower of its own roughness and the coat's; see `clear-coat.md`.
   - **Normals:** both the prepass and the final shading take their normal from the same functions, `ComputeStandardShadingNormal` and `ComputeWaterSurfaceFrame`, so reflections follow the water's ripples and the glass's normal map.
   - **Recording:** the prepass draws have their own indirect command set and pipelines, and their own environment constants buffer. The transparent pass rewrites its own buffer later in the frame, before the GPU runs either pass.
2. **Transparent trace.** The ray traced reflection kernel runs a second time, tracing from the prepass targets.
   - **Resolution:** the same as the opaque trace's.
   - **Cost:** pixels with no flagged surface see background depth and return at once.
   - **Screen reuse:** this checks hits against the opaque scene's depth (`sceneDepthHandle`), not the prepass's.
   - **Opaque reflections:** the surface behind the glass keeps its own traced reflection, so a car behind a shop window still reflects.
3. **Shading.** A transparent fragment uses the traced result only where it is the surface the prepass kept: its instance id and depth must match the prepass's at that pixel. There, the traced radiance replaces the sky's specular by its weight, as deferred lighting does for opaque surfaces. Anywhere else, and wherever the ray reached the sky, the sky probe stays.

## Cost

On the Forest demo at 2090×1150, with the main lake flagged and reflections traced at half resolution:

| Pass | Time |
| --- | --- |
| Transparent Reflection Prepass | 0.12 ms |
| Reflections (Transparent) | 3.9 ms; 0.27 ms with no flagged surface on screen |

The opaque trace takes 7.1 ms in the same view. Hit shading on the forest's alpha-tested foliage dominates both.

When the view traces reflections, the prepass and the transparent trace run every frame, flagged materials or not.

## Limits

- **Ray traced mode only:** the screen-space tracer has no transparent layer.
- **Mirror rays only:** with `Sampling = Stochastic`, transparent surfaces still trace one mirror ray, blurred by the GGX lobe's footprint. Their trace has no resolve or denoiser: the G-buffer's motion vectors describe the opaque surface behind the glass, and water's ripples change every frame, so temporal accumulation would ghost or smear. Water and glass are close to mirrors, where mirror rays are already correct.
- **One layer:** only the nearest flagged surface per pixel. Glass seen through glass, or a window seen through water, reflects the sky probe.
- **Transparents in reflections:** the ray tracing scene leaves out alpha-blended materials, so reflections show no glass or water.
- **Reflections from below:** water seen from below reflects itself (`water.md`), not the traced scene.
- **Upsampling:** at half resolution the result is filtered bilinearly. Water and glass are mostly flat, but at a flagged surface's edge the reflection can bleed a pixel or two.
