# Unity scene import

Status:
- **Imports:** terrains with their layers and trees, Unity terrains on one grid joined as the tiles of one terrain, the prefab instances a scene places and its other objects in Unity's hierarchy, colliders, directional and local lights, HDRP local volumetric fog and the main camera.
- **Converted from Unity's own data:** the prefabs, their meshes and their materials. A texture in a format the importer can't read (TIFF, EXR, 16-bit PSD) is left off its material and reported.
- **Game components** (a game's own MonoBehaviours) convert through converters the game registers; see [Game components](#game-components).
- **On StartingDungeon (By Coin and Blade):** all 1,618 prefab instances and 409 other objects; 44 point, 6 spot and 3 area lights in the scene itself, 1,509 box and 192 mesh colliders, and no reference between objects fails to resolve. A headless import takes 12 s.
- **On the Forest demo:** 5,365 trees and 5,915 of 6,091 prop placements import. The rest are particle systems, wind zones and prefabs that draw nothing in Unity either.

## Why an exporter

Unity can describe its own scenes better than anything outside it can. Its terrain API hands over heights, layer weights and trees directly. Its scene API resolves nested prefabs, overrides and parent transforms into final placements. Reading the files instead would mean a reader for Unity's binary terrain format and for its YAML scene format, including prefab resolution. So conversion is split in two:

1. **Export, in Unity.** `WolfEngine.UnityExporter` is an editor-only Unity package. Add it to a Unity project by path (`"com.wolfengine.unity-exporter": "file:/path/to/WolfEngine.UnityExporter"` in `Packages/manifest.json`). It writes a neutral folder in Unity's own space, referring to Unity assets by path.
2. **Import, in WolfEngine.** `UnitySceneImporter` (`WolfEngine.Editor/UnityImport/`) reads that folder and creates WolfEngine assets and a new scene.

Running the export needs Unity and a Unity licence. Anyone moving a project off Unity has both; it does mean the export cannot run in CI.

## Running it

Export from **Tools > WolfEngine > Export Open Scene...** in Unity, or in batch mode:

```sh
Unity -batchmode -nographics -projectPath <unity project> \
  -executeMethod WolfEngine.UnityExporter.WolfSceneExporter.ExportFromCommandLine \
  -wolfScene "Assets/Path/Scene.unity" -wolfOutput <folder> -logFile <log>
```

Import with the `import_unity_scene` automation tool. It takes:
- the export folder;
- the Unity project, which textures are read from;
- a target folder under `Assets`;
- a new scene name.

It returns what was imported, skipped and approximated. Assets go under the target folder in `Terrain`, `Meshes`, `Materials`, `Textures`, `Prefabs` and `Foliage Types`. On the Forest demo the import takes about five minutes, most of it texture conversion.

## The export folder

`scene.json` holds format version 2. The importer still reads format 1, which has no `sceneObjects`, node ids or node components, and places its instances flat under a `Props` entity.

- **Terrains:** position, size, map resolutions, layers (textures, tiling, remaps), tree prototypes (prefab paths), and trees. Tree positions are 0 to 1 across the terrain; each tree has a rotation about Y and separate width and height scales.
- **Object ids:** every scene object and instance object has an `id`, made from Unity's own id for it (`GlobalObjectId`: its file id and that of the prefab instance it is in, as `g<object>_<instance>` in hex). It stays the same from one export to the next, so the entities the import derives from it keep their ids too.
- **Additional scenes:** `WolfSceneExporter.Export(scene, folder, additionalScenePaths)` exports scenes a game loads over the scene, such as an open world's streamed chunks, into the same `scene.json`, so their prefabs, meshes and materials are converted once with the scene's. `additionalScenes[]` lists each one's path and GUID. Their objects are in `prefabInstances` and `sceneObjects` like the scene's own; those at an additional scene's root carry its path as `scene`, and their ids start with its GUID (`<guid>/g…`), since Unity's file ids are only unique within one file. Only their hierarchy is exported: not their terrains, directional lights, cameras, loose mesh objects or water. Scenes that were not open are opened for the export and closed after it.
- **Prefabs without a scene:** `WolfPrefabExporter.Export(prefabPaths, folder)` exports prefabs no scene places, such as the items a game's data spawns, with their meshes and materials. Its `scene.json` holds only prefabs, meshes, materials and the physics layers; `UnityPrefabImporter.Import` imports it.
- **Prefab instances:** every prefab instance, inactive ones included, with its prefab path, world transform, `id` and `parent` (the id of the object it hangs from, or null). Each one records how many overrides it has beyond its root transform, and of what kind. Its `nodes[]` are the instance's objects that come from its prefab, root first, each with:
  - `id`, `prefabNode` (index into the prefab's nodes) and `parent` (index into `nodes`);
  - its name, `active`, local transform and `transformOverridden`;
  - `rendererEnabled`, only where the instance switches its mesh renderer on or off unlike its prefab, such as the originals a mesh combiner disabled after baking them into a combined mesh;
  - its components with the instance's values (see below), each marked `overridden` or `added` where the instance changed or added it, and `removedComponents`.
- **Scene objects:** every other GameObject, including those added under a prefab instance, with `id`, `parent` (an id or null), name, `active`, local transform, its renderer and its components.
- **Prefabs:** every prefab the scene places, as terrain trees or as instances.
  - Each prefab's hierarchy with local transforms, and its mesh renderers with their mesh and materials. Node ids are `<prefab GUID>:<index>`.
  - Its LOD group, with its reference point, size and per-level renderers.
  - The components on each node (see below), and the type names of the others, so the import can report them.
- **Node components**, on prefab nodes, instance nodes and scene objects alike (`NodeComponentWriter`):
  - `components[]`: every MonoBehaviour from an assembly not named `Unity*`, as `{type, enabled, overridden, added, fields}`. `fields` comes from `SerializedFieldWriter`: Unity's field names, enums as names, asset references as `{assetPath, key, type}` and references to an object in the same scene or prefab as `{sceneObject: id, type, componentIndex}`.
  - `colliders[]`: Box, Sphere, Capsule and Mesh, with `isTrigger`, `center`, `layer` and their shape (`size`; `radius`; `height` and `direction`; `mesh` key, `convex` and `meshBounds`).
  - `rigidbody`: mass, kinematic and gravity.
  - `light`: type, colour, `intensity` in HDRP's native unit for the type (`intensityUnit`: candela, lux or nits) and the inspector's `lightUnit`, colour temperature, range, spot angles, area size, shadows and enabled.
  - `fogVolume`: an HDRP `LocalVolumetricFog`'s size, albedo, mean free path, per-face fades, blending mode, distance fade and whether it has a mask.
  - `tag` and `layer`.
- **Physics:** Unity's layer names and, per layer, the mask of layers it collides with.
- **Skipped:** inactive objects (exported, and imported disabled), reflection probes and missing scripts, counted.
- **Materials:** every material those prefabs use, with each property its shader declares (floats, colours, vectors, textures with tiling), its shader name and keywords.
- **Meshes:** every mesh, as glTF under `meshes/`, with one glTF mesh per submesh named `sub0`, `sub1` and so on.
- **Loose mesh objects, lights and cameras,** with world transforms.

Beside it, per terrain:

- `terrain_N_heights.r16`: 16-bit heights, row-major, rows along +Z.
- `terrain_N_alphamaps.u8`: one byte plane per layer, in the same row order.
- `terrain_N_holes.u8`: one byte per hole cell, 1 for a hole, at `holesResolution` (the heightmap's resolution less one), in the same row order. Written only for a terrain with holes, as `holesFile`.
- `terrain_N_details.u16`: one 16-bit plane per detail prototype at the detail resolution, in the same row order, as `GetDetailLayer` returns it.

`scene.json` also records the detail prototypes (prefab or texture, width and height ranges, align to ground, density), the detail scatter mode and resolution, and the terrain's detail distance and density.

## Conversion

- **Space** (`UnitySpace`):
  - Both engines are left-handed, +Y up, +Z forward, in metres, so positions, rotations and scales carry over unchanged.
  - That holds for models only because they come from the exporter's glTF rather than the source FBX files. The two engines mirror an FBX along different axes, which would leave a model turned a half turn about Y.
  - The exporter negates Z for glTF, which is right-handed, and reverses each triangle. Mirroring moves the viewer with the geometry, so Unity's clockwise front faces would otherwise become glTF back faces. WolfEngine's importer negates Z again and gets Unity's vertices back exactly.
- **Terrain** (`UnityTerrainGrouping`, `UnityTerrainConversion`):
  - Unity terrains that share a size and heightmap resolution and sit on one grid become the tiles of one tiled terrain (see `terrain.md`); any other terrain, such as a large low-resolution background, becomes a terrain of its own. Both engines store heights at vertices with neighbours repeating their shared edge, so a Unity terrain's heightmap is a tile as it is.
  - Tiles count whole tiles from the world origin, so a 1 km Unity terrain at (1000, 0, -2000) is tile (1, -2), and adding terrains to the world later keeps every tile's coordinate. A grid that misses the origin is shifted by less than a tile. A Unity terrain spans from its position along +X and +Z, and tile (0, 0) is centred on the entity, so the entity goes half a tile in from the corner of tile (0, 0), whether or not that tile has a terrain. A single terrain is tile (0, 0), with its entity at its centre.
  - Heights carry over sample for sample, with the height scale set to the Unity height range. Terrains of one group at different heights or with different height ranges are re-encoded into one range and reported. Where neighbouring terrains disagree on a shared edge sample, every tile holding it gets the mean, and the largest step is reported.
  - The tiles' layers become one layer set, matched by Unity terrain layer asset, and each terrain's layer maps are written against it. A terrain whose alphamap is smaller than its group's largest is resampled to it and reported.
  - Chunks divide a tile evenly and start on a height sample: a power-of-two number of sample spacings near 64 m, at least 32 (62.5 m on BCAB's 1 km tiles of 1025², 625 m on its 10 km background). The nearest level is drawn at the heightmap's spacing and ray tracing at half that; the component default of 32 quads per 64 m smooths away most of a Unity heightmap's detail.
  - Holes carry over cell for cell onto the tile's hole mask (`UnityTerrainConversion.ApplyHoles`); Unity's `GetHoles` reports solid cells, which the exporter inverts. See `terrain.md`, [Holes](terrain.md#holes).
  - Each layer map texel keeps its four heaviest Unity layers, the most a WolfEngine texel holds. The import reports the mean weight dropped; on the Forest demo it is zero.
  - The report's `Terrains` lists each terrain made: its Unity terrains, tile range, resolutions, layers, trees and what was reconciled.
- **Layers:**
  - Unity tile size becomes layer scale.
  - Diffuse becomes albedo, with the diffuse remap baked in.
  - Unity's mask map holds metallic, occlusion, height and smoothness. It is remapped and split into an ORM map (occlusion, 1 − smoothness, metallic) and a height map.
  - Normal maps copy over as they are. A normal scale other than 1 and non-square tiling are reported, not converted.
- **Prefabs** (`UnityPrefabImporter`):
  - Each Unity node becomes an entity with its local transform. A renderer with several submeshes becomes one child entity per submesh, since a WolfEngine renderer draws one mesh with one material.
  - A LOD group becomes a `LodGroup`. Unity's transition heights carry over directly, since both engines measure the bounds' projected height on screen. The radius is half Unity's group size, and the last transition, where Unity culls, is dropped. Renderers get the level range of the LODs that list them.
  - Inactive nodes import as disabled entities. A renderer, collider or light disabled in Unity imports as a disabled component (see `World.SetEnabled<T>`), so an instance or gameplay can switch it on, and nothing draws, collides or lights twice. Other components are listed in the report.
- **Materials** (`UnityMaterialConversion`):
  - Every shader the pack uses follows HDRP Lit's property names, sometimes with a layer prefix (`_TrunkBaseColorMap`, `_BaseNormalMap`) or suffix (`_BaseColorMap0`). The layer is found from the textures present, and the first one is converted.
  - Colours are converted from sRGB to linear.
  - The HDRP mask map (metallic, occlusion, detail mask, smoothness) is remapped and repacked as ORM.
  - The alpha-test and double-sided keywords carry over.
  - The Visual Engine's geometry shaders (`BOXOPHOBIC/The Visual Engine/Geometry/...`), which By Coin and Blade's Synty trees, bushes and grass were converted to, keep HDRP's alpha-test and double-sided properties off. Their own settings are read instead: `_RenderClip` (or the `TVE_ALPHA_CLIP` keyword) for alpha clip, `_MainAlphaClipValue` for the cutoff, `_RenderCull` 0 for two-sided, and the `_Main` layer's albedo, normal, colour, metallic and smoothness. A clipped, two-sided one becomes Foliage, translucent by its subsurface intensity when it uses a subsurface shader. Their wind, colour variation, dryness and overlay are reported as left out.
  - An alpha-tested material whose albedo has no texel under its cutoff imports as opaque. It renders the same, costs less, and keeps a trunk that shares its leaves' clipped, two-sided shader from shading as foliage.
  - Albedo with alpha imports as `BaseColorTransparent`, which is sRGB like `BaseColor` but compresses to BC3, keeping full alpha; `BaseColor` (BC1) keeps one bit.
  - An alpha-tested material's albedo preserves alpha coverage in its mips at the material's cutoff (`TextureImportSettings.PreserveAlphaCoverage`). The pack's leaf materials cut off at 0.65 to 0.85, where box-filtered mips lose most of their leaves by the time a tree is a few hundred pixels tall. Unity's own Mip Maps Preserve Coverage is not read: it preserves coverage at the texture's reference value, 0.5 in this pack, which those materials do not test at.
  - **Reported approximations:** other layers (bark, top cover, layered-lit layers), the per-instance dry colour, and planar and triplanar mapping, which draw with the mesh's own UVs.
- **Detail** (`UnityDetailConversion`): WolfEngine grows detail from layers rather than storing a map per plant type (see `foliage.md`), so the detail maps are fitted to the layers.
  - Each mesh detail prototype becomes a foliage type named `<prefab> Detail`: drawn out to Unity's detail distance, shadowed to 25 m, never ray traced, fading over the last quarter of its distance.
  - Its painted density is fitted as a weighted sum of the layer weights, by non-negative least squares over 2 m blocks. Each layer that grows anything gets a biome, `<terrain> <layer>`, with one entry per prototype it grows.
  - On a tiled terrain, prototypes are matched across tiles by prefab and fitted over every tile that paints them, giving one density per layer. A biome grows wherever its layer is, so a plant painted on some tiles also grows on others with its layers; the report names how many tiles painted each.
  - The height range carries over, the width as a ratio of the height, and align to ground as normal alignment.
  - In instance count mode a map value is plants per cell. Coverage mode is approximated as the prototype's density in plants per square metre at full coverage; the Forest demo uses instance count mode.
  - Grass billboard prototypes (textures, not meshes) are skipped and listed.
  - The report gives each prototype's fitted density per layer, the plants painted and fitted, and the relative error per block. On the Forest demo the totals match within a few percent, but the error is 0.8 to 1.0: the demo's detail was painted independently of its layers, so the import keeps how much of each plant grows on each layer, not where Unity put it.
- **Trees:** each prototype uses its converted prefab, through the project foliage type that already draws it or a new one with default distances, matched across a tiled terrain's tiles by prefab. The types go into the terrain asset's type list and every tree into the placed foliage of the tile it stands on (`TerrainAsset.Foliage`, written as the tiles' `.foliage` files; see `foliage.md`), so the terrain component needs no foliage reference. Width and height scale carry over separately.
- **Hierarchy** (format 2):
  - Every scene object becomes an entity, and every prefab instance a linked prefab instance, each under its Unity parent with its local transform.
  - An instance takes Unity's names, and the transforms, components and active states it overrides; values equal to the prefab's are not saved as overrides. A `rendererEnabled` switches the renderers the node got from its prefab, and is saved as a component enabled override (`PrefabOverrides.EnabledComponentTypeIds`). This is what keeps By Coin and Blade's town from drawing each building part twice: its `MeshCombiner` baked the parts of each building into a combined mesh, added as a scene object under the instance, and disabled the originals on the instance. A combined mesh is baked once in the Unity editor, so a part moved after baking is missing from it and Unity does not draw it either (27 roof edge pieces in By Coin and Blade's town); the import keeps such a part disabled too, rather than drawing what Unity hides. The report's `Components.DisabledRenderers` counts the mesh renderers that import disabled. Prefab objects the instance removed are disabled, and components it removed are kept and reported, since a WolfEngine instance cannot drop them.
  - Inactive objects import as disabled entities, enabled the way Unity's `activeInHierarchy` would be: an entity is enabled only when it and every object above it is active. Prefabs drawn as terrain trees or detail still leave inactive nodes out.
- **Additional scenes as cells** (`UnitySceneImportRequest.Cells`): each additional scene's objects go under an entity named after the scene, at the origin, so their local transforms stay their world transforms. `UnitySceneCellLayout` gives the cell size and each scene's cell coordinates, and the group entity and everything under it are saved in that spatial cell (`cells/<X>_<Y>.cell.json` beside the scene); the scene's own objects, its terrain, water, lights and camera stay in the global cell. The cell size is saved in the scene file (`SpatialCellSizeMeters`), so a streamer can tell each cell's bounds from its coordinates without loading it. Without a layout, or for a scene it does not list, the content stays in the global cell. The group entity's id derives from the scene's GUID, and the objects' from their ids as everywhere else, so they survive re-imports. The report's `AdditionalScenes` gives each scene's cell, its prefab instances, other objects and entities, and how many objects at its root lie outside its cell. All cells load with the scene; nothing streams them yet.
- **Unity impostors on scene objects:** prefab impostor levels are rebaked as WolfEngine impostors, but the exporter writes no level of detail group for a scene object, so a scene object drawing an Amplify Impostors or The Visual Engine impostor would be a white card over its own level-0 meshes at every distance. Its renderer is left out and counted in the report's approximations; the level-0 meshes draw at every distance instead.
- **Prefab instances** (format 1): placed as linked prefab instances with their world transform under a `Props` entity. Prefabs that draw nothing are skipped and counted per reason, and overrides are counted per kind.
- **Colliders** (`UnityPhysicsConversion`):
  - Box, sphere and capsule carry over. A capsule's height loses its caps; one along X or Z goes on a child entity turned onto that axis, since WolfEngine capsules stand along Y.
  - A mesh collider keeps its mesh on a static body, a convex one included. On a moving body, which a WolfEngine mesh collider cannot be, it becomes the box of its mesh's bounds.
  - WolfEngine holds one collider per entity: the node's first solid collider (else its first) goes on the node's entity and the others on child entities named `<node> <Type> Collider <n>`. A dynamic body keeps only its first solid collider.
  - A trigger without a rigidbody becomes a kinematic sensor body, so it reports what moves through it; a trigger mesh, a static sensor. A rigidbody becomes a kinematic or dynamic body with its mass and gravity.
  - The layer and its row of Unity's collision matrix become a `CollisionFilter`.
  - A disabled collider imports with its shape component disabled, so it stays out of the physics world until it is switched on; an instance that disables or enables its node's own collider does the same.
- **Lights** are photometric in both engines: a WolfEngine light's intensity times its falloff is the illuminance it gives a surface facing it, and [auto exposure](auto-exposure.md) meters the result in HDRP's EV100. The scale differs. HDRP shows a sunny scene at about EV100 15 and its sun is 100,000 lux; WolfEngine scenes are lit for an exposure of about one, EV100 0, with a sun of 1 to 4. The import multiplies every light by two to the minus the EV100 Unity shows the scene at (`UnityLightConversion.GetIntensityScale`), which keeps the image when the scene's exposure limits come down by as many stops. The default, `UnityLightConversion.DaylightIntensityScale`, is for daylight, EV100 15: BCAB's 106,000 lux sun becomes 3.2. A scene at a fixed EV100 of 0, such as a torch-lit dungeon, keeps HDRP's values with a scale of one.
  - Directional lights are scaled by `LightIntensityScale`, and colour temperature is folded into their colour. From export format 2 they come on the node they sit on, like other lights, so a sun keeps its parent, such as a day and night cycle that turns it. Format 1 exports carry only the scene's light list, which becomes entities at the scene root.
  - Point, spot and area lights on any node become point lights (`UnityLightConversion`), the only local light WolfEngine has. Each emits the flux of the Unity light: a spot's candela times its cone's share of the sphere, an area light's luminance times its area over four.
  - WolfEngine's point light falls off as (1 − d/range)², with no inverse square, so no intensity matches Unity's I/d² everywhere. The conversion matches it at a quarter of the range, which is also what a least-squares fit in stops over the range picks. From 15% of the range out the light is within about a stop of Unity's, a stop brighter around half the range, and darker close in: four stops at 5% of the range. Lit rooms fall off more gently than in Unity. `LocalLightIntensityScale` multiplies the result; keep it equal to `LightIntensityScale`, so lamps stay as bright against the sun as in Unity.
  - Colours are converted from sRGB to linear. Shadows are reported: WolfEngine point lights cast none. A disabled light, on a prefab or by an instance's override, imports as a disabled `Light` with its intensity.
- **Fog** (`UnityFogConversion`): a `LocalVolumetricFog` becomes a box `FogVolume` with its size and albedo, extinction one over the mean free path, and the mean of its six face fades as the blend distance. A density mask and distance fade are reported. So are the `Overwrite` and `Max` blending modes, which become additive.
  - A volume blending by `Multiply` or `Min` scales the fog already there instead of adding its own: HDRP multiplies the density in its box by one over its mean free path, so a mean free path of 5 m thins the fog to a fifth. WolfEngine fog volumes only add fog, so such a volume is left out and reported with its factor. Converting it as 0.2/m of fog would fill its box. A game can apply the factor to the scene's global fog (BCAB does).
- **Reflection probes** are counted and skipped: DDGI covers them.
- **Camera:** the main camera becomes a camera entity, which drives the view in Play mode.
- **Animation** (`UnityClipImporter`, `UnityAnimatorControllerConversion`; see `Manual/Animation.md`):
  - A clip's events become markers named after their function, with the event's int, float and string parameters as the marker's `IntValue`, `FloatValue` and `StringValue`. An object parameter, such as an `AudioClip`, is exported as its asset path (`objectParameter`) and becomes the string payload when the event has no string; an event with both keeps the string and is reported.
  - An animator controller's layers become Blend or Mask Blend nodes whose curves blend by `UseBaseWhenMissing`, as Unity layers do: a layer whose clip lacks a curve leaves the base layer's value alone.
  - Animator parameters that gameplay flags were kept in, set by StateMachineBehaviours, have no WolfEngine equivalent. A game converts them into clip curves and markers itself; BCAB's `BcabImport` does, and its README lists the rules.

- **Water:**
  - Water tools such as R.A.M. keep their splines in their own components, which a package without the tool lacks. The exporter writes each surface drawn with a `/Water/` shader as world-space mesh data instead.
  - Rivers are rebuilt from the surface's rows and lakes from their outlines, as water bodies with Water materials. See `water.md`.
  - The Forest demo has 4 rivers, two of them with waterfalls, and 8 lakes and swamps. Its other R.A.M. splines are roads, which are not imported: their meshes live inside the scene file and have no mesh asset.
  - Crest 4 water is exported from its own components (`crestWater` in `scene.json`): the ocean becomes an ocean body with waves fitted to its spectrum, and each spline with a height input a river, or a lake when it is level and still. Splines that only feed flow, foam or waves are skipped and reported. Water from scenes streamed in with the imported one, such as an open world's chunks, comes from a separate file (`UnitySceneImportRequest.AdditionalCrestWaterFiles`). See `water.md`.

## Game components

A game converts its own MonoBehaviours by registering an `IUnityComponentConverter` per Unity type name in `UnityComponentConverters` and passing it as `UnitySceneImportRequest.ComponentConverters` (or to `UnityPrefabImporter.Import`). `import_unity_scene` passes none: it converts the built-in components and counts every game component in the report.

```csharp
var converters = new UnityComponentConverters(new GameDataResolver(keysToAssets))
	.Register("World.Door", context =>
	{
		context.TryGetField("id", out var id);
		context.TryGetField("openRotation", out var open);
		context.Set(new Door
		{
			SaveId = id.GetString() ?? string.Empty,
			OpenRotation = open.GetSingle()
		});
	});
var report = importer.Import(new UnitySceneImportRequest(exportFolder, "Assets/Imported", "StartingDungeon", unityProject, ComponentConverters: converters));
```

- **When it runs:** on each prefab's entity with the prefab's values (`UnityComponentSite.PrefabAsset`), so a prefab spawned at runtime has the result; again on a placed instance's entity when the instance overrides or adds the component (`PrefabInstance`); and on scene objects (`SceneObject`). It runs once every entity of the prefab or scene exists.
- **The context** gives the component (`TypeName`, `Enabled`, `Fields` and `TryGetField`; what a converter does with a disabled MonoBehaviour is up to it, since a disabled Unity script still receives physics messages), its node (name, id, tag, layer, other components), the `World` and `Entity`, and:
  - `TryResolveEntity` / `ResolveEntity` for a `{sceneObject}` reference: the referenced object's entity, or for a collider the entity it was put on.
  - `TryResolveAsset` / `ResolveAsset<T>` for an `{assetPath, key, type}` reference: through the game's `IUnityAssetResolver` first (game data by its export key), then the prefabs and meshes this import converted.
  - `Set<T>` adds a component or replaces the one there. On an instance the entity already holds what the prefab's conversion gave it, so set rather than assume absence.
  - `Warn` adds a line to the report naming the component and node.
- **The report** (`UnitySceneImportReport.Components`) counts converted and unconverted game components per type, lights, colliders and fog volumes, once per object in the scene. A converter that throws becomes a warning and the import goes on.
- **Where the scene goes:** `UnitySceneImportRequest.ScenePath` puts the scene file at a project path of the game's choosing, for example following the Unity scene's folders (`Assets/Scenes/Dungeons/Crypt/Crypt.scene.json`). Cells are saved next to the scene file, so give each scene a folder of its own.
- **Render settings:** `UnitySceneImportRequest.RenderConfig` gives the scene a render config, written as `<scene> Render Config.data.json` in the target folder and assigned in its `WorldSettings`. HDRP volume profiles are not exported, so a game builds it from them itself; BCAB's `BcabImport` reads the profiles' YAML.

## Importing again

`UnitySceneImportRequest.Replace` imports over a scene imported before, which an import otherwise refuses to do. The target folder and the scene's own files belong to the import:

- Files the import writes again keep their ids, so an unchanged export rewrites the same files and leaves Git with nothing to commit. Each asset keeps the ids in the meta file beside it (`UnityImportIds`), and a new asset gets ids derived from its path, so an import into an empty folder gives the same ids each time too. glTF meshes keep their meta file, and the asset pipeline their sub-assets' ids by key.
- Entities get ids derived from the scene's or prefab's path and the Unity object they came from (its export `id`). Entities the import adds of its own, such as a submesh's or a second collider's, derive theirs from their parent's and their name; an entity of a placed prefab, from the instance and the prefab entity.
- Assets an earlier import wrote and this one does not are deleted, with their meta files.
- Before writing, the import deletes the folder's files apart from their meta files. If it fails part way, restore the folder from version control.
- **Holes only** (`UnitySceneImporter.ImportTerrainHoles`, automation tool `import_unity_terrain_holes(export_folder, scene_path)`): writes the holes of an export's terrains onto the terrains of an already imported scene, matching each terrain asset to the group of exported terrains with exactly its tiles and heightmap resolution, and rewrites only tiles whose holes changed. Heights, layers, foliage and the scene are left as they are, so hand edits survive; a terrain no group matches is reported and left alone.
- **Checking the result:** the `get_scene_component_counts` automation tool counts the entities holding each component type, gameplay components included, and `raycast` casts a ray against the scene's colliders, in Play mode or the authoring scene.
- **Headless:** the importer takes only project services, so a console tool can run it. Instantiating prefabs deserialises their components, so set an `AssetDatabase` instance registry first; one that loads no instances will do, since materials need the GPU.

## Not built yet

- Particle systems, audio sources, wind zones and other Unity components besides colliders, lights and fog.
- Spot and area lights as such, and shadows from local lights.
- Compound colliders on a dynamic body, and instance overrides to a node's second and later colliders.
- Removing a prefab's components from an instance.
- Material layers beyond the first, the dry colour variation, and planar and triplanar mapping.
- Keeping edits made to an imported scene or its assets when importing again: `Replace` writes them as the export has them.
- Meshes stored inside the Unity scene rather than as assets, such as R.A.M.'s roads, except on loose objects in a format 2 export.
- Detail placement that does not follow the layers. That needs override paint (see `foliage.md`), which has no importer yet.
- Grass billboard detail prototypes.
- Unity terrains of different sizes or resolutions joined as tiles; they import as separate terrains.
- Flat-shaded terrain materials, such as By Coin and Blade's `HDRP/TerrainLit2`: WolfEngine terrains shade smoothly.
