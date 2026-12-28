# Path traced reference

The "Path Traced Reference" scene debug view shows the ordinary image with its indirect diffuse light path traced instead of taken from the DDGI probes or the final gather. Use it to judge changes to global illumination: compare it with "Final Color" from the same camera. An image can look plausible and still be several times too bright.

Select it in the Scene window's view menu, or with `set_scene_debug_view("path-traced-reference")`. `capture_frame` then captures it. It is listed when ray traced DDGI is enabled, whether or not the final gather is.

## How it works

`PathTracedReferencePass` traces one path of up to 16 bounces per pixel per frame and averages the paths in 32-bit floats. The average restarts when the camera, the sun, the resolution or the ray tracing scene changes, so keep the view still. Grain halves with every four times as many frames; a few hundred are enough for a bright room, a dark one needs more. A frame takes around 0.1 s on an M3 Max at 2090 by 1150.

It writes the texture the final gather would, so everything after it is the ordinary pipeline. While the view is not selected, the pass is not in the graph and its history is not allocated.

Set a fixed exposure (`set_exposure`) before comparing captures, or auto exposure hides a difference in brightness.

## What it does not cover

- Specular light. Reflections still come from the reflection pass, the probes and the sky.
- Lights the probes and the final gather leave out too: local lights contribute no indirect light. Both sides light with the primary directional light, the sky and emissive surfaces.
- Ambient occlusion still darkens the result, as it does the final gather's. Turn it off for a strict comparison.
- A scene with moving ray traced geometry, which restarts the average every frame. Compare in Edit mode, or with Play mode paused.
