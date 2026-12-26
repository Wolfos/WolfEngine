# Clear coat

A clear coat is a thin, clear layer over a material's surface that reflects on its own: varnish on wood, lacquer on car paint, glaze on pottery, water on stone. The surface under it keeps its own colour, metalness and roughness.

Opaque, AlphaTest and AlphaBlend materials can have one, through their **Clear Coat** checkbox. It is off by default, and a material without one renders as it did before coats existed.

| Setting | Meaning |
| --- | --- |
| Coat Strength | How much of the coat there is, from 0 to 1. The alpha of the ORM texture scales it, to coat only part of a surface. |
| Coat Roughness | How blurred the coat's reflections are. 0.05 by default. |

In code this is `Material.ClearCoat`, a `ClearCoatShading`. Foliage, water and impostor materials ignore it: their parameters use the same words of the material table.

## Shading

The layering is that of glTF's `KHR_materials_clearcoat`. The coat has an index of refraction of 1.5, so it reflects 4% of the light at normal incidence and all of it at grazing angles, times its strength. Whatever it does not reflect reaches the surface below, so a coat darkens its base slightly: direct, indirect and emitted light alike.

The lobe is in `common_lighting.slang`, so every path that lights a surface has it:

| Path | Where the coat comes from |
| --- | --- |
| Deferred lighting | the G-buffer |
| Transparent forward | the material table |
| Ray-traced reflection hits | the material table |

The last two read it through `GetMaterialClearCoat` in `clear_coat.slang`.

## G-buffer

The G-buffer did not grow. `gbuffer_shading_model.slang` describes how a pixel says what lights it, in the alpha of the normal target:

| Normal alpha | Model |
| --- | --- |
| 1 | standard |
| 2 to 3 | foliage, plus its translucency |
| 4 to 5 | clear coat, plus its strength |
| 6 to 7 | the same, for a coat rougher than the surface under it |

A coated pixel has two roughnesses, and stores the lower one where a standard pixel stores its only one:

| Channel | Standard pixel | Coated pixel |
| --- | --- | --- |
| Material green | surface roughness | the lower of the two |
| Albedo alpha | not read | the higher of the two |

This is what lets the reflection passes stay as they are. Screen-space and ray-traced reflections, their resolve, temporal and filter passes, and TAA all read roughness from the material target's green channel. On a coated pixel they trace and filter the sharper of the two reflections without knowing about coats. **Anything that needs a surface's own roughness from the G-buffer has to call `DecodeGBufferClearCoat` first.** Deferred lighting and the decal pass do.

There is one traced reflection per pixel, and it belongs to the sharper layer. That is usually the coat, but a dull coat over polished metal leaves it to the metal. The other layer uses it too when its roughness is close, and otherwise falls back to the DDGI probes and the sky; see `ClearCoatTraceReuse`.

A screen-space decal that writes material properties lies on top of the coat, and removes it where it covers it. A decal that writes only albedo or normals leaves the coat alone.

## Scenes without a coat

Lighting code for coats costs time on every pixel, coated or not, so Deferred Lighting and the ray-traced reflections are compiled twice: as they are, and with `WOLF_NO_CLEAR_COAT`, which leaves coats out. `ClearCoatKernel` holds the pair. A shader compiled without the define handles coats, so a pass that does not choose is slower, never wrong.

`GpuMaterialFeatures` picks between them. It counts the coated materials in the GPU material table, from the update that uploads one until its slot is released. The table is updated before any pass lights a pixel, so a material that gains or loses its coat switches kernels in the frame it changes. The count covers every view: a coated material in the material editor's preview switches the scene view too.

The first coated material creates the two pipelines with coats, which can cost that frame some time. On D3D12 they are created ahead of time, with the other compute pipelines.

## Importing

The glTF importer reads `KHR_materials_clearcoat`: `clearcoatFactor`, `clearcoatRoughnessFactor` and `clearcoatTexture`, whose red channel goes into the alpha of the generated ORM texture.

## Validation

- `ClearCoatTests` covers the way from the asset to the material table, and `MaterialImporterTests` the import of a glTF with a coat and the packing of its mask.
- **Off:** in Bistro on Metal, a build with clear coat and no coated materials was compared with the build before it. With temporal effects off, 70 of 2.4 million pixels differed by more than 2/255. Two runs of the old build differed in 36.
- **Cost with no coated material:** none that could be measured, because the kernels without coats run. The shaders from before clear coat and the current ones were swapped in one running editor, in Bistro at 2090×1150 on an M3 Max, and timed as the median of 100 frames. Runs after the GPU slowed down were left out.

| Pass | Before clear coat, three runs | Now, two runs | If coats were always compiled in |
| --- | --- | --- | --- |
| Deferred Lighting | 2.500 to 2.501 ms | 2.499 to 2.501 ms | +0.08 ms |
| Reflections (Ray Traced) | 6.32 to 6.35 ms | 6.35 to 6.38 ms | +0.25 ms |

  The last column is what a scene pays once it has a coated material anywhere, on screen or not. It was measured before the kernels were split. The compiled Metal code agrees: without coats, both kernels have as many branches and stack slots as before.
- **Cost with coated materials:** with six Bistro materials coated, including the street, Deferred Lighting took 4.85 ms where the uncoated scene took 4.40 to 4.63 ms. Those were separate runs in which every pass took longer, so do not compare them with the table above.
- **Not run on D3D12.** The changed shaders translate to HLSL with that backend's options, which checks the Slang code but not the DXIL or the picture.

## Limits

- **One normal:** the coat follows the material's normal map, so it cannot be smooth over a bumpy surface, such as lacquer over carbon fibre. A second normal needs another G-buffer channel. The importer leaves out `clearcoatNormalTexture`.
- **No roughness texture:** the importer leaves out `clearcoatRoughnessTexture` and uses the factor.
- **Highlights of direct lights:** they are never sharper than at a roughness of about 0.2, on a coat as on any surface. Below that, a lower coat roughness only sharpens reflections.
- **One traced reflection:** a layer much rougher than the other gets its reflection from the probes and the sky, such as rough metal under a polished coat.
- **DDGI:** the probes do not see coats. A coat changes little of the diffuse light a surface sends on.
- **Impostors:** a baked impostor has the base surface without its coat.
