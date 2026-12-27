# Terrain

A terrain entity has a `TerrainComponent` pointing at a `TerrainAsset`. The asset is a grid of tiles: in the editor
the user sees one terrain, while on disk each tile is its own set of files, so people working on different tiles never
edit the same file. One terrain can cover tens of kilometres this way, and a world can pair a foreground of
high-resolution tiles with a separate low-resolution terrain, sitting lower, for the background. The engine is
designed to support open worlds up to 10x10 kilometers. However, the terrain engine would consume too much memory as
it is today. Streaming is planned but not developed.

## Model

`TerrainAsset` holds what every tile shares, and the tiles:

| Shared setting | Notes |
| --- | --- |
| `TileSizeMeters` | Size of one tile along local X and Z. |
| `HeightScaleMeters` | The height a heightmap value of 65535 stands for. |
| `LayerSet` | The `TerrainLayerSet` the layer maps index. |
| `HeightmapWidth`, `HeightmapHeight` | Height samples per tile, edge samples included, such as 1025. |
| `LayerMapWidth`, `LayerMapHeight` | Layer-map texels per tile, such as 2048. |

Every tile has the same resolutions. A `TerrainTile` holds a heightmap (`R16Unorm`, top mip only) and two layer maps:
four layer indices per texel (`Rgba8Uint`, stored as index plus one, so zero means "chosen by slope") and their
weights (`Rgba8Unorm`, summing to 255).

A tile is addressed by its terrain and its `TerrainTileCoordinate`. It has no asset id, meta file or asset-browser
entry, so it cannot be orphaned.

### Settings a migrated terrain leaves unset

Terrains saved before tiles existed load as one tile at (0, 0) and leave `TileSizeMeters`, `HeightScaleMeters` and
`LayerSet` unset. The component's `WorldSize`, `HeightScale` and `LayerSetAsset` then supply them, as they
always did, and the terrain renders, collides and samples exactly as before. A setting stored in the asset wins over
the component's: use `TerrainComponent.GetResolvedTileSize`, `GetResolvedHeightScale`, `ResolveLayerSet` and
`TryResolveTileLayout` rather than reading either side directly. Component-only settings stay on the component: chunk
size, levels of detail and ray-tracing resolution.

## The grid

Tile (0, 0) is centred on the entity's origin, and tile (x, y) covers local X from `(x - 0.5) * size` to
`(x + 0.5) * size`, and local Z likewise with y. So a single-tile terrain is centred on its entity, as terrains always
were. Coordinates may be negative, and the grid need not be contiguous: a missing neighbour is an open edge, with
skirts like the outer edge of a single terrain.

`TerrainTileLayout` holds this mapping: the tile at a local position, a tile's corner, sample positions, and the
global numbering of samples described next.

### Edges

Heights are vertex-centred, and neighbouring tiles both store the samples of the edge they share (for
example 1025 samples over 1000 m). That keeps each tile self-contained for loading and physics. The *virtual heightfield*
numbers samples across the grid: global sample `(gx, gy)` is sample `(gx - x * (W - 1), gy - y * (H - 1))` of tile
(x, y), and a sample on an edge belongs to two tiles, on a corner to four.

Edits work on the virtual heightfield. `TerrainAsset.WriteHeightRegion` writes every tile a sample belongs to, so a
shared edge cannot drift apart; `ReadHeightRegion` reads across tiles. Layer maps are texel-centred and not duplicated;
`WriteLayerRegion` writes the virtual layer map, where texel `(qx, qy)` belongs to tile `(floor(qx / L), floor(qy / L))`.

## Files

```
Forest.terrain                 the header: shared settings and the tile list (JSON)
Forest.tiles/x3_y-2.terraintile  one tile's heights, layer maps and holes (binary, top mips)
Forest.tiles/x3_y-2.foliage      one tile's placed foliage (binary, see foliage.md)
```

The header lists tiles by file name, one per line, so adding a tile is a one-line diff. Heights and foliage are
separate files so a sculptor and a foliage painter can work on the same tile at once.

