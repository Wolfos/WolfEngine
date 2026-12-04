# Impostors

Status: built. Octahedral impostors baked on the CPU from a prefab, drawn as the last level of its `LodGroup` by the entity path and by placed foliage.

An impostor replaces a distant object with one camera-facing card. The card shows the object as it was baked from the view directions nearest the camera, so a forest of thousands of trees costs one quad each. It is the level after the coarsest mesh level in `mesh-lod.md`, and it is what By Coin and Blade's trees use instead of the Amplify and The Visual Engine impostors their Unity pack shipped with, which import as white cards.

## Model

An impostor is three things, all ordinary assets:

- **A material** of type `Impostor` (`MaterialAssetType.Impostor`). Its `ImpostorMaterialSettings` hold the frame count per side, the projection and the atlas coverage, and its texture slots hold three atlases:
  - albedo: albedo, sRGB-encoded and imported as sRGB (`BaseColorTransparent`), and coverage in alpha;
  - normal: the object-space normal as `n * 0.5 + 0.5`, and the depth toward the viewer, `h * 0.5 + 0.5`, in alpha;
  - ORM: occlusion, roughness, metallic, and the foliage code in alpha: 0 for a standard surface, `(1 + 254 * translucency) / 255` for foliage. It is half the width of the others.
- **The built-in impostor card** (`BuiltInEngineAssets.ImpostorCardMesh`, `Primitives/ImpostorCard.obj`): four corners told apart by their UVs. The shaders place the corners themselves; the mesh only gives culling bounds that enclose the unit sphere.
- **An entity** with a `MeshRenderer` drawing the card with the material, and a `LodGroupMember` on the group's last level. Its transform maps the unit sphere to the bounding sphere the object was baked in: translate to the centre, scale by the radius. That space is impostor space.

At runtime the material becomes `Material.Impostor` (`ImpostorShading`), which routes the draw to the impostor lane.

### Frames

Frames sit on the vertices of an N by N grid over an octahedral map of view directions (`ImpostorOctahedron`, mirrored in `impostor_common.slang`):

- **Hemisphere** maps the directions above the horizon onto the square, rotated so its edge is the horizon. Trees use it: no one sees them from below, and it gives twice the frames per direction.
- **Sphere** maps every direction.

Frame `(i, j)` looks along the direction decoded from `(i, j) / (N - 1)`. Its plane axes come from `GetFrameBasis`, which both sides share. When N does not divide the atlas width, the frames fill the atlas from its top-left corner and the material's `AtlasCoverage` says how far; the atlas keeps a power-of-two size so its mips halve cleanly.

## Baking

`ImpostorBaker` (WolfEngine.Editor.Tooling) bakes on the CPU, so imports and tests bake without a GPU:

- Every renderer that draws at level 0 of the group is moved into the prefab root's space, and the bounding sphere of all of them, grown by 3%, becomes impostor space.
- Each frame rasterises the object orthographically at twice its resolution per axis, keeping the nearest sample. Alpha-tested materials are tested at their cutoff, single-sided materials cull back faces, and double-sided ones negate a back face's normal, as `gbuffer.slang` does. Front and back are told apart by winding, as the rasteriser does (clockwise on screen is the front, reversed under a mirroring transform), not by the vertex normals: foliage cards often carry normals that disagree with their winding, and the mesh's G-buffer holds those normals negated.
- Each sample evaluates the material the way `gbuffer.slang` does: base colour times albedo, the tangent-space normal map decoded as BC5, ORM times the factors, and the foliage normal mode. Textures are read from their sources, decoded the way the engine samples them (from sRGB only for semantics imported as sRGB), with a mip chosen per triangle from its texel and sample footprint.
- Samples resolve to texels: coverage is the fraction of samples hit, the rest are averaged.
- Every frame is dilated, giving uncovered texels their nearest covered texel's values with coverage zero, so filtering and mips near the silhouette do not fade to black and parallax lands on sensible depth.

The same input gives the same bytes, so baking again changes nothing in Git.

`ImpostorBakeService` (WolfEngine.Editor) bakes a prefab and makes the result its last level:

