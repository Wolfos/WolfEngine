# Water

Rivers and lakes are **water bodies**: a component holding a river's centreline or a lake's outline, with a Water material. Everything else is built from those points whenever they change, never each frame:

- **Render meshes.** Each body gets meshes split into chunks, each with a coarser level of detail, drawn and culled through the GPU-driven pipeline like any mesh.
- **The water map.** World-space tiles store surface height, flow, foam and which water it is. Under-water fog and the water shader read it.

This is the first of three parts. The ocean (a third body kind with waves on a camera-centred grid) and interaction (CPU height sampling, a ripple simulation, boat exclusion) build on the pieces below.

## Water bodies

`WaterBody` (`WolfEngine/Water/WaterBody.cs`) has a `Kind`, a `Material` and `Points`, all in the entity's local space.

- **River.** Points run from upstream to downstream along the centre of the surface. Each sets a `Width`, a `FlowSpeed` in metres per second and an extra `Foam`. The surface height comes from each point's Y, so a river slopes downhill. A steep stretch is a waterfall: it draws as a vertical sheet of mesh and foams because it is steep.
- **Lake.** Points are the outline, in either winding; only X and Z are read. The surface is flat at the entity's height.

`WaterRiverPath` samples a river into an evenly spaced centreline, 1 m apart. It uses a centripetal Catmull-Rom curve through every point, so sparse authored points bend smoothly, and dense imported ones are followed exactly. Across the flow is always horizontal, even on a waterfall. The meshes and the water map are both built from these samples, so what is drawn and what the map says agree.

`WaterMeshBuilder` makes the meshes:
- A river's quads are up to 0.75 m across and 1 m along, split into 32 m chunks.
- A lake is ear-clipped, and its triangles are grouped into 32 m cells.
- UVs are in metres: along and across a river, X and Z on a lake. The tangent runs along U.

## The water map

`WaterMap` stores 64 m tiles of 0.5 m texels. Each texel holds height, flow X and Z, foam and look; a height of −1e30 means no water.
- **Rivers** fill texels within their width of each segment, nearest segment first.
- **Lakes** fill the texels inside their outline.
- **Overlaps:** where bodies overlap, the higher surface wins.
- **Steep stretches:** river stretches steeper than 45° are left out. A waterfall's face is nothing to be under, and leaving it out keeps the pool below from reading as submerged.

`WaterRuntimeCache` keeps each body's meshes and each world's map:
- **Rebuilds:** it rebuilds a body's meshes when its points change, and the world's map when any body changes or moves.
- **Every frame:** it touches each chunk's draw and hands the frame a `WaterFrame` with the maps and the **looks**.
- **Looks:** a look is each Water material's absorption and colour. Under-water fog uses the look of the water the camera is in.

## Rendering

- **Window.** Each view uploads a 512-texel window of the map around the camera, 256 m on a side, as two textures: R32F height and RGBA16F flow, foam and look. The window moves in 32 m steps and is uploaded again only when it moves or the map changes (`WaterViewState`).
- **Water Refraction Copy.** Before transparents, a compute pass copies the lit scene and its linear view depth (`water_screen.compute.slang`).
- **Water lane.** Water materials draw in the transparent pass's Water bucket, the `WOLF_WATER` variant of `transparent_forward.slang` (helpers in `water_surface.slang`):
  - **Ripples:** the normal texture moves along the flow by the two-phase flow-map method. Flow comes from the water map, turned into UV space by the tangent frame; steep surfaces also run downhill.
  - **What is under it** is refracted, absorbed per colour over the distance light travels through the water, and mixed with the material's colour lit by the sun and sky.
  - **Reflection:** sky and sun reflect with water's Fresnel. With the material's Traced Reflections on, the scene reflects too; see `transparent-reflections.md`.
  - **Foam** comes from the map, from steepness and from a thin shoreline band.
  - **Edge:** the surface fades in over `ShoreFadeMeters` of depth, so it never needs to meet the terrain exactly.
  - **From below:** the scene above shows through Snell's window, and beyond it the water reflects itself.
- **Underwater.** After transparents, a compute pass tests each pixel's point on the near plane against the map's height. Pixels below the surface are fogged by their look over the distance to the scene, or to the surface when looking up. A thin dark line marks the waterline where the camera is half submerged.

On the Forest demo at 2090×1150, the refraction copy takes 0.12 ms and the underwater pass 0.08 ms. The transparent pass, with all of its water, takes 0.33 ms.

## Water materials

A Water material (`MaterialAssetType.Water`) is transparent and two-sided:
- **Colour:** the light the water scatters back.
- **Normal texture:** the ripples.
- **Albedo texture:** the foam pattern.
- `WaterMaterialSettings` holds absorption per metre, foam amount, normal tiling, refraction strength, shore fade and flow normal strength.

On the GPU they share the shading-model words with foliage; see `GpuWaterMaterial`.

## Unity import

R.A.M. builds rivers and lakes as meshes, from splines and outlines kept in its own components. A package without R.A.M.'s scripts keeps only the meshes.

**Export.** The exporter writes every renderer with a `/Water/` shader as world-space mesh data, with the material's colours and textures. A surface split into parts under its parent is written once, from the parent.

**Import.** `UnityWaterConversion` rebuilds the bodies:
- **Rivers:** a river is a strip of rows. Each row becomes a point, with its centre, width and mean height. Points run downhill, and flow speed grows with slope.
- **Lakes:** a lake is flat; its boundary loop, after welding, is the outline.
- **Materials:**
  - R.A.M.'s shallow colour becomes the scatter colour.
  - Absorption is estimated from the deep colour: the channels it has least of are absorbed most.
  - Swamp shaders absorb three times as strongly.

`import_unity_scene` adds the water. `import_unity_water` adds or replaces only the water in an existing scene.

## Not built yet

- **Authoring:** editing points in the scene view, and carving terrain under a new river.
- **Detail foliage under water:** detail foliage still grows on lake beds.
- **Swamp detail:** the swamps' floating duckweed.
- **Transparents under water:** transparents drawn under water before the water lane are hidden by its refraction.
