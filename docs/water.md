# Water

Rivers, lakes and the ocean are **water bodies**: a component with a Water material, shaped by a [spline](splines.md) on the same entity for a river's centreline or a lake's outline, or by its waves for the ocean. Everything else is built from those whenever they change, never each frame:

- **Render meshes.** Each river or lake gets meshes split into chunks, each with a coarser level of detail, drawn and culled through the GPU-driven pipeline like any mesh. The ocean is drawn with a grid that follows the camera.
- **The water map.** World-space tiles store surface height, flow, foam and which water it is. Under-water fog and the water shader read it.
- **Queries.** `IWaterQueries` tells gameplay the surface height, current and normal at a point, from the same map and the ocean's waves.

A ripple simulation and boat exclusion masks are not built yet; see the end.

## Water bodies

`WaterBody` (`WolfEngine/Water/WaterBody.cs`) has a `Kind`, a `Material` and, for an ocean, its waves. A river's or lake's points are on the entity's `Spline`, in its local space. Adding a water body in the editor adds the spline too, with three **water channels**: `Width` in metres, `FlowSpeed` in metres per second and an extra `Foam` from 0 to 1.

- **River.** The spline runs from upstream to downstream along the centre of the surface, read as a path whether or not it is closed. The channels set the width, flow and foam at each point. The surface height comes from each point's Y, so a river slopes downhill. A steep stretch is a waterfall: it draws as a vertical sheet of mesh and foams because it is steep.
- **Lake.** The spline is the outline, in either winding, read as an outline whether or not it is closed; only X and Z are read. With `Linear` interpolation the outline is exactly the points, as for imported lakes; with `CatmullRom` it is the sampled curve. The surface is flat at the entity's height.
- **Ocean.** Endless, at the entity's height, its sea level. It needs no spline; `Ocean` holds its waves. A world has one ocean: further ones are ignored. See [The ocean](#the-ocean).

`WaterRiverPath` samples a river's spline into an evenly spaced centreline, 1 m apart, through `SplineMath.Sample`: a centripetal Catmull-Rom curve through every point, so sparse authored points bend smoothly, and dense imported ones are followed exactly. Across the flow is always horizontal, even on a waterfall. The meshes and the water map are both built from these samples, so what is drawn and what the map says agree.

**Editing.** Select a river or lake and the scene view shows the spline tool: the curve, its points and, for a river, both banks. Click a point to move it with the gizmo, shift-click the curve to add one, press Delete to remove the selected one, and edit its channels or snap it to the terrain in the panel. A lake's points stay flat at its surface. See [splines](splines.md#editing).

**Migration.** Bodies were saved with their own `Points`, each with a width, flow speed and foam. Opening a project moves them onto a spline with the water channels (`WaterSplineMigration`): a river's spline is open and Catmull-Rom, a lake's closed and linear, so both draw exactly as before. An ocean had no points and gets no spline.

`WaterMeshBuilder` makes the meshes:
- A river's quads are up to 0.75 m across and 1 m along, split into 32 m chunks.
- A lake is ear-clipped, and its triangles are grouped into 32 m cells.
- UVs are in metres: along and across a river, X and Z on a lake. The tangent runs along U.

## The water map

`WaterMap` stores 64 m tiles of 0.5 m texels. Each texel holds height, flow X and Z, foam and look; a height of −1e30 means no water.
- **Rivers** fill the quads their mesh is built from: between consecutive samples, out to half the width along each sample's across direction, plus half a texel. Each quad is filled by scanline, so a texel is visited about once however wide the river is. Ends are square, like the mesh. Where a tight bend folds quads over each other, a texel takes the segment it is relatively nearest to.
- **Lakes** fill the texels inside their outline.
- **Overlaps:** where bodies overlap, the higher surface wins.
- **Steep stretches:** river stretches steeper than 45° are left out. A waterfall's face is nothing to be under, and leaving it out keeps the pool below from reading as submerged.