- It writes `<Prefab>_Impostor_Albedo.png`, `_NormalDepth.png`, `_Orm.png` and `<Prefab>_Impostor.mat.json` in an `Impostors` folder beside the prefab. A file with a meta file keeps its ids; a new one gets ids derived from its path through `UnityImportIds`, as the Unity import's own assets do, so a re-import that cleared the folder (`UnitySceneImportRequest.Replace`) writes the same ids. Unchanged bytes are not rewritten.
- The entity that becomes the impostor level is the one named by `ReplaceEntityId`, or else the one already drawing this prefab's (or any) impostor material. It keeps its id and its level range, and gets the card, the material and the transform.
- Otherwise a child named `Impostor` is added on a new last level, with an id derived from the root's, and the group gains a threshold at half the previous last one. A prefab without a `LodGroup` gets one, with its renderers at level 0 and the impostor at level 1.

Three ways to run it:

- the prefab inspector's **Bake Impostor** button, with frame count, atlas size and projection;
- the `bake_impostor` automation tool;
- the Unity import: `UnityImpostorConversion` runs after each prefab is converted, finds a renderer whose Unity material uses an impostor shader (Amplify Impostors, or The Visual Engine's built on it), and rebakes it as a WolfEngine impostor on that renderer's entity, with Amplify's frame count and projection and 2048-texel atlases. If baking fails, the import warns and the card stays.

## Drawing

Impostors have their own bucket (`GpuDrawBucketId.Impostor`) and one double-sided lane, in the G-buffer and shadow passes, drawn by `impostor_gbuffer.slang` and `impostor_shadow.slang`. Their bindings and vertex layout are those of `gbuffer.slang` and `shadow_map.slang`, so nothing new is bound and Metal's attribute order holds. The card mesh is shared, so every impostor of every type lands in one batch.

The vertex shader works in impostor space, which it reaches through the inverse of the instance's 3x3, so non-uniform foliage scales stretch the card as they stretch the object:

1. The direction toward the viewer picks three frames and their barycentric weights.
2. The card faces the viewer on the sphere's near side, grown under perspective to cover the sphere's silhouette.
3. It passes the view ray through the corner, from the viewer through the card and on through the object, in impostor space and in each frame's basis (right, up and the frame's direction).

Every part of that ray is an affine function of the card point, so perspective-correct interpolation gives each pixel its own ray exactly. The fragment shader then, per frame, intersects the pixel's ray with the frame's plane, looks up depth there, steps along the ray by it (one parallax step), and samples albedo there. If the blended coverage is under the cutoff it discards before the normal and ORM look-ups, since most of a card is empty. Otherwise it blends normal, ORM and the ray parameter of the surface, weighted by coverage, and writes:

- albedo, decoded from sRGB by the texture sampler, times the material's base colour;
- the normal, turned to world space by the inverse transpose;
- the foliage shading code of the strongest frame, so foliage impostors transmit sunlight as their leaves do;
- motion vectors and depth from the reconstructed surface point.

The rays must fan out from the viewer as the camera's do. A card on the near side traced along the single direction toward the viewer, as the first version did, shows the object magnified by the ratio of the sphere centre's distance to the card's: at a tree's switch distance, 6 to 26% wider and taller than its mesh, and up to 2.7 times its area at half that distance.

The card is on the near side, so every baked surface lies at or behind it and depth only grows. The shaders declare `SV_DepthGreaterEqual` and clamp to the rasterised depth, which keeps early depth rejection; with a plain depth output a forest cost three times as much.

Shadows face the card toward the light, whose direction comes from the cascade's view-projection and whose rays are parallel, use the strongest frame alone, and write the baked surface's depth, so a camera-facing impostor does not shadow itself where its surface is lit. The depth goes out as a member of the output struct: a depth semantic on the fragment function's return value compiles to no depth output on Metal, and the card's own depth, a disc on the sphere's light-facing side, then shadowed everything behind it.

Impostors are lit by the deferred lighting pass from the G-buffer like any surface, so they agree with the mesh levels in sun, shadow, ambient occlusion, DDGI and fog.

Impostors are not ray traced: `RayTracingSceneResources` leaves impostor materials out of the TLAS, since a card only means something from the view it faces.

### Mesh LOD and foliage

Nothing in level selection changed. The impostor entity is a renderer with a `LodGroupMember`, so the cull picks it by the group's thresholds, with hysteresis and the shadow view following the camera's level, as for any level. Placed and detail foliage flatten it into their type records like the other renderers, and expand its instances into the impostor batch.

## Validation

On By Coin and Blade's world terrain, in a copy of the project, all 19 prefabs whose last level was an Amplify impostor were rebaked (16 frames, hemisphere or sphere as Amplify had them, 2048 atlases). Each bake took 2.5 to 8 seconds. Captures are in `ByCoinAndBlade/Artifacts/visual/WP-AF/`:

