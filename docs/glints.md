# Glints

Glints are the sparkle of separate flakes in a surface: metallic paint, sand, snow, granite. Close by, single flakes flash as they face the sun. Further away more of them share a pixel, and they blend into the surface's smooth highlight.

Opaque and AlphaTest materials have a **Glints** checkbox, and so does every terrain layer. It is off by default.

| Setting | Meaning |
| --- | --- |
| Flake Size | The size of a flake in millimetres. Smaller flakes are more numerous and blend together sooner. |
| Glint Brightness | How many times brighter a flake is than the sun's highlight on a polished surface. Flakes get rarer by as much as they get brighter. |

In code these are `Material.Glints`, a `GlintShading`, and `TerrainLayerDefinition.Glints`.

Good starting points are the defaults, 0.5 mm and 10, for paint, and 1 mm and 10 to 40 for sand. Below about 0.1 mm a pixel covers so many flakes, even at arm's length, that little but fine grain is left.

**Glints add no light.** They break up the highlight the surface already has, so they show where that falls: in a tight spot on smooth paint, and over the whole sunlit ground on sand, most of all toward a low sun.

## Method

After Deliot and Belcour, [Real-Time Rendering of Glinty Appearances using Distributed Binomial Laws on Anisotropic Grids](https://arxiv.org/abs/2306.05051) (2023). `glints.slang` holds all of it.

The smooth highlight uses the share of a surface's facets that face halfway between the light and the viewer. Glints count them instead. A pixel covers a number of flakes, each faces the light with a small probability, and the count is a random number from that binomial distribution. The result is a ratio to the smooth highlight, 1 on average.

Random numbers belong to cells of a grid over the surface, so a flake stays where it is. There is a grid for every scale, stretch and orientation of a pixel's footprint, and a pixel divides its flakes over the four that enclose its own. That gives the same cost at any angle and density, and no visible change from one grid to the next. A second grid, over half vectors, decides which flakes flash as the camera turns.

It differs from the paper in four ways:

- **Brightness is absolute.** The paper scales a flake by the highlight of its own surface. Rough sand has almost no highlight, so its flakes stayed invisible at settings that were dazzling on paint. A flake is a mirror whatever it lies in, so ours is relative to a polished surface, the sharpest highlight `AccumulateLight` draws.
- **Counts keep the exact mean and variance** of the binomial distribution, where the paper's approximation is a few percent too bright at middling counts.
- **A pixel never covers less than one flake,** so flakes keep their size up close.
- **The angle a flake flashes over follows from its brightness,** rather than being a setting of its own.

## In the frame

Deferred lighting has no UVs, so the G-buffer shaders do the counting, for the sun alone. They write the ratio to the alpha of the emissive target, where every other surface writes 1. Deferred lighting multiplies the sun's highlight by it, under a clear coat if there is one. A decal that writes material properties covers glints.

- **Meshes** place flakes by UV, sized in world space, so stretched UVs do not change them. A material's settings are packed in the first shading word of the material table.
- **Terrain** places them by position within the tile, on the axis plane the ground faces most. There are no UV seams, and they stay precise far from the origin. Where layers with glints blend, the one that covers the most sets the flakes, and all of them together how far they show. A layer's settings are packed in its row of the layer table.

### Without glints

The counting costs time in every pixel of a shader that has it, so the G-buffer lanes have a second set of pipelines, compiled with `WOLF_GLINTS`. `GpuMaterialFeatures` counts the materials and terrains with glints, and `GpuDrawPass` switches the lanes, meshes and terrain apart, in the frame that changes. This adds no draw lanes, of which all 32 are in use. The first glints in a scene create the pipelines, which can cost that frame some time.

## Validation

- `GlintShaderTests` runs the shader on Metal over 260,000 pixels a case. The average brightness is that of the smooth highlight within 6% over 50 combinations of pixel size, stretch and light angle. Many flakes converge to the smooth highlight, a changing footprint causes no jumps, and flakes are equally bright in rough and smooth surfaces.
- `GlintTests` covers the way from the asset to the GPU tables, and the shader variants.
- **Cost** on an M3 Max at 2090×1150, median of 60 frames, alternating the shaders with and without glints:

| View | Pass | Without | With |
| --- | --- | --- | --- |
| Sand over most of the screen | GBuffer | 1.98 ms | 3.05 ms |
| Painted sphere filling half the height | GBuffer | 0.11 ms | 0.41 ms |
| Bistro, no glints in the scene | Deferred Lighting | 2.49 ms | 2.53 ms |

- **Still camera:** no pixel of the sand view changed by more than 20/255 between two frames; the mean change was 2.3/255, against 0.5 without glints.
- **Not run on D3D12.**

## Limits

- **The sun only.** Point lights, and the sky and its softboxes, light the smooth highlight. Kneiphof and Klein, [Real-time Image-based Lighting of Glints](https://arxiv.org/abs/2507.02674) (2025), extend the method to environment maps.
- **Not in reflections, on transparent surfaces or on impostors.**
- **UV seams** show as a change of pattern on meshes, though not of brightness.
- **Very bright flakes in rough surfaces:** a flake can outshine its own surface's highlight 60,000 times at most, which the G-buffer's half floats can hold. On a fully rough surface that is a brightness of about 95.
