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
- Each frame rasterises the object orthographically at twice its resolution per axis, keeping the nearest sample. Alpha-tested materials are tested at their cutoff, single-sided materials cull back faces, and back faces of double-sided ones flip their normal, as rasterisation does.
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
3. For each frame it passes where the view ray through the corner crosses the frame's plane, and how depth moves along the ray.

The fragment shader then, per frame, looks up depth where the ray crosses the plane, steps along the ray by it (one parallax step), and samples albedo there. If the blended coverage is under the cutoff it discards before the normal and ORM look-ups, since most of a card is empty. Otherwise it blends normal, ORM and the distance along the ray, weighted by coverage, and writes:

- albedo, decoded from sRGB by the texture sampler, times the material's base colour;
- the normal, turned to world space by the inverse transpose;
- the foliage shading code of the strongest frame, so foliage impostors transmit sunlight as their leaves do;
- motion vectors and depth from the reconstructed surface point.

The card is on the near side, so every baked surface lies at or behind it and depth only grows. The shaders declare `SV_DepthGreaterEqual` and clamp to the rasterised depth, which keeps early depth rejection; with a plain depth output a forest cost three times as much.

Shadows face the card toward the light, whose direction comes from the cascade's view-projection, use the strongest frame alone, and write the baked surface's depth, so a camera-facing impostor does not shadow itself where its surface is lit.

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

## Not built

- Foliage tint variation: the impostor writes the albedo it was baked with, without the per-instance tint.
- Dithered cross-fade between the last mesh level and the impostor (mesh LOD phase 5).
- Rebaking when the prefab, its meshes or its materials change; bake again by hand or reimport.
- Tighter cards: the card covers the bounding sphere, so a tall, thin tree leaves much of it empty, which the early discard pays for.
- The D3D12 backend: the shaders were compiled and run on Metal only.