- `before-*` show the white cards, `after2-*` the impostors, and `lodoff-*` every tree at full detail. From 350 m (`far`), 170 m (`mid`) and on the ground, impostors match the full meshes in colour, lighting and shadow.
- `forced-impostor-*` draw every tree as an impostor (LOD bias 0.01), against `forced-impostor-b100-*` at full detail.

GPU time, median of 60 frames on the M-series Mac, at 2090x1150:

| View | Pass | White cards | Impostors | Full meshes |
| --- | --- | --- | --- | --- |
| far | G-buffer | 4.25 | 4.74 | 6.26 |
| far | Shadow map | 0.27 | 0.29 | 0.33 |
| far | All passes | 10.25 | 11.66 | 13.54 |
| mid | G-buffer | 3.83 | 4.67 | 6.23 |
| mid | All passes | 11.10 | 12.61 | 14.39 |
| ground | G-buffer | 3.79 | 4.14 | 6.06 |
| ground | All passes | 13.34 | 13.72 | 16.09 |

Before the near-side card and early discard, the same impostors cost 12.3 ms of G-buffer time from `far`.

Memory: each type has two 2048 BC3 atlases and a 1024 one, about 12.6 MB with mips, a seventh of the four 4096 textures each Amplify impostor had.

Silhouettes, after the rays were made to fan out from the viewer: each prefab floated in an empty gradient sky and was captured with every mesh at level 0 and with every impostor forced (LOD bias 0.0001), at half, one and two times its switch distance. The masks are where a capture differs from the empty sky; overlays are in `ByCoinAndBlade/Artifacts/visual/wpal/`. At the switch distance:

| Prefab | Switch | Area, impostor / mesh, before | After | Overlap (IoU), before | After |
| --- | --- | --- | --- | --- | --- |
| SM_Env_Tree_Forest_01 | 71 m | 1.33 | 1.00 | 0.71 | 0.99 |
| SM_Env_Tree_Forest_02 | 46 m | 1.34 | 1.00 | 0.67 | 0.98 |
| Tree_Birch_01 | 40 m | 1.56 | 1.00 | 0.63 | 0.98 |
| Tree_Birch_03 | 28 m | 1.35 | 1.00 | 0.69 | 0.98 |
| TEM_Tree_06A | 46 m | 1.18 | 0.99 | 0.84 | 0.98 |
| SM_Tree_Pine_01 | 25 m | 1.40 | 0.96 | 0.54 | 0.94 |
| P_Bush_01 | 29 m | 1.08 | 1.00 | 0.92 | 0.99 |
| P_Bush_03 | 43 m | 1.14 | 1.00 | 0.87 | 0.99 |

At half the switch distance the overlap is 0.88 to 0.99. The pine is lowest: its impostor is about 6% narrower across the needle tips.

Brightness: each prefab was placed on a meadow of the world terrain and seen from its switch distance with ambient occlusion, DDGI, reflections and fog on, every mesh at level 0 and then every impostor forced. The mean colour is taken over the pixels whose G-buffer normal the prefab changed. Two faults made impostors darker or lighter than their meshes: the shadow pass wrote no depth on Metal, so the card shadowed the tree, and the bake flipped normals by vertex normal rather than by winding, so leaves the mesh shows facing away faced the viewer. Comparisons are in `ByCoinAndBlade/Artifacts/visual/wpal/brightness/`. Mean luminance, impostor against mesh, after the shadow fix:

| Prefab | Normals flipped by vertex normal | By winding |
| --- | --- | --- |
| P_Bush_01 | +23% | 0% |
| Tree_Birch_01 | -7% | -2% |
| Tree_Birch_01 B | -0.5% | -3% |
| TEM_Tree_06A | +4% | +5% |
| SM_Env_Tree_Forest_02 | -13% | -8% |

## Not built

- Foliage tint variation: the impostor writes the albedo it was baked with, without the per-instance tint.
- Dithered cross-fade between the last mesh level and the impostor (mesh LOD phase 5).
- Rebaking when the prefab, its meshes or its materials change; bake again by hand or reimport.
- Tighter cards: the card covers the bounding sphere, so a tall, thin tree leaves much of it empty, which the early discard pays for.
- The D3D12 backend: the shaders were compiled and run on Metal only.
- Matching SM_Env_Tree_Forest_02's brightness: its impostor still reads 8% darker than its mesh with every effect on, 3% with them off. Its screen-space ambient occlusion darkens the impostor's continuous baked surface more than the mesh's scattered leaves, and DDGI, reflections and fog add the rest.
