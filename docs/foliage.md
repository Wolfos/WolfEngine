# Foliage

Status: phase 1 (placed foliage) and most of phase 2 (detail foliage) built, and collision from phase 5; the rest of phases 3 to 5 are proposals.

WolfEngine draws foliage as ordinary entities with mesh renderers. This document proposes a foliage system for open worlds: how foliage is stored without entities, how it reaches the GPU-driven draws, shadows and the ray-tracing scene, how it is authored, and the order to build it in. It builds on mesh LOD (see `mesh-lod.md`), which was designed with this system in mind.

## Why

The Foliage project's `ForestStress` scene has 250 trees, 3,000 grass clumps and 800 ferns as about 4,000 entities. A real forest needs two to three orders of magnitude more.

Entities stop scaling there, for three reasons:

- **GPU memory.** A `GpuInstanceData` record is about 224 bytes. A beech tree with trunk, leaves and billboard renderers is three of them, so 100,000 trees take about 67 MB before any visible lists.
- **CPU sync.** Every renderer is a `DrawRecord` in `GpuDrawDatabase`, found through dictionaries and touched by the gather. At hundreds of thousands of renderers that is real frame time, even when nothing changes.
- **The handle limit.** Draw handles have a 20-bit index, so the instance table holds at most about a million records. Grass alone exceeds that over a few square kilometres.

## Goals

- Hold 100,000 or more placed objects (trees, bushes, rocks) per terrain with no CPU work per instance per frame.
- Draw dense ground cover (grass, flowers, small plants) out to a configurable distance without storing it per plant.
- Reuse GpuDraw's batches, materials, passes and mesh LOD, including LOD groups, rather than a second renderer.
- Shadows and ray tracing that agree with what the camera sees, within per-type distance limits.
- Live editing: a brush stroke or a density change shows on the next frame.

## Non-goals for the first version

- **Runtime changes by gameplay**, such as chopping a tree. Instances keep stable ids, (tile, cell, index), so a per-cell removal mask and promotion to an entity can be added later without a format change.
- **Streaming.** Data is laid out per tile and cell so it can be paged later, but a terrain's foliage loads with the terrain.
- **Detail foliage on meshes.** Ground cover grows on terrain only. Moss on rocks and plants on mesh cliffs are placed foliage.
- **Interaction**, such as grass bending around the player.
- **Generated impostors.** The last level of a type is its authored billboard, as in mesh LOD. Built since: a type's prefab can end in a baked octahedral impostor, which placed and detail foliage draw like any other renderer; see `impostors.md`.

## Model

Foliage comes in two tiers. They differ in how instances come to exist, not in how they are drawn.