The tile folder is found by the terrain's file name. Renaming, moving or deleting a terrain in the Assets window takes
the folder along; outside the editor, rename or move both.

A `.terraintile` file is `WETT`, version 2, the tile coordinate, the heightmap's size and R16 samples, the layer maps'
size and their index and weight bytes, then the hole mask's size and texels (0 by 0 for a tile without holes; see
[Holes](#holes)). Version 1 files have no hole section and still load, without holes. Lower layer mips are generated
when a tile loads.

`TerrainAssetSerializer` reads and writes both, and reads the one-heightmap format (`WETR`, version 1) as a single
tile. The editor writes only the tiles an edit touched, then the header; saving a migrated terrain converts its file
into a header and a tile file. The import hashes the header together with each tile file's name, size and write time,
so editing only a tile still reimports the terrain.

### Cooked format

A game build cooks one file per terrain (`TerrainCookedSerializer`): the shared settings, a table of each tile's byte
range, then per tile its height levels, its layer maps' full mip chains and its hole mask, if it has one (version 3). Mips are generated at cook time; source
files stay top-mip-only. Height levels are vertex-centred (each keeps every other sample, so 1025, 513, 257 and so on),
so a shared edge stays identical at every level. Each tile's block can be read on its own, which is what streaming
needs.

## Rendering

The terrain is drawn as chunks. Each tile has its own chunk grid, restarting at its corner, so no chunk straddles a
tile edge, but chunk coordinates are global: chunk (cx, cy) of tile (x, y) is `(x * n + cx, y * n + cy)` with n chunks
per tile side. `EnforceNeighborLodDelta` therefore stitches across tile edges exactly as within a tile. A tile size that
is not a multiple of the chunk size gives a narrower last chunk per tile.

A chunk's level of detail follows the distance from the camera to the nearest point of the box round its ground
(`LocalSurfaceMin` and `LocalSurfaceMax`), compared with `LodDistances`. The box is measured from the chunk's
height samples, so the height scale has no effect on it. During a sculpting stroke it keeps the heights from before the
stroke.

The first of `LodDistances` is at least 1 m, and an entry no larger than the one before it counts as that entry
plus 1 m. The inspector replaces a distance that breaks these rules once its field is left, and says what it changed.

Shaders reach tiles only through the terrain's **indirection table**. Each terrain's `GpuTerrainMaterialData` names the
table's start, the grid's bounding rectangle and the tile size; the table has one row per cell of that rectangle, with
the bindless handles of the tile's heightmap and layer maps, the mip the textures hold (`residentMip`) and whether the
tile exists. The rows live in the terrain layer table after the terrain's layers, written by
`GpuTerrainLayerUpdateData.ForTile`, so passes that already bind the layer table need no new buffer (a Metal slot
each). Streaming will change what the table points at, not the shaders.

`Shaders/Terrain/terrain_height_sampling.slang` holds the shared sampling: a chunk loads its tile's and its eight
neighbours' heightmaps (`TerrainHeightNeighborhood`), and bicubic taps and the normals' central differences read
across edges. A sample on a shared edge is read from whichever tile stores it, so chunks on both sides of an edge
displace their edge vertices identically. Without a neighbour the edge clamps, as a single heightmap did.
`SampleTerrainLayerBlendTiled` in `terrain_layer_blend.slang` blends layer texels across edges the same way. The
g-buffer, shadow, ray-hit and detail-foliage shaders all use these, and the ray-tracing BLAS vertices are written from
the same neighbourhood, passed in the dispatch's constants.

A bicubic tap at a sample returns that sample, so `SampleTerrainHeightTiled` reads it alone when the position falls on
one. Chunk meshes whose quads divide the heightmap, as the defaults do, put every vertex on a sample, so a vertex's
height costs one heightmap read rather than sixteen. Before this, height and normal sampling was most of the g-buffer
cost of a large terrain: 9.6 ms of an 11.7 ms g-buffer at 1255x800 on an RTX 3060, against 0.9 ms after.

### Normal maps

Each tile has a **normal map**, an RG16F texture with a texel per heightmap sample holding the height gradient there
(`ComputeTerrainHeightGradientAtSample`: the central differences of the 0-to-1 height per unit of tile uv, read across
edges like everything above). It leaves out the height scale and tile size, so changing either rewrites nothing, and
`TerrainNormalFromGradient` turns it into the normal `ComputeTerrainNormalTiled` gives at that sample. The map's handle and
whether it exists are in the indirection row's last two fields.

`TerrainNormalMapCache` keeps one map per tile, keyed by the tile's `TerrainDrawTile.NormalMapOwner`, and writes it with
`terrain_normal_map.compute.slang` in the GPU draw update whenever the heightmap of the tile or a neighbour changes
texture or revision, so imports, edits and stroke previews all reach it. A map whose owner has been collected is retired.

The g-buffer takes the surface normal per pixel from the map, so lighting, slope-driven layers and triplanar projection
no longer change with a chunk's level of detail. The map has no mips; where a heightmap sample covers less than about a
pixel, from roughly a kilometre out at 1080p with a sample a metre, the pixel normal fades to the vertex normal, read from
the map at the vertex. A tile without a map yet falls back to normals from the heights at each vertex.

`TerrainRuntimeData` hands the renderer a `TerrainDrawTileSet` per frame: every tile's textures, the authoring preview
substituted for the tile a stroke previews. The set is reused until a texture changes, so the GPU draw database sees a
change by reference.

A layer can have glints, for sand or snow that sparkles in the sun; see [glints.md](glints.md).

## Physics and queries

Each tile is one Jolt heightfield. A terrain of one tile is that heightfield's body; more tiles are combined in a
static compound, so the terrain stays one body.

Jolt has no per-cell holes: a sample set to its no-collision value removes the six triangles around it. A tile with
holes (`HeightfieldHoles.Cut`) marks every sample whose four cells are all holes, then one end of the diagonal of each
hole cell still standing, and adds the solid triangles that took with it back as a small mesh beside the heightfield,
in the same compound. The collider therefore has exactly the cells the renderer cuts. A ray that runs exactly along a
cell diagonal where heightfield and patch meet can slip between them; a capsule cannot. Inside the engine,
`TerrainRuntimeData.TrySampleSurface`, `TrySampleHeight`, `TrySampleNormal` and `TryRaycast` work across tiles: a
point on an edge resolves to either tile, which store the same samples, and CPU normals at an edge sample the
neighbour.

### Gameplay queries

Gameplay asks where the ground is through `ITerrainQueries`, an engine service: take it as a constructor parameter of a
gameplay system or service. `TrySample(world, position, out sample)` returns the surface point, its normal and the
terrain entity; `TrySampleHeight` returns only the height; `GetVersion(world)` returns a number that changes whenever
the answers could, so anything built from samples, such as a navigation grid, knows to build again.

```csharp
public sealed class SpawnSystem(ITerrainQueries terrain) : IUpdate
{
	public void Update(float deltaTime, World world)
	{
		if (terrain.TrySample(world, new Vector3(120.0f, 0.0f, 40.0f), out var ground) &&
		    ground.Normal.Y > 0.8f)
		{
			// Spawn at ground.Point.
		}
	}

	public WorldTag GetTag() => WorldTag.Game;
}
```

- **World-wide.** Queries answer for every enabled terrain entity whose heights are loaded, so gameplay need not know
  which terrain is under a point. Each terrain is sampled straight along its own up axis, so the queried position's
  height does not matter.
- **Overlaps.** Where terrains overlap, such as a foreground terrain over a background one, the highest surface is the
  ground, as for physics.
- **Holes** have no surface: a query over one answers from another terrain, or returns false.
- **Version.** `GetVersion` changes when a terrain's heights, holes, height scale or placement change, and when a
  terrain is added, removed, enabled, disabled or finishes loading. It does not say which area changed.
- **Cost.** A world's terrains are checked on the first query of each frame: the terrain set, each one's current
  transform, and each one's heights against its asset (`TerrainRuntimeData.EnsureSampling`). Every other query only
  samples, so it is cheap enough to call thousands of times a frame. `TerrainQuerySystem` starts each frame, in every
  world, paused or not; the editor and the runtime register it. In a world it does not run for, such as in a test,
  every query checks. A terrain changed after the frame's first query is seen from the next frame.
- **Threads.** Game thread only.

The engine registers `TerrainQueries`, an internal class that samples the shared `TerrainRuntimeData` of each terrain
entity, the same CPU heights physics and the renderer use. A gameplay module can register its own `ITerrainQueries` to
replace it for gameplay.

`TerrainRuntimeRegistry` keeps those runtimes per world and terrain entity. When a world is removed,
`TerrainQuerySystem` releases its runtimes and their render resources, so a world without physics does not keep them;
`RigidbodySystem` releases them too, for hosts that run physics without it, and a second release finds nothing.

## Holes

A tile can cut holes in its ground, cell by cell, for cave mouths and the like: cell (x, y) is the quad between height
samples x to x + 1 and y to y + 1, so a tile of 1025² samples has 1024² cells. `TerrainTile.HoleMask` stores them
packed sixteen cells to an `R16Unorm` texel (`TerrainHoleMask`; there is no bindless integer texture), and is null
for a tile without holes, which is almost every tile, so holes cost nothing where there are none. `SetHoles`,
`WriteHoles`, `IsHole` and `ReadHoles` edit and read them; setting the holes a tile already has changes nothing.
Snapshots, undo, `ResizeMaps` (nearest cell) and both file formats carry them.

What each consumer makes of a hole:

- **G-buffer and shadows:** only a chunk over at least one hole cell draws in the Terrain alpha-test lane
  (`WOLF_ALPHA_CLIP`), whose fragment shaders discard fragments over a hole (`IsTerrainHoleAt` in
  `terrain_height_sampling.slang`, reading the mask handle from the tile's indirection row: the row's spare
  `autoMaterial` and `useMinimumSlope` fields carry the mask handle and whether the tile has holes). Every other chunk
  keeps the opaque lane and early depth. Skirts are discarded with the cell their vertex belongs to, so a hole's edges
  show no skirt.
- **Ray tracing:** a chunk over holes gets its own index buffer in which each hole quad is two degenerate triangles,
  so primitive indices still map to quads. A ray-tracing quad is a hole when the cell under its centre is; at the
  default half resolution a cell is two quads a side, so the cut matches the g-buffer's.
- **Detail foliage** generates no candidates over a hole.
- **Physics:** see [Physics and queries](#physics-and-queries).
- **CPU sampling:** `TrySampleSurface` and its siblings return false over a hole, and `TryRaycast` passes through it.
  `ITerrainQueries` answers from another terrain there, or returns false.

The lane has no mirrored counterpart (the GPU-driven passes have 32 lanes, one bit each in the cull participation
mask), so a terrain with a mirroring transform draws its holed chunks with its normal winding. Holes come from
importers; there is no hole brush yet.

## Editing

Turn on the scene view's Terrain mode and its second toolbar shows the tools: raise/lower, flatten, smooth, paint,
eyedropper, pen, Foliage and, rightmost, **Tiles**. They work on the selected terrain, or on the scene's first terrain
when none is selected. Every tool works on the whole terrain; tile edges are invisible to brushes. Each tool keeps its
own brush settings.

### Pen

Click terrain to add control points. Drag to move, Shift-click the line to insert, or Shift-click a point to remove it. The gold centreline follows an open Catmull-Rom spline. White lines show the full-width strip and green dots mark planting positions. Distances use terrain-local metres. Select **Apply** to commit the enabled operations as one undo step.

- **Paint** writes the selected layer with a soft edge. Width excludes the extra falloff on each side.
- **Sculpt** grades the strip through the control point elevations, blending outward over the shoulder. Add points at crests and dips to follow a hill.
- **Foliage** plants upright instances of one foliage type at a lateral offset from the centreline. Choose both sides, left or right looking along the path. Set offset to zero for a single centre row. The seed reproduces spacing, scale and yaw. Missing terrain is skipped.

Save named settings in the project root's `TerrainPenPresets.json`. Layer indices are specific to the terrain layer set. **Live modifier** is on by default. Apply creates and selects a Terrain path child of the terrain. Select a spline in the hierarchy with the Pen active to edit it in place. Click a point to move it with the gizmo, Shift-click the curve to insert, or press Escape to deselect the point. **New path** returns to drawing. **Parent to terrain** moves an older spline under the terrain while preserving its world position. Edit its Spline points or transform, change Terrain Modifier settings in the inspector, or disable or delete the entity to reveal the underlying terrain. **Edit** reopens the live path with its settings and hides its effects while drawing. **Apply changes** updates the same entity in one undo step. **Cancel edit** leaves it unchanged. **Copy as draft** copies only the shape into a separate stroke.

In Transform mode, click a generated tree to inspect it. **Select spline** selects the path that placed it. Live rows control their trees' transforms. Bake the path to move trees independently.

The grade uses the spline's elevations. Ordinary terrain brushes still edit the base maps. Paths apply in ascending Order with persistent entity IDs breaking ties. Spline Foliage places its rows on the final graded surface. Disabling that component hides just the row. Hand-placed foliage remains in the base asset.

Select the first enabled path in order and choose **Bake into terrain** to commit its effects and keep the plain spline. Undo restores the live path. Turn off **Live modifier** to stamp a new stroke directly. A game build evaluates saved paths into the cooked terrain and removes the modifier components. Give each modified terrain its own asset across the scenes in a build.

### Tiles

The Tiles tool draws the grid over the scene: a white outline, following the ground, round each tile, and a green
outline round each empty square next to one. The square under the pointer is highlighted and named in the tool's
panel. Click an empty square to add a tile there; Shift-click a tile to remove it (its outline turns red while Shift is
held). Any square under the pointer can be added, so the grid need not stay contiguous. The last tile cannot be
removed. Each add or remove is one undo step.

A new tile joins its neighbours without a seam: it copies every sample it shares with an existing tile, so its edges
and corners match, and blends its interior from those edges, weighting each by the inverse of its distance. Between
two opposite neighbours that is a straight-line blend; next to one neighbour that edge's profile carries across; a
diagonal neighbour fixes one corner. A tile with no neighbours is flat at height zero. A new tile's layer maps are all
Auto, so painted layers stop at its edge until painted across.

Removing a tile keeps its neighbours' copies of the shared edges, and removes the tile's placed foliage in the same
undo step.

### Brushes across tiles

Sculpting works on the virtual heightfield (`TerrainStrokeHeightfield`): a brush that reaches an edge writes the
sample into every tile that stores it, and smoothing reads across the edge, so a stroke over several tiles gives the
same heights as over one large tile. While the mouse is held, the touched tiles draw from preview copies of their
heightmaps; the tiles, CPU queries and colliders take the new heights when the stroke ends. Layer paint writes the
virtual layer map, where each texel belongs to one tile, and regenerates the touched tiles' mips when the stroke ends.

The paint tool's layer picker lists Auto first, then the layer set's layers. Layer maps store that number, so layer 1 is
the set's first layer and 0 leaves a texel to the slope rules.

Physics queries only re-check bodies whose entities moved, and the authoring scene is never stepped, so the editor
marks a terrain's entity changed after every committed edit, undo and redo (`TerrainColliderRefresh`). Its collider is
rebuilt on the next query, which is what the brushes and the Tiles tool pick through.

### Undo and saving

A stroke's undo step holds only the tiles it touched, captured as it first touches each one, so undo memory follows
the stroke rather than the terrain. Undo and redo hand the snapshots to `ITerrainAssetPersistenceService`, which also
records them for saving.

Saving the scene writes the `.terraintile` files of tiles edited since the last save and then the header. A removed
tile's `.terraintile` and `.foliage` files are deleted; undoing the removal writes them again on the next save. A
terrain still in the one-heightmap format becomes a header and tile files on its first save.

### Asset editor and inspector

The terrain asset's editor shows the tile count and range, the shared settings (tile size, height scale, layer set;
zero or unset defers to each terrain component) and the resolution per tile. Changing a resolution resamples every
tile, keeping shared edges identical, and asks first when the terrain has more than one tile. Each change is one undo
step. The terrain component's inspector shows a field the asset overrides as read-only.

The editor also lists the foliage types the terrain's placed foliage uses, in index order, with how many instances
each has (see [foliage.md](foliage.md)). A type can be added, replaced by another type (its instances keep their index,
so they draw as the new type) or removed, which deletes its instances and moves later types up, after asking when it
has any. Each is one undo step, saved with the terrain header and the tiles whose foliage changed.

### Validating with automation

`WolfEngine.Editor.Automation` drives the same paths: `set_terrain_tool` selects a terrain and a tool (Tiles shows the
grid for `capture_editor_window`), `add_terrain_tile` and `remove_terrain_tile` act as a click and a Shift-click,
`stroke_terrain` drags one brush stroke in a straight line, and `get_terrain_tiles` lists each tile's height and layer
checksums and compares the two copies of every shared edge: `sharedEdgeMismatches` is 0 for a seamless terrain.
Checksums identify which tiles a stroke or an undo changed, and that a save and reopen kept every tile.

## Memory

GPU memory per tile is its heightmap, its two layer maps (plus mips) and its normal map (4 bytes a sample, 4.2 MB at
1025²), so it grows with resident tiles, not the grid:
a 2048² layer map pair is 32 MB per tile before mips. Today every tile of a terrain is resident; tile streaming
(MVP+) will follow distance and mip level through the indirection table, separately from scene-cell streaming.

Each chunk also has a ray-tracing BLAS. On Direct3D 12 it is built at its full size, then compacted once the build has
finished on the GPU (`RayTracingSceneResources.CompactBuiltStructures`, 64 MB of copies a frame): the BLAS of a
large terrain scene, terrain and meshes, went from 3.9 GB to 1.3 GB. A chunk rebuilt later is built at full size again and
compacted again. `get_memory_report` shows the acceleration-structure memory and what compaction saved.

## API for tools

| Need | API |
| --- | --- |
| Enumerate tiles | `TerrainAsset.Tiles`, `TileCount`, `TryGetTile`, `GetTile`, `ContainsTile`, `TryGetTileBounds` |
| Add and remove tiles | `AddTile(coordinate)`, `AddTile(coordinate, heightmap, layerIndexMap, layerWeightMap)`, `RemoveTile` |
| Read and write one tile | `TerrainTile.ReadHeight`, `ReadHeights`, `WriteHeights`, `ReadLayers`, `WriteLayers`, `ApplyMaps` |
| Holes | `TerrainTile.HasHoles`, `HoleMask`, `IsHole`, `ReadHoles`, `WriteHoles`, `SetHoles`, `HolesVersion`; `TerrainHoleMask` |
| Edit across tiles | `TerrainAsset.ReadHeightRegion`, `WriteHeightRegion`, `WriteLayerRegion` |
| Map local space to tiles | `TerrainTileLayout` from `TerrainComponent.TryResolveTileLayout` or `TerrainAsset.GetLayout` |
| Undo per tile | `TerrainTile.CaptureSnapshot`, `TerrainAsset.CaptureTileSnapshot`, `ApplyTileSnapshots`, `TerrainTileSnapshot.Absent` |
| Save edited tiles | `ITerrainAssetPersistenceService.RecordPendingTerrainTileStates`, `ApplyTerrainTileStates` |
| Files | `TerrainAssetSerializer.Write`, `WriteHeader`, `WriteTile`, `Read`, `ReadHeader`, `GetTilePath` |
| Sample the ground at runtime | `ITerrainQueries.TrySample`, `TrySampleHeight`, `GetVersion`; see [Gameplay queries](#gameplay-queries) |
| Editor tile and brush edits, with undo | `TerrainTileAuthoringService.AddTile`, `RemoveTile`; `TerrainAuthoringService.BeginStroke`, `AppendStamp`, `EndStroke` |
| Placed foliage per tile | `TerrainAsset.Foliage`; see foliage.md, [Tiles](foliage.md#tiles) |

Placed foliage is stored per tile in `.foliage` files next to the tiles, and follows sculpting, tile removal and undo
across tiles; see foliage.md.
