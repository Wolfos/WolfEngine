# Changelog

WolfEngine follows [semantic versioning](https://semver.org). While the version is 0.x, any release may change the public API; a breaking change bumps the minor version.

## 0.3.0

This release adds clear coats, glints and screen-space shadows, stops distant surfaces from flickering, and puts audio volumes in decibels. The editor can now be started on a given project by a launcher.

**Upgrading:** this release breaks the public API, and the compiler does not find every change: audio volumes and raw scene depth keep their names and types but mean something else. Read the [0.3.0 migration guide](0.3.0.md) before upgrading a game.

### Audio

- Volumes are in decibels, from -80 (silent) to 12, with 0 leaving a sound unchanged. `AudioVolume` converts from and to a linear multiplier.
- Positional sounds are silent beyond their `MaxDistance`, for every falloff. A looping `AudioSource` out of range no longer holds a voice, and when all voices are in use, inaudible ones are taken first.

### Rendering and materials

- Clear coat for opaque, alpha-tested and alpha-blended materials, such as lacquer on car paint, with its own strength and roughness. The glTF importer reads it from `KHR_materials_clearcoat`.
- Glints for opaque and alpha-tested materials and for terrain layers: flakes that sparkle in the sun, as in metallic paint or sand.
- Screen-space shadows, which shade dense grass down to its roots and give distant trees shadows beyond the range of the shadow maps. They are off by default; `RenderConfig.ScreenSpaceShadows` holds the settings.
- Scene depth is reversed, so distant water and terrain no longer flicker or cut through each other.

### Editor and tooling

- Numeric values in the inspector show their unit. Games can add one to their own fields with `[Unit("m")]`. Engine component fields no longer carry units in their names; the editor updates saved scenes and prefabs when it opens a project.
- Right-click a texture in the Assets window to generate a normal map from it, or a copy with colour extended under its transparent pixels, which prevents white or black edges on foliage.
- The material importer has a setting for whether a material without a metallic map is metal. It is not by default; such materials used to import as metal.
- `--project` and `--create-project` open or create a project from the command line, and `--content-root` selects the engine folder, so a launcher can manage both.
- The editor builds gameplay against its own engine folder, so a game no longer has to sit beside the engine. To open such a game's solution in an IDE, set the `WolfEngineRoot` environment variable to the engine folder.

### Fixes

- Looping sounds never coming back after another sound took their voice.
- Terrain layers with a normal map being lit as if the ground were flat, with a hard line in the sun's highlight at the horizon.
- The editor crashing after a new terrain was renamed. A terrain's tile folder now follows it when it is renamed, moved or deleted.
- Unsaved terrain edits being lost when assets were refreshed or moved, which could leave a scene that no longer loaded.
- Wrong colours along soft edges in imported PSDs with an alpha channel. Import existing PSDs again to correct them.
- Array groups in the inspector closing when their items changed.

### Documentation

- The Manual's audio page is split up, with new pages on [sound effects](../../Manual/SFX.md) and [music](../../Manual/Music.md).

## 0.2.0

This release is about streamed worlds on Direct3D 12: far fewer stalls, much less video memory and several GPU hangs fixed. It also simplifies exposure settings, reworks the animation clip editor, and removes the By Coin and Blade importer from engine code.

### Editor API

- Public additions for game tools that generate or edit content: terrain assets, tiles, holes, layer maps and placed foliage, with `TerrainAssetSerializer`; `AssetMetadataStore`, `MaterialAssetStore` and `GeneratedTextureWriter`; `ImpostorBakeService`; image loading and saving with `RgbaImage`; water spline creation; and helpers for project paths, gameplay type names and entity references.
- `HeadlessEditor.Create<T>` accepts constructor arguments.

### Rendering and terrain

- New scenes get a sun of intensity 3 instead of 1, and a new project's sun is angled down rather than lying on the horizon.
- Terrain normals come from a normal map per tile, so lighting, slope-driven layers and triplanar projection no longer change with a chunk's level of detail.
- Terrain is much cheaper to draw: in one large world the G-buffer pass went from 9.6 ms to 0.9 ms on an RTX 3060.

### Performance

- The editor window stays responsive while it works: window messages and input are handled on their own thread, apart from rendering.
- Scenes open faster. Terrains, transforms and water are prepared while the scene loads, textures and buffers upload without waiting for the GPU, meshes are packed in parallel and compute pipelines are created ahead of use.
- Compiled engine shaders are cached per user while no project is open, so the editor no longer compiles them again on every launch.
- Fewer CPU spikes while moving through a streamed world, in ray tracing updates, water and fog.
- On Direct3D 12, acceleration structures are sub-allocated and compacted and share their scratch memory. In one large terrain scene they went from 3.9 GB to 1.4 GB of video memory.
- Cheaper ray tracing updates every frame: skinned meshes are refitted instead of rebuilt (Direct3D 12), BLAS builds overlap on the GPU and the TLAS is updated in place when only transforms changed.

### Fixes

- GPU hangs on Direct3D 12 when entering Play mode, and when loading a second large scene filled video memory.
- Video memory growing with every Play session in scenes with terrain.
- Meshes drawn from a released buffer, and skinned meshes ray traced from stale geometry, after the shared mesh buffers grew.
- Direct3D 12 barrier validation errors after a frame was abandoned, for example while a view had no camera yet.
- Editor content overflowing a maximized window on Windows.
- Missing third-party licence texts for the Inter font and ACES.

### Editor and tooling

- The animation clip editor is reworked for markers and curves: they share a timeline with the dopesheet, curve keys and tangents can be dragged, and imported clips can be annotated without a skeleton.
- The frame profiler reports editor frames that take longer than 200 ms, with their slowest scopes and the time spent in garbage collection and JIT compilation. More loading and rendering work has its own CPU and GPU profiler scopes.

### Documentation

- A [Getting started](../../Manual/GettingStarted.md) tutorial that builds a small game, with the finished project to download.
- New Manual pages on the [animation clip editor](../../Manual/AnimationClipEditor.md), [animation graphs](../../Manual/AnimationGraphs.md), [retargeting](../../Manual/Retargeting.md) and [root motion](../../Manual/RootMotion.md).

## 0.1.2

A bug-fix release. It adds `PortableFileName` to the Editor API and breaks nothing.

### Fixes

- The editor crashing on its first frame on Direct3D 12 when compiling the impostor G-buffer shader. The impostor G-buffer and shadow shaders failed DXIL validation.
- An asset moved together with its `.meta` file, as `git mv` or the Finder does, disappearing from the asset database until the editor restarted.
- Imported and created files now follow Windows' naming rules on every platform. An import on macOS could keep names such as Unity's `Arm_Bear|Idle_1` clips, and the repository holding them would no longer check out on Windows. Project, material and folder names Windows would refuse are refused on every platform.

### Testing

- CI runs on Windows and macOS instead of Linux, so the D3D12 and Metal shader tests run on every push and pull request.
- Render regression tests capture scenes through the editor and compare them with reference images. The references are rendered on WARP, Direct3D 12's software renderer, so CI runs the tests without a GPU; `WOLF_D3D_ADAPTER=warp` selects it. See `docs/render-tests.md`.

## 0.1.1

A bug-fix release for the build machine. It changes no public API.

### Fixes

- Every model import failing on Linux when the .NET runtime was built by a Linux distribution. The native Assimp library is now also found under the portable runtime identifier.
- The docs workflow failing on build images with a newer .NET SDK.
- Two editor tests that failed on Linux.

### Testing

- CI also runs for `development` and for pull requests into it.

## 0.1.0

The first labelled release. Its centrepiece is a new, deliberate public API: games and game tools now see only what they are meant to use, and gameplay reaches engine functionality through DI service interfaces. It also brings everything developed since the last update of `master`: water, grass and foliage, terrain tiles, navigation, a character controller, gameplay UI, positional audio, dialogue, scene streaming, a Unity exporter and importer, and a round of rendering and performance work.

**Upgrading:** this release breaks the public API. Read the [0.1.0 migration guide](0.1.0.md) before upgrading a game or tool.

### Public API and architecture

- Two public surfaces: the **Gameplay API** (`WolfEngine`, `WolfEngine.ECS`, `.Physics`, `.Audio`, `.UI`, `.Dialogue`, `.Navigation`, `.Profiling`, `.Testing`) and the **Editor API** (`WolfEngine.Editor`, `WolfEngine.Editor.Tooling`), for game tools. Everything else is `internal`: the gameplay-facing assemblies went from 1,101 public types to 421, the editor from 558 to 154.
- Gameplay functionality is reached through DI service interfaces instead of statics and system methods: `IPhysicsQueries`, `IPhysicsSensors`, `ICharacterControllerService`, `ITerrainQueries`, `IWaterQueries`, `IPrefabService`, `INavigationService`, `IAnimationService` and `IFrameProfiler`. Each takes the `World` explicitly, and a game can replace any of them.
- Gameplay service interfaces hold only what gameplay calls: `IInputSystem`, `IAudioService` and `IVfxService` lost the members the engine host uses to drive them.
- Materials upload to the GPU automatically when a renderer first draws them and again when they change; gameplay no longer touches the render graph.
- `WolfEngine.Testing`: a headless harness, `GameplayTestHost`, that runs gameplay tests on the engine's real services, with simulated input, physics stepping and captured logs.
- `HeadlessEditor` opens a project with a ready import pipeline for game tools, without the editor's interface.
- `WolfEngine.Build` is merged into the editor, which gains a command-line build: `WolfEngine.Editor --build <project> <output>`.
- Public API is tracked: a PublicAPI analyzer fails the build when public API changes without being recorded.
- The serialization types that generated code calls stay public but are hidden from code completion.
- The engine has a version, 0.1.0, set in `Directory.Build.props`. The assembly version stays 1.0.0.0, because saved assets name engine types with it.
- Gameplay modules register their own DI services.

### Documentation

- API reference in three sections: Gameplay API, Editor API, and Engine API (which also documents internal types, for people changing the engine).
- A Releases section with the migration guide, and new Manual pages, including gameplay testing.
- Developer notes for most systems under `docs/`, among them water, terrain, foliage, navigation, physics, impostors, splines, cell streaming, cooked content, material upload and command-line builds.

### Water

- Water bodies: oceans, rivers authored on splines, and lakes, with ray traced reflections through a transparent pre-pass.
- CPU water queries for height, flow and normal, and a per-world water clock.
- Each world's water map is built once, and rivers rasterise by their quads.

### Terrain, foliage and grass

- Terrain tiles: worlds made of many terrain tiles, editing across tile edges, per-tile undo and a tile tool.
- Terrain holes, in rendering, ray tracing and collision.
- Grass and detail foliage with a per-view budget, foliage shading, alpha coverage mips, and tree painting with trees placed on the terrain.
- Placed foliage per terrain tile; selecting and editing single instances in the scene view.
- Foliage collision: static bodies for placed foliage near physics observers.
- Octahedral impostors as the last level of detail.
- Terrain LOD distances mean what they say; terrain skirts are sized from the ground around them.

### Navigation and physics

- Navigation: tiled navmesh baking (with on-demand tiles for large worlds), path queries, agents, obstacles and off-mesh links, an editor bake window and a debug view.
- Character controller, scene queries (raycasts, sweeps and overlaps) and bone hitboxes.
- Named physics layers; all colliders can be shown, and gameplay can draw gizmos.
- Only bodies something changed for are synced; colliders of the same mesh share one shape.

### Animation

- Root motion from clip curves.
- A 2D blend node; animation curves and markers usable by gameplay; gameplay can ask which state a state machine is in.
- Animation sockets are placed right after they are added; an animator keeps its state when only its clip set changes.

### Gameplay UI, input and dialogue

- Gameplay UI: keyboard focus, text fields, scrolling, nine-slice images, rounded masks, fades, world anchors, CSS transforms, reference sizes for screen UI, image tint, synthesized bold and italic, letter spacing, text decoration and character reveal.
- Input: gameplay cursor lock; keys and committed text are routed through the pointer router; held mouse buttons stay held while the cursor is locked.
- Yarn Spinner dialogue, keeping lines' hashtags and markup.
- A console command registry gameplay can register commands with, and a Console panel in the editor.

### Audio

- Positional audio sources, a listener, an Ambient bus, fades and a pause-proof clock.
- A layered music player that keeps playing through scene changes.

### Scenes and gameplay

- Scene cell streaming around the player, with assets loaded in the background and unused ones unloaded.
- Cross-scene entity references; gameplay can ask which scene a world holds.
- Per-component enabled state, saved, cooked and editable.
- Coroutines: an async/await scheduler per world, cancelled with the world.
- A per-user data folder for games.

### Unity import

- A Unity exporter package and an importer for scenes, prefabs, characters, animation clips and animator controllers.
- Terrain, terrain trees and detail, Crest water, lights in physical units, fog volumes, colliders, materials and UV transforms, and a scene's additional scenes as spatial cells.

### Rendering

- Level of detail for meshes.
- Auto exposure and per-property render volumes.
- Optional stochastic reflections, improved specular sampling, reflections that sample terrain, and shadow maps instead of light rays in reflections.
- Shadow strength per light; fog dimming.
- Ray tracing improvements and a cheaper TLAS rebuild on Metal.
- Asynchronous uploads on D3D12, a per-backend pipeline cache, and resource management moved into render passes.

### Performance

- Per-frame garbage cut from hundreds of megabytes a second to about 1 MB a second.
- Cheaper deferred lighting (gathered shadow PCF, packed DDGI probes, cheaper probe indexing) and a faster DDGI final gather.
- Terrain layer mips and terrain tiles built in parallel without per-texel allocation; low-weight terrain layers aren't sampled.
- Less frequent rigidbody updates.

### Editor and automation

- The editor remembers the camera position per scene; editor camera acceleration.
- Editing a scene's cell streaming in the Asset Editor; select-asset buttons and foliage type editing in the terrain asset editor.
- Many new automation tools for agents and tests, including water, navigation, physics, audio, memory use, log entries, input and gameplay UI.

### Fixes

- Editor black frames on DirectX.
- The engine not shutting down correctly on macOS; gameplay screens hanging at shutdown.
- Sunlight visible through walls; fog lighting up at screen edges in interiors.
- DDGI not reading foliage in Play mode.
- A built game losing a material's UV offset and scale.
- GLTF `.bin` changes now trigger a reimport.
- Navigation agents creeping down slopes or stopping short in dips.