`WaterRuntimeCache` keeps each body's meshes and draws each world's map:
- **Rebuilds:** it rebuilds a body's meshes when its spline changes.
- **One map per world:** the map is the one the engine builds for gameplay's queries (the per-world state in `WaterQuery`), so the rivers and lakes are rasterised once for both. That map stores each body's slot as its texels' look; the renderer turns slots into its looks with `WaterMap.WithLooks`, which shares the tiles. A body without a Water material reads as the first look.
- **Every frame:** it touches each chunk's draw and hands the frame a `WaterFrame` with the maps and the **looks**.
- **Looks:** a look is each Water material's absorption and colour. Under-water fog uses the look of the water the camera is in.

## The ocean

**Waves.** `WaterOceanWaves` builds eight Gerstner waves from the body's `WaterOceanSettings`:
- **Wave height** is the most they raise or lower the surface together. Each wave is as steep as the others, so its height is in proportion to its length.
- **Wavelength** is the longest wave's. Each next one is 0.78 times as long, down to under a fifth.
- **Direction** is where they travel, 0° toward +Z and 90° toward +X. Their directions fan out over the **spread** in a fixed pattern.
- **Choppiness** pushes each point sideways by up to its wave's height, which sharpens crests. A steep sea is held at three quarters of the push at which crests fold over.

Directions and phases are fixed, so the same settings always make the same sea. Each wave moves at its deep-water speed. Their phases are worked out in double precision on the CPU and handed to the shader each frame, so the waves move as smoothly after hours as after seconds.

**The water clock.** The waves move with the world's water clock, `IWaterQueries.GetTimeSeconds`. `WaterSystem` advances it by each frame's game time: the editor registers one for the authoring scene and one for Play mode, and the runtime one for the game. A paused game stops it. `IWaterQueries.SetTimeSeconds` sets it, such as when loading a save, and with `hold` keeps it there for captures and tests.

**The grid.** `WaterOceanGrid` is a square grid around the camera, out to 16 km:
- **Rings.** The centre is 32 m across with vertices every 0.5 m. Each of the ten rings around it is twice as wide and twice as coarse.
- **Snapping.** The vertex shader places every vertex itself, snapping it to the camera on its own spacing, so vertices stay on fixed points of the sea and the waves do not swim. A ring's outer edge snaps on the next ring's spacing and lands on its inner edge. Every other vertex along it takes the average of its neighbours' waves, so the rings never crack.
- **Distance.** Each wave is drawn whole out to four of its wavelengths from the camera and fades out by eight, where the grid is too coarse for it.
- **Culling.** The centre and each ring's four strips are separate meshes, placed at the camera for culling, with bounds as tall as the waves.
- **Marking.** Grid vertices have a zero normal, which is how the `WOLF_WATER` vertex shader tells them from rivers and lakes. Their texture coordinates are their position on the calm sea in metres, as on a lake.

**Shading.** The ocean uses the water lane like any water. Its normals come from the waves, with the material's ripples on top. Where it meets the shore it fades in over the material's shore fade. Steep crests foam, as steep river stretches do.

**Under water.** The ocean is not in the water map, as it has no edge. Under-water fog asks for the ocean's height at each pixel's near-plane point, with the same search as the CPU. It takes the higher of the ocean and the map, and skips the waves for points above the highest crest.

**Limits.**
- Anything below sea level is under the ocean, such as a cellar near the coast. Exclusion volumes would fix this; they are not built.
- Waves do not calm near the coast.
- The grid does not scale with the camera's height.
- Only one ocean is drawn per frame, from the first world in it that has one.

## Queries

Gameplay asks through `IWaterQueries`, an engine service: take it as a constructor parameter of a gameplay system or service.

