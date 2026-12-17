# Unreleased (0.1.0)

This page lists the breaking changes in the next release of WolfEngine and how to update a game for each of them.
Changes that do not affect existing game code are not listed.

0.1.0 is the first numbered release of WolfEngine.

## Overview

Until now every engine type was public, so a game could reach anything, including renderer plumbing and the systems
that drive the engine. In 0.1.0 the public API is what games and game tools are meant to use, and the rest of the
engine is `internal`:

- **Two public surfaces.** The [Gameplay API](../api/gameplay/index.md) is what gameplay code uses: the assemblies
  `WolfEngine`, `WolfEngine.ECS`, `WolfEngine.Physics`, `WolfEngine.Audio`, `WolfEngine.UI`, `WolfEngine.Dialogue`,
  `WolfEngine.Navigation` and `WolfEngine.Profiling`, plus the new `WolfEngine.Testing`. The
  [Editor API](../api/tooling/index.md) is what game tools use: `WolfEngine.Editor` and `WolfEngine.Editor.Tooling`.
- **Gameplay functionality is reached through service interfaces.** Physics queries, terrain and water queries,
  prefab spawning, navigation, animation sockets, profiling and character controllers used to be static classes,
  extension methods or methods on engine systems. They are now interfaces such as `IPhysicsQueries`, which a
  gameplay system takes as a constructor parameter. The engine registers the implementation, a game can replace it
  with its own registration, and a test can mock it. Every query takes the `World` it asks about.
- **Engine internals are internal.** The renderer, the asset pipeline, engine systems and the members the engine uses
  to drive its services are no longer visible to games.
- **Gameplay tests have a harness.** `GameplayTestHost`, in the new `WolfEngine.Testing` assembly, runs gameplay on
  the engine's real services without a window or renderer, so tests no longer build engine systems by hand.
- **Game tools have a headless editor.** `HeadlessEditor` opens a project with the editor's asset pipeline and
  services, so tools no longer wire importers and stores together themselves.

## Quick checklist

Most games need these steps. Each links to its section below.