| | Placed foliage | Detail foliage |
| --- | --- | --- |
| Examples | Trees, bushes, rocks, large ferns | Grass, flowers, small plants |
| Typical count | 10⁴–10⁵ per km² | Millions per km², 100,000–300,000 near the camera |
| Stored as | An instance list per cell | Nothing per plant: biomes on terrain layers, plus painted overrides |
| Instances created | When authored | On the GPU every frame, near the camera |
| Ray tracing | Within a distance per type | Never |
| Collision | Static bodies near physics observers (see [Collision](#collision)) | Never |

### Foliage type

A `FoliageType` is a data asset describing what a piece of foliage is, independent of where it grows:

- the prefab it draws, usually a model or prefab with a `LodGroup`;
- a cull distance, a shadow distance and a ray-tracing distance;
- for detail use, the distance over which it thins out and shrinks away.

Where and how densely it grows (scale range, normal alignment, slope and height limits) belongs to the placement that uses it: a brush for placed foliage, a biome entry for detail. One type can therefore be both a placed tree and, in a sapling biome, detail.

A type's prefab is flattened into a type record when loaded: its renderers, each with mesh, material and `LodGroupMember` range, and the group's thresholds and bounds. Renderers in the prefab must sit in its local space; anything else on the prefab (scripts, lights, colliders) is ignored for drawing. Its colliders give the type its collision; see [Collision](#collision).

### Terrain foliage

A terrain's placed foliage lives in its terrain asset, `TerrainAsset.Foliage` (`TerrainFoliageData`), split by terrain tile (see `terrain.md`). Each tile's foliage is its own file next to the tile's heights, so a brush stroke does not rewrite a heightmap file, a sculptor and a foliage painter can work on the same tile at once, and two painters on different tiles never touch the same file. Any number of terrains in a scene can have foliage.

It holds:

- the foliage types its instances use, as asset references in one list the tiles share, so instances store a small type index. Everything else shared by the tiles is reached through the terrain asset rather than copied per tile: biomes through its layer set (`TerrainAsset.LayerSet`, a biome per layer), and cull, shadow, ray-tracing and footprint settings through the types in the list. Wind is global (`RenderConfig.Wind`) with a mode per material;
- per tile, a grid of cells starting at the tile's corner, so no cell straddles a tile edge (`CellSizeMeters`, 64 m by default);
- per cell, its placed instances;
- per cell, the detail override paint, stored sparsely: only cells and types that were painted (not built; the file reserves its place).

See [Tiles](#tiles) for ownership, ids, files and the API.

### Placed instance

A placed instance is 16 bytes:

| Field | Encoding |
| --- | --- |
| Position | Three 16-bit unorm values across the cell's bounds, about 1 mm over 64 m |
| Rotation | A 32-bit packed quaternion (smallest three) |
| Height scale | A 16-bit float, along the type's Y axis |
| Type | A 16-bit index into the terrain's type list |
| Width scale | A 16-bit float, along the type's X and Z axes; zero means the same as the height scale |

100,000 trees are 1.6 MB. Foliage does not move, so there is no previous transform; motion vectors come from the camera, plus wind.

### Biomes

A `FoliageBiome` is a data asset holding a list of detail entries. Each entry has:

- a `FoliageType`;
- a density, in plants per square metre;
- scale and tint ranges;
- Set a positive `ClumpSizeMeters` and `ClumpStrength` to enable clumping. Negative `PatchCoverage` keeps the original continuous modulation. Values from 0 to 1 select an approximate area fraction before terrain filtering. Strength 1 leaves the gaps empty. Density controls plants per square metre inside patches.
- Give variants matching size, coverage, feather and `PatchSeed` (1–255) to share patches while retaining independent placement. Zero uses the type seed. `PatchFeather` sets the transition half-width in noise units, with zero for hard edges. Smaller coverage still incurs candidate generation across the full window.
- slope and height limits;
- how far it aligns to the terrain normal.

`TerrainLayerDefinition` gains `AssetRef<FoliageBiome> Biome`. A layer without a biome grows no detail. Several layers can share one biome, and because density is blended by layer weight, two such layers give continuous coverage across their boundary: only the albedo changes there.

The entry list is typed, so a placed entry kind ("a beech every 12 m on this layer, never on slopes over 30°") can be added later for procedural placed foliage without changing the format.

## Tiles

Foliage follows the terrain's tiles. The model is `TerrainFoliageData` on `TerrainAsset.Foliage`; everything below is in `WolfEngine/Foliage/TerrainFoliageData.cs`, `TerrainFoliageMigration.cs` and `AssetPipeline/TerrainFoliageSerializer.cs`.

### Ownership and ids

- Instance positions and rotations stay in the terrain entity's local space, as heights are; they are not relative to their tile.
- An instance belongs to the tile that contains its root position (`ResolveTile`). On the edge between two tiles that is the tile with the larger coordinate, as `TerrainTileLayout.GetTileAt` has it; on the grid's outer edge, where that tile does not exist, the tile inside the grid. An instance past every tile, such as one placed past a terrain's edge before tiles existed, belongs to the nearest tile.
- Each tile's cell grid starts at its corner with the smallest coordinates: cell (cx, cz) of tile t covers `GetTileMinCorner(t) + (cx, cz) * CellSizeMeters`. A tile whose size is not a multiple of the cell size has narrower last cells. An instance stored past its tile's edge has a cell index outside the tile's grid.
- An instance's id is `FoliageInstanceId(tile, cellX, cellZ, index)`, its index in the cell. Saving, loading and cooking keep every id; editing a cell can renumber that cell's instances only.
- Cells (`TerrainFoliageCell`) are immutable once made; an edit replaces a cell. Holding a cell is therefore a snapshot of it, which is what undo keeps.

### Files

```
Forest.terrain                   "Foliage": { "CellSizeMeters": 64, "Types": [ type asset ids ] }
Forest.tiles/x3_y-2.foliage      tile (3, -2)'s placed instances
```

- The header's `Foliage` object holds what the tiles share: the cell size and the type list. A terrain without foliage leaves it out.
- A `.foliage` file is `WETF`, version 1: the tile coordinate, the cell size its cells were made with (checked against the header), the cell count, then per cell its X and Z, its quantisation bounds (two `Vector3`s), its instance count and its 16-byte packed instances, in id order. Then the detail override paint section: a count of painted cells, always zero until the brush exists. A tile without foliage has no file.
- `TerrainAssetSerializer.Write` writes every tile's foliage and deletes foliage files of tiles without any; `Read` loads them after the tiles. Foliage files of tiles the header does not list are ignored. The import hashes them with the tile files, and the terrain depends on its foliage types, so a game build includes them.
- The cooked terrain (`TerrainCookedSerializer`, version 2) carries the cell size, the type list and every tile's cells after the shared settings.

### Removing a type, a tile

- `RemoveType(index)` removes a type and its instances and renumbers the types after it, which rewrites every tile that has foliage of a later type. It is rare.
- Deleting a terrain tile deletes its foliage: the editor's tile tool (`TerrainTileAuthoringService.RemoveTile`) calls `FoliageAuthoringService.RemoveTileFoliage` and commits the returned edit with the tile's removal, and saving deletes the tile's `.foliage` file. Foliage of a tile the terrain no longer has is not drawn, and the next whole-terrain write drops its file.

### Migration

Scenes saved before tiles have a `TerrainComponent.Foliage` reference to a `TerrainFoliage` data asset, whose cells are on a grid centred on the terrain. `TerrainFoliageMigration.TryMigrate` moves it into the terrain asset the first time the terrain is drawn or edited, in memory, and only while the terrain asset has no foliage, so it runs once per terrain asset and a stale reference is ignored. The type list is kept as it was, so type indices do not change. A legacy cell whose instances all land in one tile cell, and share it with no other legacy cell, moves with its packed bytes unchanged, so its instances are bit-identical; that is every cell when the tile's half-size is a multiple of the cell size, as for the default 512 m terrain and 64 m cells. Other instances are packed again across their new cell, which moves them by under a millimetre. Legacy assets have no detail paint, so there is none to move.

The editor saves a migration when the scene is saved: `TerrainFoliageAssetService.MigrateLegacyFoliage` writes the header and every tile's foliage file and clears the component's reference. The old data asset is left on disk for the user to delete. Until then a cooked game migrates at load the same way.

### Validation

- **Migration.** Copies of the Foliage project's `ForestStressPlaced` (1,302 trees, ferns and grass on a 256 m terrain with 64 m cells) and `ForestDemoDetail` (5,365 imported trees plus 15 detail types) were captured with the engine before per-tile foliage, then migrated, saved and reloaded in a new editor process. `ForestStressPlaced` renders pixel-identical; `ForestDemoDetail` differs from the old engine by 0.003–0.009% of pixels, the same as two captures of the old engine differ.
- **Across a seam.** On the migrated `ForestStressPlaced` with a second tile added, one stamp across the tile edge writes both tiles' files, and removing the tile deletes its file while undo brings it back.
- **Footprints.** With a 2 m footprint on the imported tree types and 1 m on the plants, grass clears in disks around trunks and bushes and grows as before elsewhere.

### API

For importers and tools. Edit the in-memory `TerrainAsset` before creating it with `ITerrainAssetCreator.CreateTerrainAsset(folder, terrainAsset)`, which writes the header and every tile's foliage file; or edit a loaded terrain and save through the editor's persistence. Every method that places instances takes the `TerrainTileLayout`, from `TerrainAsset.GetLayout(tileSize)` or `TerrainComponent.TryResolveTileLayout`, since a migrated terrain may leave its tile size to the component.

| Need | API on `TerrainAsset.Foliage` |
| --- | --- |
| Types | `Types`, `AddType(AssetRef<FoliageType>)` (returns the index, or the existing one), `IndexOfType(Guid)`, `SetTypes(list)`, `RemoveType(index)` |
| Cell size | `CellSizeMeters`, settable while the terrain has no instances |
| Place instances by position | `AddInstances(layout, instances)` in the terrain's local space, `AddWorldInstances(layout, terrainLocalToWorld, instances)` in world space, `SetInstances(layout, instances)`; all return the tiles they changed |
| Where an instance goes | `ResolveTile(layout, localXZ)`, `ResolveCell(layout, localXZ)`, `GetCellCoordinates(layout, tile, localXZ)` |
| Read | `Tiles` (row by row), `TryGetTile`, `TerrainTileFoliage.Cells`, `GetCell(key)`, `GetInstance(FoliageInstanceId)`, `GetCellsInRegion(layout, min, max)` across tiles, `InstanceCount` |
| Edit cells | `ReplaceCell(key, instances)`, `RestoreCell(key, cell)`, then `MarkChanged()` |
| Tiles | `CaptureTile(tile)`, `ApplyTile(snapshot)`, `RemoveTile(tile)` (returns the snapshot) |
| Files | `TerrainFoliageSerializer.GetFoliagePath`, `WriteTile`, `WriteAll`, `ReadAll`, `Write`, `Read` |
| Migrate | `TerrainFoliageMigration.TryMigrate(component)`, `Migrate(terrainAsset, legacyAsset, layout)` |
| Biomes | Not on `Foliage`: set `TerrainLayerDefinition.Biome` on the layers of the terrain's layer set (`TerrainAsset.LayerSet`) |
| Footprints | `FoliageType.FootprintRadius`; masks from `TerrainFoliageOccupancy.Build(terrainAsset, layout)` |

#### Importing

An importer builds the terrain in memory and creates it once:

```csharp
var terrain = new TerrainAsset(name, heightSamples, heightSamples, layerTexels, layerTexels)
{
	TileSizeMeters = tileSize,
	HeightScaleMeters = heightScale,
	LayerSet = layerSet // whose layers name their biomes
};
// ... AddTile(coordinate, heightmap, layerIndices, layerWeights) per tile ...
var beech = terrain.Foliage.AddType(beechType);        // returns the type index instances use
var layout = terrain.GetLayout(tileSize);
terrain.Foliage.AddWorldInstances(layout, entityLocalToWorld, trees); // FoliageInstance in world space
creator.CreateTerrainAsset(folder, terrain);           // writes the header, the tiles and every .foliage file
```

The terrain component then needs no foliage reference: the foliage is the terrain asset's. `SetTypes(types)` replaces the list when the importer has it whole; an instance's `TypeIndex` is its type's index in the list.

Editor (`FoliageAuthoringService`): brush strokes (`BeginStroke`, `AppendStamp`, `EndStroke`), `SnapToTerrain`, `FollowHeightmapEdit(scene, entity, edits)` (one call per sculpt stroke with every tile it changed, as `TerrainHeightmapTileEdit`s; each instance is visited once and reads its height change from an edited tile containing it, so an instance on a shared edge moves once) and `RemoveTileFoliage(terrainAssetId, tile)`, which returns an undo entry for the caller to commit. `TerrainTileAuthoringService.RemoveTile` commits it with the tile's removal, so one undo brings both back. `TerrainFoliageAssetService` keeps the edited tiles until the scene is saved and writes only their `.foliage` files, plus the header when the type list changed.

## Detail density

At a point on the terrain, the density of a detail type is:

1. the sum, over the four layers in that layer-map texel, of layer weight times the type's density in that layer's biome;
2. times the entry's clumping noise;
3. cut by the entry's slope and height limits, evaluated from the heightmap;
4. replaced or scaled by override paint where the cell has any;
5. zero inside the footprint of placed foliage.

### Automatic layers

Layer index 0 in the layer map means "choose by slope", and the terrain shader resolves it per pixel. Detail generation must resolve it identically, or cliffs that render as rock grow the grass layer's biome. That selection moves into a shared Slang function called by both the terrain shader and detail generation.

### Override paint

Override paint is 8-bit density per type at 0.5 m per texel, about 16 KB per type for a painted 64 m cell. A brush either adds a type, removes a type, or clears all detail. Removal is stored as a multiplier, so a cleared path stays clear when its biome changes.

### Placed foliage exclusion

Each placed type has a footprint radius, so grass does not grow through rocks or trunks. The footprints are rasterised into an occupancy mask per cell when the cell loads and whenever its placed instances change. The mask is derived data and is not stored.

As built (`TerrainFoliageOccupancy`):

- `FoliageType.FootprintRadius` is the radius at a width scale of 1, in metres; an instance covers it times its width scale. Zero, the default, masks nothing, so existing content grows detail as before.
- Masks follow the placed cells: one per cell of a tile's grid that a footprint reaches, at about 0.5 m per texel (128 by 128 bits, 2 KB, for a 64 m cell). A footprint near a cell or tile edge is rasterised into every cell it reaches, on whichever tile, so a cell's mask holds its neighbours' instances, across tile edges too. Once streaming exists, a tile's masks must be rebuilt when a neighbour loads.
- One `uint` buffer per terrain holds a table with an entry per cell of every tile in the terrain's tile rectangle, then the masks. Detail generation reads it after finding the candidate's tile, before any height or layer sampling, and drops a covered candidate. Terrains without footprints bind a one-word buffer and skip the test.
- It is rebuilt whole when the terrain's foliage, tiles, tile size or a type's footprint changes (`TerrainFoliageOccupancyCache`), so a brush stroke rebuilds it once per stamp. That is a CPU pass over every placed instance with a footprint; per-cell rebuilding is the next step if large terrains make strokes slow.

### Stable generation

`DetailDensityLevels` on a foliage type selects 1–6 grids. The default of 1 preserves uniform density. Multi-level types use one continuous density curve. At four levels and 200 m range, density stays full to 12.5 m, eases to 25% at 25 m, then follows an inverse square curve. The final DetailFadeDistance smoothly reduces the remaining coverage to zero. Distances are before budget scaling. Width increases smoothly by up to 35% for multi-level types.

Each coarser grid inherits one deterministic child per 2×2 block. The finer grid skips that child, so each plant belongs to exactly one dispatch and keeps its placement as the camera moves. Each grid has the same tile count. Before tile rounding, L levels use L / 4^(L−1) of the candidate slots of a single grid at the same outer radius.

Detail candidates sit on a jittered grid in terrain space. Each candidate has a fixed random value derived from its position, and is kept while that value is below the density there. As a result:

- raising density only adds plants, and lowering it only removes them; existing plants never move;
- distance thinning and the quality setting lower the same cutoff, so the same plants disappear each time and nothing shuffles;
- near the end of its distance a type also shrinks to nothing, so the last plants fade out rather than pop.

## Collision

Placed foliage collides; detail foliage never does. The code is in `WolfEngine.Physics/Foliage/` and `PhysicsObserver.cs`.

### Shapes from the prefab

A type takes its collision from the colliders on its prefab (`FoliageTypeCollision`), read once per prefab the way placing it in a scene resolves them: box, sphere, capsule and mesh colliders on enabled entities, sized by their entity's scale and placed in the type's space, the space its renderers are flattened into. Sensors are left out, since an instance has no entity for a sensor callback to name, and a rigidbody on the prefab is ignored: foliage is static. A type without a solid collider has no collision. Each collider keeps its entity's `CollisionFilter` layer.

On an instance, each shape is placed by the instance's position, rotation and scale. Width scales a shape along the type's X and Z axes and height along Y, as drawing does, which is exact for a capsule standing up and a box turned about the vertical, the usual trunk. Other primitives scale each of their axes by how far the instance stretches it. Meshes are exact: one shape per type in type space, scaled per instance. The terrain's scale is taken as uniform, as the cull takes it.

### Bodies near observers

Bodies exist only near `PhysicsObserver`s, a component for the player and active NPCs with a radius (48 m by default). Each physics step, before the step, `FoliageCollisionStreaming` (called from `RigidbodySystem.PhysicsUpdate`) works per foliage cell:

- A cell gets bodies when an observer comes within its radius of the rectangle around the cell's instance roots, measured horizontally in the terrain's space, and keeps them until every observer is that radius plus 8 m away, so an observer on a cell's edge does not rebuild it every step.
- A cell's bodies are one static body per collision layer: a compound with a sub-shape per collider of each instance, whose user data is the instance's index in the cell. A forest cell therefore costs one broad-phase entry, and Jolt's body limit is not reached by tree count.
- Cells are immutable and replaced when edited, so a replaced cell rebuilds its bodies. A changed type list (`TerrainFoliageData.HeaderRevision`), tile layout or terrain transform rebuilds the terrain's. A disabled or removed terrain loses its bodies.
- The bodies are tracked per terrain and per (tile, cell) key, and live in `PhysicsWorldState.BodiesByBodyId` under the terrain's entity, so raycasts, shape casts, overlaps and contacts report the terrain for a foliage hit. Gameplay can't yet turn such a hit into the instance (see docs/physics.md); inside the engine, `FoliageCollision.GetShapesInRegion` around the hit point finds it.
- A query far from every observer does not see foliage, and a body appears on the step after an observer arrives.

The engine-internal `FoliageCollision.GetStats` and `GetActiveCells` report observers, active cells, bodies and shapes; the automation tool `get_foliage_collision_state` returns them.

### Shapes for the navmesh

`FoliageCollision` is internal to the engine; the navmesh bake is its consumer. `FoliageCollision.GetShapesInRegion(world, min, max, results)` lists, in world space, the shapes of every placed instance whose collision may reach into a box, whether or not bodies exist, with its terrain, its `FoliageInstanceId`, kind, pose, sizes, layer and, for a mesh, the mesh and its mesh-to-world matrix. An overload takes a terrain asset, layout and transform outside any world, for engine tools that load a terrain on its own. It uses the same placement as the bodies, so a navmesh built from it matches what collides.

### Validation

- Tests (`FoliageCollisionTests`): bodies appear near an observer and go once it leaves, with the margin; a type without a collider gets none; trunks stand on their instances on both sides of a tile edge and on it; a capsule sweep stops at a trunk; width and height scale a trunk; an edited cell rebuilds; region shapes need no observer.
- On an imported open-world terrain in Play mode, with the automation tools `set_physics_observer`, `raycast` and `cast_capsule`: with no observer, rays and sweeps pass through three birches; with an observer in the forest, a ray from the side meets the forest birch's trunk at its scaled radius, a ray from above meets the top of its capsule, and a 0.4 m capsule stops 0.4 m short of the trunk, all within a millimetre of the expected values, while the birches 500 m away stay open; with the observer on the tile edge at X = 1000, birches on tiles (0, 1) and (1, 1) do the same; removing the observer removes every body. The forest cells held 2 bodies and 21 shapes, the edge 3 bodies and 40.

## Rendering

Both tiers produce compact instances, and one cull path draws them into GpuDraw's batches.

### Placed foliage

Each cell's instances are uploaded once when the terrain loads, and again when an edit dirties the cell.

The cull runs in two stages, for the camera and for each shadow view:

1. **Cells:** each cell's per-type bounds against the view and the type's cull distance (or shadow distance, for shadow views).
2. **Instances:** an indirect dispatch over the instances of surviving cell ranges. Each instance is tested against the frustum, picks its group level with the phase 3 `SelectLodLevel` on its type's bounds and thresholds, and appends one visible entry per renderer whose `LodGroupMember` range covers that level, into that renderer's mesh-level batch.

If measurement shows a flat pass over all instances is cheap enough at the target counts, phase 1 can ship the instance stage alone and add the cell stage when it pays.

### Detail foliage

Once per frame, a compute pass walks the cells within the longest detail distance of the main camera. It evaluates density at each candidate, and writes the survivors as compact instances into a transient buffer with a fixed budget. The same cull then draws them for the camera and the shadow views. Generating once and culling per view keeps shadows consistent with the camera.

When the budget is full, further candidates are dropped, and the drop is reported in GPU draw diagnostics.

### Draw integration

Visible lists hold a `uint` per visible entry, the index of a `GpuInstanceData` record, which every geometry shader reads. Foliage entries set a high bit, and the shaders decode the transform from the compact instance and its type record instead. That touches every pass that reads instances: G-buffer, shadow map, and transparent forward for blended foliage, plus the ray-tracing hit shaders.

That decode path is the main cost of this design. In return, foliage needs about a seventh of the memory and no CPU work per instance.

Each foliage renderer and mesh level becomes a batch in `GpuDrawBatches`, created from the type records rather than from draw records. Its capacity is the number of instances of that type, for placed foliage, or its share of the budget, for detail.

### Shadows

Each type has a shadow distance, enforced by the cell and instance cull. Shadow views pick levels from the main camera, as in mesh LOD. Detail types default to no shadows, or to the nearest cascade only.

### Ray tracing

Placed foliage within a type's ray-tracing distance of the main camera enters the TLAS. The CPU keeps each cell's instances for this, and adds or removes a cell's TLAS instances when the camera crosses into a new set of cells, so the TLAS rebuilds rarely. TLAS instances of foliage use a range of instance ids that the hit shaders decode from the foliage buffers, the same way terrain chunks have their own mapping. Alpha testing works as it does today.

Phase 1 draws every included instance at level 0. Phase 5 picks coarser levels in distance bands, as mesh LOD's planned ray-tracing levels describe. Detail foliage never enters the TLAS.

### Wind

A global wind state (direction, strength, and a scrolling gust texture) goes into frame constants. A shared Slang function animates vertices from it: trunks sway by height, branches and leaves flutter by a per-vertex weight. Materials opt in with a wind mode (none, tree, grass) and a few parameters. How the NatureManufacture assets encode per-vertex weights, probably in vertex colour, is checked when wind is built.

Motion vectors need the previous frame's wind state, kept alongside the current one. BLAS stay static, so ray-traced reflections and GI see foliage at rest, which is accepted.

### Shading

Leaves and grass use a Foliage material type rather than a shading-model switch on every type. Material types already own which properties a material shows and its runtime alpha mode, and a foliage material is always alpha tested and two-sided, so a type states that once instead of leaving a combination of toggles that make no sense together (an opaque, single-sided foliage material). At runtime the type becomes a `FoliageShading` value on `Material`, null for every other material, so the renderer has one question to ask.

A foliage material has:

- **Translucency** (0 to 1): scales direct and indirect light through the back of a leaf, tinted by albedo, and controls shadow transmission.
- **Normal mode**: Mesh (as authored), Spherical (bent away from the instance's bounds centre so a crown shades as one volume), or Up (the instance's up axis, for grass: the terrain's up where the foliage is aligned to the ground, world up where it stands upright). **Normal blend** sets how far the normal moves from the mesh normal toward the mode's.
- **Tint variation** with a **healthy** and a **dry** tint: each instance multiplies its albedo by a colour between the two, picked by a hash of its world position.

The G-buffer has no spare channel for a shading model or a translucency value except one: the normal target is `Rgba16Float` and its alpha was always written as 1 and never read. Foliage writes 2 plus its translucency there, and a clear coat uses the range above it; `gbuffer_shading_model.slang` holds the whole encoding, and `clear-coat.md` describes it. Decals already keep the stored alpha of foliage, so they leave it intact. No target was added or widened.

Light through a leaf is added in the deferred lighting pass for every directional light: the back face's diffuse term plus a forward-scattering lobe toward a viewer looking into the light, times albedo, translucency and the light. The direct and transmitted light share one sun shadow lookup, taken from the side of the leaf the light reaches: the front when it lights the leaf directly, the back, with the flipped normal, when it comes through. So the leaf does not shadow its own transmission, and leaves between it and the sun still do. Point lights do not transmit.

For indirect diffuse light, deferred lighting evaluates the same interpolated DDGI coefficients along the opposite normal and blends with sky irradiance outside probe coverage. Even with final gather enabled, the back uses probes to avoid a second gather. Material occlusion applies to both sides. Screen-space occlusion applies only to the visible side.

Alpha-tested foliage approximates shadow transmission by reducing cutout coverage. Both mesh and impostor shadows blend alpha toward the smaller of its original value and a sample biased two mip levels coarser. Translucency controls the blend. This opens gaps along thin leaf edges without dithering or changing the visible silhouette. Solid interiors still block direct light. An impostor uses the baked ORM alpha to identify foliage.

Ray-traced hits apply the same normal mode and tint through `foliage_shading.slang`, which `rt_hit_surface.slang` and `gbuffer.slang` share, and they flip back-face normals as any double-sided material does. Hits do not add transmission.

#### As built

- `MaterialAssetType.Foliage`, with `FoliageMaterialSettings` on `MaterialAsset` and its properties in `MaterialTypeRegistry`; the material asset editor shows them in a Foliage section. Foliage always renders double-sided (`MaterialAsset.RendersDoubleSided`).
- `FoliageShading` and `FoliageNormalMode` on `Material`, passed through `MaterialFactory`, the editor and runtime material resolvers, and the editor's live material refresh.
- `GpuMaterialData` and `GpuDrawMaterialUpdateData` grew by 16 bytes: the two tints as RGBA8 in the former padding, and a `float4` of translucency, normal blend and tint variation. `GpuMaterialFlags.Foliage` and two normal-mode bits sit in the material flags.
- `Shaders/Common/foliage_shading.slang`: tint hash, normal modes, and what foliage writes to the normal target's alpha. Spherical uses a new interpolant, the world position relative to the instance's bounds centre.
- `EvaluateDirectionalLightsWithTransmission` in `common_lighting.slang`, called from `deferred_lighting.compute.slang` in place of `EvaluateDirectionalLights` for foliage pixels only.
- Up mode uses the instance's up axis, not the terrain normal: the G-buffer pass has no terrain binding, and placed foliage stores no ground normal. Foliage that should shade like a slope has to be aligned to it, with a biome entry's **Align to normal**.
- The tint hash uses the instance's translation quantised to 25 cm, so it reads the same in rasterisation and ray tracing.

### Quality settings

`RenderConfig` gains a `Foliage` section: a detail density scale, a detail distance scale, and a placed cull distance scale. An automation tool sets them in memory for A/B captures and timings, like `set_mesh_lod`.

## Authoring

Foliage is edited in the terrain editor, which gets two new tabs.

### Placed foliage

- **Paint brush:** a list of types with weights, density per 100 m², minimum spacing, scale range, random yaw, normal alignment, and slope and height limits. Spacing rejects candidates near existing instances, which gives an even, natural spread.
- **Erase brush:** removes instances of the selected types, or of all types.
- **Undo:** a stroke records the cells it changed.
- **Following the ground:** instances store an absolute height in the terrain's local space. When a sculpt stroke ends, the instances under it move up or down by as much as the surface under each of them moved, so a deliberately sunk rock stays sunk. Their rotation is not re-aligned. That edit is part of the sculpt's undo step. **Snap to terrain** in the Foliage tool puts every instance on the surface, for foliage placed before the terrain was shaped or after its heightmap was replaced some other way.

#### Selecting one instance

With the transform tools active, a click on a placed instance selects it. Instances are not entities and get no stand-in entity, so they do not appear in the hierarchy: the editor's selection is either entities or one foliage instance (`FoliageInstanceSelection`, held by `EditorGui`).

- **Picking** tests the triangles of the type's most detailed meshes, on the CPU, for instances within their cull distance. The nearest of an instance, an entity and the ground wins.
- **Gizmo:** move, rotate and scale work as they do for an entity, through `FoliageInstanceGizmoTarget`. An instance has one width for X and Z, so scaling either axis sets both. Moving one does not snap it to the ground.
- **Components panel:** the transform in the terrain's local space is editable. The type, prefab, meshes and materials are shared by every instance of the type, so they are shown read-only, with a button that selects the asset.
- **Undo:** a drag or a panel edit is one step (`FoliageInstanceEdit`). Each change is made to the cells as they were when the edit began, so a long drag does not pack the neighbours again and again. Moving into another cell or tile gives the instance a new id, and the selection follows it, also through undo and redo.
- A brush stroke or sculpt that renumbers the instance keeps it selected. Erasing it clears the selection.
- In play mode instances cannot be selected, because the play scene shares the terrain asset with the authoring scene.
- **Not built:** deleting or duplicating the selected instance, and selecting several. Detail foliage is generated on the GPU and has no stored instance to select.

An edit rebuilds the runtime data of the cells it changed and reuses the rest (`TerrainFoliageRuntime`).

### Detail foliage

- **Biomes** are edited in their own asset editor, and assigned per layer in the layer set editor.
- **Override brush:** add or remove a type, or clear all detail.

Detail is regenerated every frame, so palette changes, brush strokes and layer repaints show on the next frame with no bake.

## Validation

- `ForestStress` is rebuilt as placed foliage from the same generator, and compared with the entity version: captures should match closely, and GPU timings and memory should drop.
- Bistro has no foliage and must render identically.
- Automation gains a foliage state query (types, placed instance count, detail instances generated and dropped) so tests can check counts without reading a capture.

## Phases

1. **Placed foliage.** `FoliageType`, `TerrainFoliage` and its reference from `TerrainComponent`, the compact instance, upload per cell, the type table with LOD groups, the cull into GpuDraw batches, the decode path in the geometry shaders, shadow distances, and ray tracing at level 0 within a distance. No editor tools: data comes from a script or an automation tool. Validated against the entity `ForestStress`.

   As built:
   - **Assets.** `FoliageType` and `TerrainFoliage` are data assets, and `TerrainComponent.Foliage` references the latter. `TerrainFoliage` stores each cell's packed instances as a byte array, which is base64 in its JSON, not a binary asset of its own. That keeps the existing data asset pipeline, editor and cooking. A binary format can replace it when painting or streaming needs one; it changes the file, not the runtime. Superseded by per-tile foliage in the terrain asset (see [Tiles](#tiles)); `TerrainFoliage` is now only read to migrate it.
   - **Packing.** `FoliageInstancePacking` is the 16-byte form described above. Rotation components use 1022 steps rather than 1023, so zero is exact. With 1023 steps every yawed tree came back tilted by about 0.08 degrees, which moved leaves 20 m up by a pixel.
   - **Types.** `FoliageTypeRuntime` instantiates the type's prefab into a private world and reads its renderers, their transforms relative to the root, the root's `LodGroup` and each `LodGroupMember`. A prefab without a group uses its first renderer's mesh thresholds. At most eight renderers per type.
   - **Visible instances are expanded, not decoded.** The doc proposed decoding compact instances in every geometry shader. Instead, the foliage cull writes a full `GpuInstanceData` for each visible renderer into a region of the instance table past `InstanceCapacity`, and appends that index to the visible lists. No geometry or ray-tracing shader changed. Memory follows what is visible rather than what is placed: the region is sized from the scene's foliage up to 262,144 slots, about 58 MB at most, and is not created for scenes without foliage. Its counters (expanded, dropped) are reset every frame but not yet read back.
   - **Batches.** `GpuDrawBatches.Reserve` adds one slot per instance of a type to the batch of each mesh level a renderer can draw, keyed by lane and mesh like any instance, so foliage shares batches and draw records with entities using the same mesh. Alpha-blended materials are skipped, since blended batches hold one instance each.
   - **Resources.** Each type renderer keeps its mesh and material in the draw tables through a draw record with the new `GpuDrawRole.ResourcesOnly`, which is neither batched nor ray traced. The cull's renderer table takes the material handle and lane from it.
   - **Culling.** One thread group per chunk of at most 64 instances of a cell. Instances are reordered along a Z-order curve within their cell before chunking, so each chunk's bounds are small. A chunk's bounds and longest distances are tested first, then each instance's type bounds, cull or shadow distance, frustum and LOD. The per-type ranges inside cells were not needed. The group level is kept per instance per view for hysteresis, written by the camera cull as for entities.
   - **Ray tracing.** Instead of an instance-id range decoded in the hit shaders, instances within their type's ray-tracing distance get draw records with `GpuDrawRole.RayTracingOnly`: in the TLAS, never rasterised, level 0 renderers only. They are persistent and chosen again only when the camera has moved 4 m or the foliage changed, so a still camera costs nothing per instance.
   - **Diagnostics.** The `get_foliage_state` automation tool reports foliage sets, instances, batch reservations, reserved visible slots, the expansion region's capacity and the TLAS instance count.
   - **Fixed in passing.** `GpuDrawDatabase.NotifyMaterialChanged` dropped LOD group membership from the instance data, so a material edit ungrouped a tree's renderers until their transform changed.
   - **Validation.** `ForestStressPlaced` (placed) and `ForestStressTerrain` (entities) share a flat terrain and the same 250 trees, 3,000 grass and 800 ferns. With TAA, effects and LOD off, placed foliage matches an entity scene built from the same decoded transforms to 0.013% of pixels, the run-to-run noise. Against the original transforms 3.4% of pixels differ by more than 8/255, all sub-pixel leaf shifts from the stored precision. Bistro matches the mesh LOD baseline (0.07%).
   - **Measured** in ForestStress, on a laptop in low-power mode, so as ratios only: the foliage cull costs about what the entity cull does (camera 0.10 against 0.08 ms, shadows 0.26 against 0.21 ms from inside the forest). The CPU gather drops to 0.05 ms, the same as static entities. Ray-traced passes are cheaper because foliage beyond its ray-tracing distance leaves the TLAS: 3.1 against 4.7 ms for reflections from inside the forest.
   - **Not built or not checked:** reading back the dropped-instance counter; the D3D12 backend and cooked builds; foliage on a moving or scaled terrain beyond the uniform scale the cull assumes.
   - **Found, not fixed:** the entity path puts every renderer of a LOD group in the TLAS, including the billboard that only draws at level 3. Placed foliage leaves it out.
2. **Detail foliage.** `FoliageBiome`, the layer's `Biome` field, the shared automatic layer selection, GPU generation with clumping, limits, thinning and the budget, placed foliage exclusion, and override paint data (no brush yet).

   As built:
   - **Assets.** `FoliageBiome` holds entries with a type, density, height scale range, width as a ratio of height, clumping size and strength, steepest slope, height limits and normal alignment. Tint ranges wait for a grass material. `TerrainLayerDefinition.Biome` assigns one per layer. `FoliageType.DetailFadeDistance` is how far before its cull distance a detail type thins out.
   - **Runtime.** `TerrainDetailRuntime` flattens a layer set's biomes into the types they grow and an entry table indexed by layer and type, and is rebuilt when a layer's biome, an entry or a type changes. Each type gets a candidate grid at the spacing of its densest entry, in tiles of 8 by 8 candidates, and a square window of tiles around the camera that reaches its cull distance. Past a million candidates per view, across every terrain the view draws (a foreground and a background terrain share it), every type's distance on every terrain shrinks by one factor, reported by `get_foliage_state`. The render pipeline resolves each terrain's `TerrainDetailContent` first, adds up what they request, and then builds each `TerrainDetailRuntime` at that view's `TerrainDetailRuntime.GetViewDistanceScale`; a content keeps a runtime for each of a few scales, so views with different terrains do not rebuild each other's.
   - **Generation.** `foliage_detail_generate.compute.slang` runs once per frame after the table updates, one dispatch per density level per type and one thread group per tile. Candidates are jittered in their grid cell and take their random values from the cell, so density changes add or remove plants without moving any. Density blends by the layer weights from `SampleTerrainLayerBlend`, the terrain shader's own resolution of automatic layers. The rest of the entry comes from the strongest contributing layer. Heights use the terrain's bicubic sampling, so plants sit on the rendered surface.
   - **Generated chunks are culled like placed ones.** Generation writes the same 16-byte instances and chunk records placed foliage uploads, so the foliage cull, LOD selection, batch reservations and expansion run unchanged over both, through `IFoliageCullSource`. Tiles map to chunks modulo the window, so a tile keeps its chunk, and its plants their level state, while it stays in the window. Empty slots name type `0xFFFF`, which the cull skips. Each type reserves batch slots for all of its candidates.
   - **Distance.** Over the fade distance, the cutoff falls to zero, and a plant shrinks to nothing as the cutoff reaches its random value, so the edge fades instead of popping.
   - **Resources.** Detail types' renderers are kept in the draw tables by resource anchors, like placed types', with their own range of sub-draw ids.
   - **Expansion region.** Its cap rose from 262,144 to 524,288 slots, about 117 MB at most, sized from placed and detail foliage together.
   - **Forest demo.** Its detail is 15 types in eight biomes, and 43,000 candidates are generated per frame.
   - **Measured** on the Forest demo from the gameplay camera: the draw update, which now includes 15 generation dispatches, takes 0.33 ms of GPU time; the foliage cull is 0.09 ms for the camera and 0.22 ms for the shadow cascades.
   - **Placed foliage exclusion** came with foliage per tile; see [Placed foliage exclusion](#placed-foliage-exclusion).
   - **Not built:** override paint, the quality settings' density scale (generation takes a scale, always 1), reading back the dropped-instance counter, terrains with a non-uniform or non-unit scale (the window is sized in local metres), and the D3D12 backend, which compiles but was not run.
3. **Wind.** Wind state, the vertex function, material wind modes, and previous-frame wind for motion vectors.

   As built:
   - **Global state.** `RenderConfig.Wind` (`WindConfig`) sits beside fog and sky: on/off, direction in degrees from +Z towards +X, strength, gust strength, gust frequency (how fast the gust field scrolls downwind, in cells per second) and gust scale (cell size in metres). Gusts are procedural value noise sampled at each instance's origin, so no texture is loaded. The render graph turns it into a `WindFrameState`, two float4 values, on a clock shared by every view, and keeps each view's previous state for motion vectors; a reset makes the previous state equal the current one.
   - **Constants.** The G-buffer camera constants, which the transparent forward pass shares, carry the current and previous state; the shadow camera constants carry the current one. Terrain and debug primitive shaders declare the same buffer without the trailing wind fields.
   - **Materials.** Every material has `Wind` (`MaterialWind`: mode `None`, `Tree` or `Grass`, strength scale, flutter scale), saved in the material file and edited in the material editor's Wind section. It travels in the two padding words of `GpuMaterialData`, the mode in one and the scales as two halves in the other, so the material table's layout did not change.
   - **Vertex function.** `Common/wind.slang` `EvaluateWindOffset` runs in the G-buffer (static and skinned), shadow map (every cascade and alpha-clip variant, not terrain) and transparent forward vertex shaders. They now read the instance's material in the vertex stage. `Tree` bends the whole object by the square of the height above its instance origin, with a slow sway along and across the wind, shortens the bent height so a trunk keeps its length, and flutters vertices by a weight that grows with distance from the vertical axis through the origin. `Grass` bends each plant from its base by the square of its height, with a faster per-plant sway and a little flutter. A bark material set to `Tree` sways with its leaves because both bend around the same origin by height alone. The G-buffer evaluates the previous position with the previous frame's state and `previousWorld`.
   - **Per-vertex weights are derived, not authored.** The NatureManufacture shaders (`NMWind.cginc`, `NM_Foliage.shader`) read wind weights from vertex colour (alpha scales bending), but the engine's 48-byte packed vertex has no colour. Carrying colour would change the glTF import, the mesh format, the packed vertex and every shader that reads it, so weights come from height and distance from the trunk axis instead.
   - **Placed and detail foliage** need nothing of their own: `foliage_cull` writes the material handle into each expanded `GpuInstanceData`, and its world matrix's translation is the plant's base. Ray-tracing BLAS stay at rest.
   - **Automation.** `set_wind` changes the wind in memory and can hold the wind clock at a time, so two captures compare known poses.
   - **Validation.** Bistro, which has no wind materials, renders within the run-to-run noise of the engine before the change, with wind on and off. In ForestDemoDetail, with leaf, cross, bark and trunk materials on `Tree` and grass, fern and plant materials on `Grass`, captures with the clock held 1.5 s apart differ across leaves, trunks, grass and the leaf shadows on the bridge, and the motion vector view shows motion on foliage only, and none with wind off.
   - **Measured** with `profile_gpu_frames`: Bistro's G-buffer and shadow passes cost 0.02 to 0.05 ms more than before, from the vertex-stage material read. On ForestDemoDetail, wind on against off adds under 0.01 ms.
   - **Not built:** authored per-vertex weights (vertex colour), bending normals and tangents, widening cull bounds by the wind's reach (a crown moves about a metre at strength 1), wind in the editor selection outline, and a wind clock tied to the game's pause.
4. **Editor tools.** Placed paint and erase brushes, the detail override brush, the biome editor, and undo.
5. **Ray-tracing levels and collision.** Levels by distance band for foliage in the TLAS, and Jolt static bodies for placed instances near physics observers.

   As built: collision, as described in [Collision](#collision). Ray-tracing levels are not built.

## Decisions taken without discussion

These were defaulted while writing; change them before phase 1 if they are wrong.

- Placed foliage belongs to the terrain, in an asset the terrain references, rather than to separate foliage volumes that could also scatter on meshes.
- Wind comes after detail foliage, not before.
- Ray tracing at level 0 is part of phase 1, so DDGI and reflections do not lose the forest when it moves off entities.
- Detail instances are generated once per frame from the main camera and culled per view, rather than generated per view.