```csharp
public sealed class SwimSystem(IWaterQueries water) : IUpdate
{
	public void Update(float deltaTime, World world)
	{
		foreach (var entry in world.View<Swimmer, WorldTransform>())
		{
			if (water.TrySample(world, entry.Second.Position, out var sample) && sample.IsSubmerged)
			{
				// Float, drift with sample.Flow, and so on.
			}
		}
	}

	public WorldTag GetTag() => WorldTag.Game;
}
```

`IWaterQueries.TrySample(world, position, out sample)` answers for a world's water at a point:
- **Height:** the surface height.
- **Depth:** how far the point is below the surface, negative above it. This is not how deep the water is.
- **Normal:** the surface normal.
- **Flow:** a river's current in metres per second. It is zero on lakes and the ocean.
- **Foam**, and whether the surface is the ocean's.

Where there is no water at all, it returns false. An overload takes a time on the water clock instead of now.

**How it answers.**
- **Rivers and lakes** come from a water map built from the world's bodies, read the way the renderer reads it, with the slope across a metre for a river's normal.
- **The ocean** is its exact wave sum. The waves push the surface sideways, so a few Newton steps find which point of the calm sea ends up at the queried position, then its height and normal there. Near the camera that is what is drawn; far out, the drawn grid has flattened the short waves.
- **Overlaps:** the higher surface wins, as in the map.

**Cost.** A query is a few map lookups, plus about forty wave evaluations with an ocean, so it can be called many times a frame. The map is checked against the bodies once per frame, on the first query after `WaterSystem` runs, and rebuilt only when a river or lake was added, removed, changed or moved. A world no `WaterSystem` runs, such as in a test, is checked on every query.

**What it reads.**
- Queries read every enabled, valid body, whether or not it has a Water material to draw with, so gameplay does not depend on what is loaded for rendering.
- The renderer draws from the same map, so it is built once per world. Gameplay reads it with every look as 0.
- Like the map, they leave out river stretches steeper than 45°, so a waterfall's face is not water to swim in.

**Threads.** `IWaterQueries` is for the game thread. `IWaterQueries.GetSurface(world)` returns an immutable `WaterSurface` that any thread can sample.

**Implementation.** The engine registers `WaterQueries`, an internal class that answers from the per-world state in the internal `WaterQuery`: the same state `WaterSystem` advances and the renderer draws from. A gameplay module can register its own `IWaterQueries` to replace it for gameplay; the renderer keeps drawing the engine's water.

Swimming, buoyancy and drifting with the current belong to the game, built on these queries.

## Rendering

- **Window.** Each view uploads a 512-texel window of the map around the camera, 256 m on a side, as two textures: R32F height and RGBA16F flow, foam and look. The window moves in 32 m steps and is uploaded again only when it moves or the map changes (`WaterViewState`). It is stored toroidally, a global texel at its coordinates modulo 512, so a move fills only the texels that came into view rather than the whole window.
- **Ocean.** The frame's ocean reaches the water lane and under-water fog as `WaterOceanParams` in their constant buffers: sea level, and each wave's direction, length, height, sideways push and phase (`WaterViewState.WriteOcean`).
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

## Automation

- **`set_water_ocean`** makes an entity of the active scene an ocean, in memory, with a Water material and waves.
- **`sample_water`** returns what `IWaterQueries` answers at a point.
- **`set_water_time`** sets the water clock, and with `hold` keeps it there.

To check that queries match the drawn surface:
1. Hold the clock.
2. Sample a point.
3. Put a marker at the sampled height, or the camera, and capture.

## Not built yet

- **Ripples:** a simulation that splashes write into, drawn as extra displacement and normals.
- **Boat exclusion masks:** keeping water out of hulls, and the ocean out of rooms below sea level.
- **Ocean near the coast:** waves calming in shallow water and harbours, and breaking on the shore.
- **Authoring:** carving terrain under a new river.
- **Detail foliage under water:** detail foliage still grows on lake beds.
- **Swamp detail:** the swamps' floating duckweed.
- **Transparents under water:** transparents drawn under water before the water lane are hidden by its refraction.
