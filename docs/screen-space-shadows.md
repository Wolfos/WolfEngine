# Screen-space shadows

`ScreenSpaceShadowPass` marches the depth buffer from each pixel toward the light that casts the shadow maps, and writes how visible that light is. `RenderConfig.ScreenSpaceShadows` holds the settings; they are off by default.

They solve two problems:

- **Grass.** Drawing dense detail foliage into the shadow maps is expensive, and the maps are too coarse for the shadows between blades. Without them grass is lit evenly down to its roots, and ambient occlusion cannot help because it only darkens indirect light.
- **Distant objects.** Shadow maps stop at `ShadowMaps.MaxDistance`. Trees beyond it had no shadows at all.

## Near and far strength

`NearStrength` applies within the range of the shadow maps and is below 1, which stands in for the light that thin blades let through. `FarStrength` applies beyond it and is 1, to match the shadow maps that ended.

Over the last `FadeDistance` before `ShadowMaps.MaxDistance` the shadow maps fade out while the strength goes from near to far. `ComputeShadowMapFade` in `common_lighting.slang` gives both their position, so they cannot drift apart. Without screen-space shadows the shadow maps still end abruptly, as before.

Deferred lighting uses the darker of the two shadows. They find many of the same occluders, and multiplying them would darken those twice.

## The ray

- Its length is a fraction of the view's height at the pixel's depth, so it covers a similar number of pixels everywhere: centimetres in nearby grass, metres on a distant tree. The assumed thickness of occluders scales with it.
- It never takes more than one step per pixel, so short rays cost less than `StepCount`.
- An occluder has to be nearer than the ray and also stand above the receiver's own plane. The second test keeps ground seen at a grazing angle, where depth changes by metres within a pixel, from shadowing itself.
- Start positions are jittered. The pattern changes every frame with temporal anti-aliasing, which averages it, and is fixed without.

## Limits

- Only what is on screen casts a shadow, so shadows can disappear as their caster leaves the view.
- The light is the one the shadow maps chose, so shadow maps have to be on.
- Transparent surfaces, reflections, DDGI and fog use the shadow maps only.

The "Screen Space Shadows" scene debug view shows the result with the strength applied.