1. Remove the `WolfEngine.Build` project from the game's solution and reference `WolfEngine.Editor` instead.
   [Build and solution changes](#build-and-solution-changes)
2. Replace constructor parameters such as `RigidbodySystem`, and calls to statics such as `Navigation`, `WaterQuery` or
   `FrameProfiler.Instance`, with the new service interfaces. [Services that replace statics and system methods](#services-that-replace-statics-and-system-methods)
3. Delete calls to `RenderGraph.EnsureMaterialResources` and `RenderGraph.RefreshMaterialResources`, drop the
   `RenderGraph` argument from `AssignMaterialAsset` and `AssignRuntimeMaterial`, and drop `RenderGraph` constructor
   parameters. [Materials and rendering](#materials-and-rendering)
4. Point the game's test project at `WolfEngine.Testing` and build test worlds with `GameplayTestHost`.
   [Gameplay tests](#gameplay-tests)
5. Open projects in game tools with `HeadlessEditor` instead of constructing editor services.
   [Game tools and the Editor API](#game-tools-and-the-editor-api)
6. Build, and look up any remaining error in [Types and members that are no longer public](#types-and-members-that-are-no-longer-public).

## Services that replace statics and system methods

Take the interface as a constructor parameter of a gameplay system or service. The engine registers every one of them
for gameplay, and a gameplay module can replace one by registering its own in `IGameplayModule.ConfigureServices`. See
[Gameplay modules and services](../../Manual/Gameplay.md).

| Before | After | Namespace |
| --- | --- | --- |
| `RigidbodySystem` queries (`TryRaycast`, `SphereCastAll`, `OverlapBox`, ...) | `IPhysicsQueries` | `WolfEngine.Physics` |
| `RigidbodySystem.RegisterSensorCallback` | `IPhysicsSensors` | `WolfEngine.Physics` |
| `CharacterControllerSystem.Move`, `SimpleMove` | `ICharacterControllerService` | `WolfEngine.Physics` |
| `TerrainRuntimeData` sampling | `ITerrainQueries` | `WolfEngine` |
| `WaterQuery` (static) | `IWaterQueries` | `WolfEngine` |
| `world.Instantiate(prefab, ...)` extension | `IPrefabService` | `WolfEngine` |
| `Navigation` (static) | `INavigationService` | `WolfEngine.Navigation` |
| `AnimationSystem.PlaceSocket` (static) | `IAnimationService` | `WolfEngine.Animation` |
| `FrameProfiler.Instance` | `IFrameProfiler` | `WolfEngine.Profiling` |

### Physics queries

All seventeen queries of `RigidbodySystem` moved to `IPhysicsQueries` with the same names and parameters, `World`
first as before: `TryRaycast` (both overloads), `RaycastAll`, `RaycastNonAlloc`, `TrySphereCast`, `SphereCastAll`,
`SphereCastNonAlloc`, `TryBoxCast`, `BoxCastAll`, `BoxCastNonAlloc`, `TryCastCapsule`, and `OverlapSphere`,
`OverlapBox` and `OverlapCapsule` with their `NonAlloc` variants. `RigidbodySystem` itself is internal.

Before:

```csharp
public sealed class ProjectileSystem : ISystem
{
	private readonly RigidbodySystem _physics;

	public ProjectileSystem(RigidbodySystem physics)
	{
		_physics = physics;
	}
}
```

After:

```csharp
public sealed class ProjectileSystem : ISystem
{
	private readonly IPhysicsQueries _physics;

	public ProjectileSystem(IPhysicsQueries physics)
	{
		_physics = physics;
	}
}
```

The calls themselves, such as `_physics.TryRaycast(world, ray, maxDistance, out var hit)`, don't change. See
[Screen points and world rays](../../Manual/ScreenToRay.md) for an example.

Other `RigidbodySystem` members:

- `TryMoveKinematicBody(world, entity, position, rotation, deltaTime)` is internal. Move a kinematic body by setting
  its transform; physics follows it:

  ```csharp
  world.SetWorldPosition(entity, position);
  world.SetWorldRotation(entity, rotation);
  ```

- `GetContactEvents` is internal. Contacts with sensors are reported through `IPhysicsSensors`. Contacts between solid
  bodies have no gameplay API in this release.
- `TrySampleTerrainSurface`, `TrySampleTerrainHeight`, `TrySampleTerrainNormal` and `TerrainSurfaceSample` are removed.
  Use `ITerrainQueries`.

### Sensor callbacks

`RegisterSensorCallback` moved to `IPhysicsSensors` and now takes the world whose contacts it reports.

```csharp
// Before
_subscription = rigidbodies.RegisterSensorCallback<BoosterPad, Vehicle>(OnBoosterContact);

// After, in IGameplayModule.OnLoaded(World world)
_subscription = sensors.RegisterSensorCallback<BoosterPad, Vehicle>(world, OnBoosterContact);
```

**Behaviour change:** a registration belongs to one world. It never sees another world's contacts, and it ends when
the world is removed, for example when a scene is unloaded. Register again for each world, typically in
`IGameplayModule.OnLoaded`, and dispose the subscription in `OnUnloading`.

### Character controllers

`CharacterControllerSystem.Move` and `SimpleMove` moved to `ICharacterControllerService` with the same signatures.
`CharacterControllerSystem` is internal; the engine runs it.

```csharp
// Before: public PlayerMovement(CharacterControllerSystem characters)
// After:
public PlayerMovement(ICharacterControllerService characters)
{
	_characters = characters;
}

// Unchanged call
var flags = _characters.Move(world, player, motion, deltaTime);
```

### Terrain queries

`TerrainRuntimeData` is internal. `ITerrainQueries` samples the ground of a whole world: `TrySample` returns a
`TerrainSample` with the terrain entity, the surface point, its normal and `Height`, `TrySampleHeight` returns only
the height, and `GetVersion` changes whenever the world's terrain changes.

Before:

```csharp
var runtime = new TerrainRuntimeData();
runtime.EnsureSampling(terrain);

if (runtime.TrySampleSurface(terrainTransform, position, out var point, out var normal))
{
	PlaceUnit(point, normal);
}
```

After:

```csharp
if (_terrain.TrySample(world, position, out var sample))
{
	PlaceUnit(sample.Point, sample.Normal);
}
```

- There is no transform parameter and no setup: queries answer for every enabled terrain in the world, at its current
  transform. Where terrains overlap, the highest surface wins.
- Code that compared `RuntimeVersion` and tracked the terrain's transform to rebuild caches compares
  `_terrain.GetVersion(world)` instead.
- **Behaviour change:** a world's terrains are checked on the first query of each frame. A terrain added, moved or
  edited after that is seen from the next frame.

The `TerrainAsset(string, Texture, Texture, Texture)` constructor was replaced by
`TerrainAsset.CreateSingleTile(name, heightmap, layerIndexMap, layerWeightMap)`. Tile, region-editing and snapshot
members of `TerrainAsset` are internal; terrain is edited in the editor.

### Water queries

The static `WaterQuery` is internal. `IWaterQueries` has the same members with the same parameters: `TrySample` (with
and without a time), `GetSurface`, `GetTimeSeconds` and `SetTimeSeconds`.

```csharp
// Before
if (WaterQuery.TrySample(world, position, out var water))

// After
if (_water.TrySample(world, position, out var water))
```

### Prefabs

The `World.Instantiate` extension methods are removed. Spawn through `IPrefabService`, with the same arguments after
the world. See [Spawning prefabs at runtime](../../Manual/Prefabs.md).

```csharp
// Before
var unit = world.Instantiate(_unitPrefab, position, rotation);

// After
var unit = _prefabs.Instantiate(world, _unitPrefab, position, rotation);
```

`Prefab.Instantiate(world, ...)` on an already loaded `Prefab` stays public. It spawns directly, past any
`IPrefabService` the game registered.

### Navigation

The static `Navigation` class is replaced by `INavigationService`: `FindPath`, `TryGetNearest`, `Raycast`, `GetState`
and `Synchronize`, with the same parameters.

```csharp
// Before
var status = Navigation.FindPath(world, start, end, path);

// After
var status = _navigation.FindPath(world, start, end, path);
```

- `Navigation.Unload` is removed: the engine forgets a world's navmesh when the world is removed.
- `Navigation.DefaultVerticalSearch` is removed. Nearest-point searches look at least 4 m up and down.
- `NavMeshDebug`, `NavigationSystem`, `NavMeshBuilder` and the bake input types are internal. Bake navmeshes in the
  editor.

### Animation sockets

```csharp
// Before
AnimationSystem.PlaceSocket(world, socket);

// After, with IAnimationService injected
_animation.PlaceSocket(world, socket);
```

`AnimationSystem` and `AnimationSystem.ForceFullEvaluation` are internal.

### Profiling

`FrameProfiler` is internal; take `IFrameProfiler` instead. `Measure` returns a `ProfilerScope`, which ends the
measurement when disposed.

```csharp
// Before
using var scope = FrameProfiler.Instance.Measure("Pathfinding");

// After
using var scope = _profiler.Measure("Pathfinding");
```

`IFrameProfiler` also has `RecordElapsed`, `BeginFrame` and `EndFrame`.

## Materials and rendering

Materials now upload themselves. A material is uploaded the first time a renderer draws with it, and changing one of
its properties, textures included, updates every draw that uses it from the next frame on. Nothing calls the renderer.

| Before | After |
| --- | --- |
| `renderGraph.EnsureMaterialResources(material)` | Delete the call |
| `renderGraph.RefreshMaterialResources(material)` | Delete the call |
| `meshRenderer.AssignMaterialAsset(asset, renderGraph)` | `meshRenderer.AssignMaterialAsset(asset)` |
| `meshRenderer.AssignRuntimeMaterial(material, renderGraph)` | `meshRenderer.AssignRuntimeMaterial(material)` |
| `RefreshResolvedAssets(renderGraph)` on mesh and skinned mesh renderers | Internal; delete the call |

Before:

```csharp
var material = new Material(source.ShaderPath)
{
	AlbedoTexture = source.AlbedoTexture,
};
_renderGraph.EnsureMaterialResources(material);
renderer.Material = material;

panel.AlbedoTexture = texture;
_renderGraph.RefreshMaterialResources(panel);
```

After:

```csharp
renderer.Material = new Material(source.ShaderPath)
{
	AlbedoTexture = source.AlbedoTexture,
};

panel.AlbedoTexture = texture;
```

`RenderGraph` is internal, so remove it from gameplay constructors. Unchanged: a material draws once all four of its
textures (albedo, ORM, normal and emissive) are set, and a `MeshRenderer` that doesn't move is re-read only on frames
its transform changed, so after swapping its material call `world.MarkWorldTransformChanged(entity)`.

Other rendering changes:

- The renderer's plumbing is internal: `RenderGraph`, `IRenderer`, frame snapshots, draw records, devices, buffers,
  command lists, pipelines and pass bindings. Gameplay works with components, `Material`, `Texture`, `Mesh` and
  [render features](../../Manual/RenderFeatures.md).
- `IRenderFeatureRegistry.UnregisterWorld` is removed: the engine removes a world's render features when the world is
  unloaded. Delete the call, and the member from any implementation of the interface.
- `ComputeShader` is loaded through `AssetRef<ComputeShader>`. Its constructor, `GetKernel` and backend details are
  internal; `Name` and `EntryPoints` stay public.
- `WolfEngine.Rendering.Screen` is internal. Read a camera's `Camera.ScreenResolution`, or the window from
  `IGraphicsSettings.Display` (see [Graphics settings](../../Manual/GraphicsSettings.md)).
- `Camera.Perspective` is internal; use `Camera.GetPerspective(targetSize)`.
- Water rendering types are internal: `WaterMap`, `WaterOcean` and the wave types. `WaterSurface` keeps `TrySample`,
  `IsEmpty` and `Empty`.

## Input, audio, VFX and UI interface changes

The engine drives its services through internal host-side interfaces. Members that only the engine called have left
the public interfaces, so implementations of these interfaces, such as hand-written test doubles, delete them.

### Input

`IInputSystem` no longer has `SetButton`, `SetAxis1D`, `SetAxis2D`, `ProcessPointerInput`, `SetPointerFocus`,
`AddTextInput` or `PointerFocused`; gameplay only registers callbacks and reads the mouse. The concrete `InputSystem`
is internal. Tests give input through the harness:

```csharp
// Before
var input = new InputSystem();
var heroInput = new HeroInput(input);
input.SetButton(InputActionBinding.KeyJ, true);

// After
using var game = new GameplayTestHost();
var heroInput = new HeroInput(game.GetService<IInputSystem>());
game.Input.SetButton(InputActionBinding.KeyJ, true);
```

Pointer input that tests used to route with `ProcessPointerInput` goes through `game.Input.Click` and
`game.Input.MoveMouse`, in pixels of `game.ViewportSize`.

### Audio

- `IAudioService.SetGamePaused` is removed. Pause the game with `World.Pause`; the engine pauses world sounds with it.

  ```csharp
  // Before
  _audio.SetGamePaused(true);

  // After
  world.Pause(MenuPause);
  ```

  where `MenuPause` is a `PauseReason` the game declares, such as `new PauseReason(0)`.
- `IAudioService.SetListener` is removed. The listener is the entity with an `AudioListener` component.
- `AudioService` and `MusicPlayer` are internal. Take `IAudioService` and `IMusicPlayer` instead of constructing them.
- `IMusicPlayer.GetState` is removed, with `MusicPlayerState`, `MusicLayerState` and `MusicPlaybackPhase`.
- The `AudioClip` constructor is internal; clips come from `AssetRef<AudioClip>`.

See [Audio](../../Manual/Audio.md).

### VFX

`IVfxService.Update(World, float)` is removed: the engine advances effects. Delete calls to it and the member from
implementations. `VfxService` and `VfxSystem` are internal. See [Visual effects](../../Manual/Vfx.md).

### Gameplay UI

`IGameplayUiSurface.Performance` and `IGameplayUiHost.AggregatePerformance` are removed, with `UiPerformanceSnapshot`.
Tests read what a surface rendered from the harness: `game.Ui.GetStatistics(surface).NodeCount`.

## Gameplay tests

The new `WolfEngine.Testing` assembly runs gameplay on the engine's real services, stepped the way Play mode steps
them. Reference it from the game's test project:

```xml
<ProjectReference Include="..\..\WolfEngine\WolfEngine.Testing\WolfEngine.Testing.csproj" />
```

`GameplayTestHost` replaces building worlds, systems and services by hand, most of which are internal now:

| Before | After |
| --- | --- |
| `new WorldManager()`, `CreateWorld`, `AddSystem`, `Update(dt, world)` | `game.World`, `game.AddSystem(system)`, `game.Step(dt)` |
| `new TransformSystem().PreRender(0, world)` | `game.PreRender(0)` |
| `WolfEnginePhysics.ConfigureServices`, `RigidbodySystem.PhysicsUpdate` | `game.GetService<IPhysicsQueries>()`, `game.StepPhysics()` or `game.Step()` |
| `WolfEngine.ConfigureServices` to get engine implementations | `game.GetService<ITerrainQueries>()` and so on |
| `new InputSystem()` and its `Set*` methods | `game.Input` |
| `LogService`, `ILogSink` | `game.GetService<ILogService>()`, `game.Log.Warnings` |
| `CursorLockState` | `game.GetService<ICursorLockService>()` |
| `CellStreamingService`, `CellStreamingSystem` | `game.GetService<ICellStreamingService>()` |
| `ConsoleCommandRegistry.Register`, `Execute` | `AddConsoleCommand<T>()` in the host's callback, `game.RunConsoleCommand(line)` |
| `world.SceneTargets` | `game.RegisterSceneTarget(entity, sceneId)` |
| `world.ClearPauseReasons()` | `world.Resume(reason)` for each reason held |

Before:

```csharp
var manager = new WorldManager();
var world = manager.CreateWorld(WorldTag.Game);
var services = new ServiceCollection();
WolfEnginePhysics.ConfigureServices(services);
var provider = services.BuildServiceProvider();
manager.AddSystem(new DoorSystem(provider.GetRequiredService<IPhysicsQueries>()));
manager.Update(1.0f / 60.0f, WorldTag.Game);
```

After:

```csharp
using var game = new GameplayTestHost();
game.AddSystem(game.Create<DoorSystem>());
game.Step();
```

Game services are registered in the constructor's callback, and a whole gameplay module can be run by passing it:

```csharp
using var game = new GameplayTestHost(services =>
{
	services.AddSingleton(clock);
	services.AddConsoleCommand<TimeCommand>();
});

var result = game.RunConsoleCommand("time 7.5");
```

**Behaviour change:** `game.Step` runs a whole frame, including physics, the engine's systems and the pre-render
phase, where a hand-built `WorldManager.Update` ran only the systems added to it. Tests that need their own order call
`StepPhysics` and `PreRender` one at a time.

The host registers no audio, graphics settings or render feature registry, because they need a device or a window.
Register a mock, for example with Moq, where the code under test takes one. See
[Testing gameplay](../../Manual/Testing.md) for the full guide.

## Game tools and the Editor API

The Editor API now holds what game tools use: `HeadlessEditor`, `GameBuilder`, the project and asset pipeline service
interfaces, asset file formats, scene authoring, Yarn compilation and the Unity importers. Editor windows, panels,
inspectors, undo, Play mode and the editor's concrete services are internal, and so is all of
`WolfEngine.Editor.Tooling`.

### Opening a project: HeadlessEditor

Tools that constructed the asset pipeline, metadata stores and importers themselves open the project with
`HeadlessEditor` instead. Opening runs the project's source migrations and refreshes its `Library`, as the editor does
when it opens a project, and mounts the engine's built-in content.

```csharp
using var editor = HeadlessEditor.Open(projectRoot);
var pipeline = editor.AssetPipeline;
pipeline.ReimportSource(editor.ProjectRootPath, "Assets/Models/Hero.fbx");
```

A tool that imports data assets defined by the game passes the gameplay assembly, and resolves editor services from
`editor.Services` or constructs its own types with them through `editor.Create<T>()`:

```csharp
using var editor = HeadlessEditor.Open(projectRoot, new HeadlessEditorOptions
{
	GameplayAssembly = typeof(MyGameplayModule).Assembly,
});

var metadata = editor.Services.GetRequiredService<IAssetMetadataStore>();
var importer = editor.Create<HeroImportTool>();
```

`editor.Project` is the project's `IEditorProjectService`. Dispose the editor to close the project.

### Building a game from the command line

`WolfEngine.Editor --build <projectPath> <outputPath> [--target <rid>] [--debug]` builds a game without opening the
editor window. It runs the same build as File > Build..., and exits with 0 when the game was built, 1 when the project
could not be opened or built, and 2 for invalid arguments. Build scripts that called `GameBuilder` from their own tool
can use it instead.

### Moved and internal editor types

- Asset authoring types moved from `WolfEngine.dll` to `WolfEngine.Editor.dll` with their namespaces unchanged: source
  meta files, model, texture and animation import settings, imported model files, and authored animation clip files,
  such as `AssetSourceMetaFile`, `ModelImportSettings`, `TextureImportSettings`, `ImportedModelAssetFile` and
  `AuthoredAnimationClipFile`. Tools that reference `WolfEngine.Editor` need no source change.
- Concrete editor services are internal: use their interfaces from `editor.Services`.

  ```csharp
  // Before
  var metadata = new AssetMetadataStore();

  // After
  var metadata = editor.Services.GetRequiredService<IAssetMetadataStore>();
  ```

  This applies to `AssetMetadataStore`, `EditorSceneFactory`, `MaterialAssetStore`, the asset creators,
  `TextureAssetStore`, `GameBuildService`, `ProjectTypeCatalog`, the navmesh and impostor bake services, and the
  editor's other implementations. `DataAssetStore` stays public.
- `IEditorProjectService.CreateProject`, `OpenProject` and `CloseProject` are internal: open and close a project with
  `HeadlessEditor.Open` and `Dispose`. Its database plumbing (`ReloadAssetDatabaseFromIndex`, `ReloadAssetMounts`,
  `SaveAssetDatabase`, `CloneCurrentAssetDatabase`, `AssetDatabaseRevision`) is internal; use `ReloadAssetDatabase` or
  `RefreshAssetSource`.
- `IProjectAssetPipelineService` keeps `RefreshProjectIncremental`, `ReimportSource`, `TryGetAsset` and the
  instantiation members. Whole-project initialise, refresh and rebuild, invalidation, deleted-source handling and
  database loading are internal.
- Importers and compilers are internal: `IThreeDFileImporter`, `IFontCompiler`, `IComputeShaderCompiler`,
  `IImageLoader`, `IShaderProvider` and their implementations, the shader compiler, mesh optimisation and impostor and
  splash baking. Tools no longer implement or call them; the headless editor's pipeline uses them.
- The Unity import helpers are internal (material, physics, detail and water conversion, plans and spaces). Use
  `UnitySceneImporter`, `UnityPrefabImporter`, `UnityCharacterImporter` and `UnityClipImporter`; component converters
  (`UnityComponentConverters`, `IUnityComponentConverter`, `IUnityAssetResolver`), `UnityLightConversion` and
  `UnityFogConversion` stay public.
- `WolfEngineEditor`, `EditorApplication`, the editor windows and preview scenes, and the `WolfEngine.Editor.Automation`
  types are internal.

## Build and solution changes

- **`WolfEngine.Build` is merged into `WolfEngine.Editor`.** Remove the `WolfEngine.Build` project from the game's
  solution, and reference `WolfEngine.Editor.csproj` where a project referenced `WolfEngine.Build.csproj`. The
  namespace changed from `WolfEngine.Build` to `WolfEngine.Editor.Build`, for `GameBuilder`, `GameBuildContext`,
  `GameBuildOptions` and `GameBuildResult`:

  ```csharp
  // Before
  using WolfEngine.Build;

  // After
  using WolfEngine.Editor.Build;
  ```

- **Test projects reference `WolfEngine.Testing`.** See [Gameplay tests](#gameplay-tests). Add the project to the
  game's solution if the IDE should show it.
- **Engine internals are not visible to games.** The engine shares internals between its own assemblies only. A game
  assembly, test or tool that relied on `InternalsVisibleTo` from the engine moves to the public API.
- **Version.** The engine's version is 0.1.0. The assembly version stays 1.0.0.0, because saved scenes, prefabs and
  data assets name engine types by assembly-qualified name.

## Types and members that are no longer public

This is a summary per area, not a full list. Anything else that games and game tools didn't use may also have become
internal. If your game needs an API that is no longer public, report it as an issue on the engine repository with
what you use it for: the fix is usually a gameplay service or a public member designed for that use, rather than
making the internal type public again.

| Area | Now internal | Use instead |
| --- | --- | --- |
| ECS | `World.MarkDirty`, `TrackTransformChanges`, `DrainTransformChanges`, `RemoveComponentPool`, the world-transform removal members, `LocalTransform.IsDirty`, `WorldTransform.Version`, `ComponentPool<T>`, `View` constructors, `World.ExecutionTag`, `World.SceneTargets` | World setters such as `SetLocalPosition`; `world.View<T>()` |
| Coroutines | `CoroutineScheduler.GetRunning`, `CoroutineInfo`, `CoroutineWait` | `ICoroutineService` |
| Engine setup | `WolfEngine.ConfigureServices`, `Ecs.ConfigureServices`, `WolfEnginePhysics` (`ConfigureServices`; `AddDefaultSystems` is removed), `AddWolfEngineGameplayUi` | The engine host registers services; tests use `GameplayTestHost` |
| Serialization | `BinaryAssetReader` and `BinaryAssetWriter` constructors and buffer members, `SerializedTypeRegistry` lookups, `SerializedType` members, `IEntityReferenceEncoder` | Generated serialization code keeps working; `SerializedTypeRegistry.Register` stays |
| Physics | `RigidbodySystem`, `CharacterControllerSystem`, `VehicleSystem`, `BoneHitboxSystem`, `RootMotionSystem`, `FoliageCollision`, `BoneHitbox.CreateRigidbody`, `MeshCollider.TryValidate` | `IPhysicsQueries`, `IPhysicsSensors`, `ICharacterControllerService` |
| Terrain | `TerrainRuntimeData`, `TerrainTile`, terrain draw and ray tracing records, terrain foliage data, `TerrainRaycastHit`, `TerrainAsset` tile and editing members, `TerrainComponent` resolved data | `ITerrainQueries`; edit terrain in the editor |
| Water | `WaterQuery`, `WaterMap`, `WaterOcean` and wave types, `WaterSurface` constructor, `WaterBody` spline helpers | `IWaterQueries` |
| Animation | `AnimationSystem`, pose sampling, retargeting, `AnimationRigBinding`, `AnimationGraphInstance` evaluation members, `CompiledAnimationGraph` internals, `Animator.Diagnostic` | `IAnimationService`, `Animator` and graph parameters |
| Navigation | `Navigation`, `NavigationSystem`, `NavMeshBuilder`, `NavMeshBuildInput`, `NavMeshDebug` | `INavigationService` |
| Audio | `AudioService`, `MusicPlayer`, `MusicPlayerSystem`, `SpatialAudioSystem`, `IAudioRuntime`, audio content plumbing, `AudioClip` constructor | `IAudioService`, `IMusicPlayer` |
| Dialogue | `IYarnProjectRuntimeResolver`, `YarnProjectArtifact`, `YarnProjectConstants`, `YarnScriptSummary`, `YarnProject.Program`, `DialogueCommand.Parse` | The dialogue runtime types |
| Input | `InputSystem`, pointer input routing types, `CursorLockState`, `MacOsInputHandler` | `IInputSystem`, `ICursorLockService` |
| Logging and console | `LogService`, `ILogSink`, `ConsoleCommandRegistry.Register` and `Execute`, `ConsoleCommandTarget` | `ILogService`, `AddConsoleCommand<T>()` |
| Scenes and streaming | `WorldManager`, `SceneLoadRequests`, `ApplicationQuitRequests`, `GameplayWorldSession`, `CellStreamingService`, `CellStreamingSystem` | `ISceneLoadService`, `IApplicationQuitService`, `ICellStreamingService` |
| Rendering | `RenderGraph`, `IRenderer`, render abstraction, frame snapshots, `Screen`, `GpuProfiler`, `ShaderSource`, `CompiledShaderArtifact` internals | Components, `Material`, `Texture`, `Mesh`, render features |
| Asset pipeline and importing | Asset pipeline, importers, image loading and runtime asset stores | `HeadlessEditor` in tools |
| Runtime | `RuntimeHostOptions`, `RuntimeSceneLoader`, `RuntimeAssetStore`, `RuntimeHost.Create` | The editor's build output |

Interfaces whose members are now partly internal can no longer be implemented outside the engine, such as
`IRuntimeAssetResolver` and `IMaterialTypeRegistry`. No game is expected to implement them.

## Remaining engine plumbing made internal

A final pass made the remaining engine plumbing in the gameplay assemblies internal. No game is expected to have used
any of it; if yours did, use the replacement in the right-hand column.

| Area | Now internal | Use instead |
| --- | --- | --- |
| Terrain and foliage | `TerrainTileLayout`, `TerrainTileSnapshot`, `TerrainHeightmapDirtyRegion`, `TerrainFoliageCellKey`, `FoliageInstance`, `FoliageInstanceId` | `ITerrainQueries` |
| Water | `WaterBodyPoint` | The `WaterBody` component and `IWaterQueries` |
| Splines | `SplineMath` | The `Spline` component's sampling methods |
| Rendering | `ITextureFactory`, `SkinnedGeometryResourceStatistics`, `DisplayResolutions`, `GraphicsBackendKind`, the shader request and reload types, the splash screen content types | `Texture` and `Material`; `IGraphicsSettings` for display settings |
| Rendering UI | `EditorViewportStateBus`, the scene viewport state types, `IUiFrameProvider`, `IGameplayUiFrameProvider`, `GameplayUiRenderFrame`, the UI draw data types | `IGameplayUiHost` |
| Asset pipeline | The per-asset runtime resolver interfaces (mesh, skeleton, prefab, animation, animation clip), `MaterialTypeRegistry`, `IMaterialTypeRegistry`, `ImportedTexture` | `AssetRef<T>`; `IDataAssetRuntimeResolver` for your own data assets |
| Scenes and streaming | `CoroutineService`, `CellStreamer`, `ICellSource`, `CellContent`, `StreamingCell`, `CellStreamingState`, `CellStreamingStage` | `ICoroutineService`, `ICellStreamingService`, `ICellListener` |
| ECS | `IWorldManager`, `SystemExecutionGroup`, `SceneEntityTargetEntry` | `IGameplayModule.CreateSystems`; `GameplayTestHost` in tests |
| Logging | `LogEntry`, `LogMessageKind` | `ILogService`; `GameplayTestHost.Log` in tests |
| Other | `AnimationStateInspection`, `NavMeshBuildStats`, `IEntityReferenceDecoder` | — |

### Serialization types used by generated code

The serialization source generator writes code into your gameplay assembly that calls `BinaryAssetReader`,
`BinaryAssetWriter`, `SerializedTypeRegistry`, `SerializedType`, `SerializedComponentType<T>`,
`SerializedDataAssetType<T>` and their read and write delegates. They stay public so that generated code compiles,
but they are now marked `[EditorBrowsable(EditorBrowsableState.Never)]` so they don't show up in code completion, and
they are documented in the Engine API rather than the Gameplay API. Don't call them from your own code: their
constructors and most members are internal, and they can change in any release.

## Public API is now tracked

Each public engine assembly records its public API in two text files next to its project: `PublicAPI.Shipped.txt` for
the API of released versions and `PublicAPI.Unshipped.txt` for API added or changed since. An analyzer fails the build
when the public API and these files disagree, so a change to the public API is always deliberate and visible in
review. At each release the unshipped entries move to the shipped file.

The tracked assemblies are the Gameplay API (`WolfEngine`, `WolfEngine.ECS`, `WolfEngine.Physics`, `WolfEngine.Audio`,
`WolfEngine.UI`, `WolfEngine.Dialogue`, `WolfEngine.Navigation`, `WolfEngine.Profiling` and `WolfEngine.Testing`) and
the Editor API (`WolfEngine.Editor` and `WolfEngine.Editor.Tooling`).

This changes nothing in game code. Engine contributors who add, change or remove public API update the unshipped file
in the same change, and add an entry to this guide when the change breaks games.
