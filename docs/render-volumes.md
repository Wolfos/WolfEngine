# Render volumes

A `RenderVolume` changes some of the scene's visual render settings while the camera is inside it: a foggy valley, a dark cave with its own exposure limits, a stormy sky. Each volume overrides only the settings its profile marks, and only by its weight, so overlapping volumes and the scene's own render config combine per setting rather than one replacing the whole frame.

## What can be overridden

Visual settings only. Quality and performance settings, such as anti-aliasing, render scale, shadow resolution or the fog's froxel grid, are never overridden, so walking into a volume never changes what a frame costs beyond what its look needs.

| Group | Settings |
| --- | --- |
| `Fog` | `Enabled`, `Extinction`, `BaseHeight`, `HeightFalloff`, `Albedo`, `Anisotropy`, `ShadowDimming`, `LocalVolumeDensityScale` |
| `Exposure` | `ManualExposure`, `AutoExposureEnabled`, `MinEv100`, `MaxEv100`, `Compensation`, `AdaptationSpeedUp`, `AdaptationSpeedDown` |
| `Sky` | `Tint` |
| `Ambient` | `DiffuseIndirectMultiplier`, `SpecularIndirectMultiplier`, `IndirectLightMinimum` |
| `Bloom` | `Threshold`, `SoftKnee`, `Intensity`, `Scatter`, `Tint` |
| `ColorGrading` | `LookupTable`, `Contribution` |

`LocalVolumeDensityScale` multiplies the extinction of every `FogVolume`, so a volume can thicken or clear local fog without editing each one. `Sky.Tint` multiplies the sky in every mode, both the sky drawn behind the scene and the light it casts. Both are also settings of the render config itself. See [auto exposure](auto-exposure.md) for the exposure settings.

## Authoring

A volume is an entity with a `RenderVolume` component:

- `Shape`: `Global` applies everywhere. `Box` is a box of `Size` centred on the entity, turned and scaled with it. `Sphere` is a sphere of `Radius`, scaled by the transform's largest axis.
- `BlendDistance`: metres outside the shape over which the volume fades in. Zero switches at the boundary.
- `Priority`: higher priorities apply later and so win where volumes overlap.
- `Weight`: scales the volume's influence, 0 to 1.
- `Profile`: a `RenderVolumeProfile` data asset holding the overrides. Several volumes can share one profile. A volume without a profile does nothing.

Each setting in a profile is a `VolumeOverride<T>`: `Override` says whether the volume changes it, `Value` is what it blends toward.

## How settings resolve

Every frame, while the frame snapshot is built on the game thread, `RenderPipeline` copies the scene's render config into the view's snapshot and `RenderVolumeResolver` blends the volumes around that view's camera into the copy. The source asset is never changed, and a scene without volumes renders exactly as before. In the editor the camera is the editor camera outside Play mode and the gameplay camera in it.

1. **Weight.** One inside the shape, falling linearly to zero at `BlendDistance` outside it, times `Weight`. The distance is measured in world metres, so rotated and non-uniformly scaled boxes are exact.
2. **Order.** Volumes apply from the lowest priority to the highest; equal priorities in the order the world lists them.
3. **Blend.** Each overridden setting moves from the value so far toward the volume's by the weight: `value + (override - value) * weight`.

Settings that cannot blend follow these rules:

- **Switches** such as `AutoExposureEnabled` take the volume's value once its weight reaches one half. Exposure itself still eases, because auto exposure adapts from the previous frame.
- **Fog turned on** by a volume fades in from clear air: extinction and the local density scale start at zero and blend toward their targets by the weight. **Fog turned off** thins toward zero and only switches off once the volume applies fully.
- **Manual exposure** blends in stops: half way between 1 and 4 is 2.
- **Lookup tables**: from no table to one, the table is used at once and its contribution fades in. From one table to none, the contribution fades out and the table is dropped at full weight. Between two tables, the switch happens at weight one half, since a frame grades with one table.

## Cost

Resolving walks every `RenderVolume` in the view's worlds once per view per frame, without allocating once warm. Volumes outside their blend distance cost a transform and a distance. Blending a profile only copies a few settings structs.

## Diagnostics

The automation tool `create_render_volume` places a volume with a new or existing profile, and `get_exposure_state` lists the volumes affecting the camera with their weights and the settings they resolve to.

## Limits

- There is no gizmo for a volume's shape yet.
- The profile is edited with the generic data asset inspector, which shows each override as its `Override` and `Value` fields.
