# WolfEngine manual audit for a developer coming from Unity

**First goal** — From a clean checkout, make a cube move when I hold a key, stop Play, reopen the scene and run the same game outside the editor. I know C# and Unity. I have never opened WolfEngine.

I click [Manual on the documentation home page](../Documentation/index.md) and land on [Animation](../Manual/Animation.md). I learn how a character picks a walk or run clip. The [graph guide](../Manual/AnimationGraphs.md) asks me to use the Assets workspace. I still need to find the editor, create a project and learn what a workspace is. If I go back to the README and follow [Gameplay modules and services](../Manual/Gameplay.md), I meet a module, a service provider and a world before I know where to put a script.

**Write one continuous first-game tutorial first.** Use built-in shapes so the reader needs no downloads beyond the engine and its dependencies. Give each lesson a visible result and a way to diagnose the likeliest failure. Put advanced reference material one link away.

## Fix the entry points

- Add **Start here** as the first [Manual sidebar](../Manual/toc.yml) entry and point the [home page](../Documentation/index.md) and [README](../README.md#manual) there. Offer two routes on that page, **Build your first game** and **Find a Unity equivalent**.
- The working tree has eleven Manual articles and ten sidebar links. **Gameplay modules and services** is missing from the sidebar, though the [Gameplay API introduction](../Documentation/api/gameplay/index.md) links to it. Add it under Gameplay. The README list omits [Testing gameplay](../Manual/Testing.md) and [Render features](../Manual/RenderFeatures.md). Link to the shared index to avoid maintaining two lists.
- [DocFX](../Documentation/docfx.json) includes the Manual, API and release content. The separate `docs/` notes and [gameplay UI README](../WolfEngine.UI/README.md) sit outside that selection. Move or adapt the useful material into the Manual and link to it from the old location. Keep a single maintained version.

## First session — six missing lessons, in reading order

### 1. Get the editor running

*“There’s no Hub. Which project do I run?”*

Show how to obtain the [source distribution](../README.md#the-vision), check the .NET 10 SDK, restore dependencies and run [WolfEngine.Editor](../WolfEngine.Editor/WolfEngine.Editor.csproj) from the checkout. Give tested Windows and macOS instructions, including graphics prerequisites, how to recognize a successful first launch and where startup errors appear. The [build workflow](../.github/workflows/dotnet.yml) is a starting point for the SDK and Metal toolchain checks.

**Pass** — I reach **File > New Project** and know which parent folder to choose.

### 2. Create and reopen a project

*“Can I put my game anywhere? Which solution goes in Rider?”*

Show this layout **before** the [New Project dialog](../WolfEngine.Editor/UI/MenuBar.cs). The [generator](../WolfEngine.Editor/Projects/ProjectGameplayScaffolder.cs) writes relative references such as `../../WolfEngine/WolfEngine/WolfEngine.csproj` from the gameplay project. The [project creation test](../WolfEngine.Editor.Tests/AssetsWindowTests.cs) checks those paths. With the generated references unchanged, the game and the checkout named `WolfEngine` are siblings.

```text
Work/                         Choose this as Parent Folder
  WolfEngine/                 Engine checkout
    WolfEngine.sln
    WolfEngine/WolfEngine.csproj
  FirstGame/                  Created by the editor
    FirstGame.sln             Open this in the IDE
    WolfEngineProject.json
    Assets/
    Gameplay/
      FirstGame.Gameplay.csproj
      GameplayBootstrap.cs
```

Explain the [project folder and generated Library](../WolfEngine.Editor/Projects/EditorProjectService.cs), what belongs in version control and how to fix unresolved project references.

**Pass** — I can build the generated gameplay project and reopen `FirstGame/` with **File > Open Project**.

### 3. Find my way around the editor

*“Where are Hierarchy, Inspector, Project and Console?”*

Use one annotated image of each default [Scene and Assets workspace](../WolfEngine.Editor/UI/EditorWorkspaces.cs). Show **Window** for reopening panels, how to select and frame an entity, [fly the camera](../WolfEngine.Editor/EditorCameraMover.cs), move an object, undo and save. Explain which document the active workspace saves.

| What I look for in Unity | Where to start in WolfEngine |
| --- | --- |
| Hierarchy and GameObject | [Entities](../WolfEngine.Editor/UI/Windows/EntitiesWindow.cs) and an entity |
| Inspector | [Components](../WolfEngine.Editor/UI/Windows/ComponentsWindow.cs) for entity data, [Asset Editor](../WolfEngine.Editor/UI/Windows/AssetEditorWindow.cs) for selected assets |
| Project | [Assets](../WolfEngine.Editor/UI/Windows/AssetsWindow.cs) in the Assets workspace |
| Scene and Game views | [Scene viewport](../WolfEngine.Editor/WolfEngineEditor.cs) and its camera changes during Play and Pause |
| Console errors | [Log](../WolfEngine.Editor/UI/Windows/LogWindow.cs) for messages, [Console](../WolfEngine.Editor/UI/Windows/ConsoleWindow.cs) to type commands such as `help` |

**Pass** — I can create a cube, edit its transform, undo the edit and recover a closed panel.

### 4. Make a scene the game can render

*“I see the cube. Is that what the player sees?”*

Start from the [empty scene](../WolfEngine.Editor/Scenes/EditorSceneFactory.cs). Use [Create > Cube, Directional Light and Entity](../WolfEngine.Editor/Scenes/SceneAuthoringService.cs), then **Add Component > Camera** on the empty entity. Supply tested positions, rotations, scale, forward axis and a screenshot of the expected framing. Save, reopen, Play, Pause and Stop. Make a temporary change to demonstrate what the [runtime copy discards](../GLOSSARY.md#editor-scenes).

**Critical trap** — [Editor camera tests](../WolfEngine.Editor.Tests/WolfEngineEditorPhysicsTests.cs) show that Play can fall back to the editor camera, and Pause uses it even with a scene camera. The [standalone runtime](../WolfEngine.Runtime/RuntimeHost.cs) throws if there is no active camera.

**Pass** — Moving the editor camera away before Play still gives me the intended shot when I press Play.

### 5. Write my first C# behaviour and bind input

*“What do I attach instead of a MonoBehaviour, and who calls Update?”*

Show one complete example with filenames and namespaces. Start with automatic motion, then add a key so I can tell a registration error from an input error.

1. Define a small `Mover : IEntityComponent` with a visible speed field. Show **Build and reload gameplay**, the [stale and failed build indicators](../WolfEngine.Editor/UI/MenuBar.cs) and **Add Component** on the cube.
2. Put behaviour in an [IUpdate system](../WolfEngine.ECS/SystemInterfaces.cs) tagged [WorldTag.Game](../WolfEngine.ECS/WorldTag.cs). Show the exact replacement for `yield break` in the generated [CreateSystems](../WolfEngine.Editor/Projects/ProjectGameplayScaffolder.cs). Distinguish the module's own update from a registered system.
3. Iterate `world.View<Mover, LocalTransform>()`, use delta time and [World.SetLocalPosition](../WolfEngine.ECS/World.cs). Explain [local and world transforms](../WolfEngine.ECS/Transform.cs), value copies and reference edits. Duplicate the cube and give each a different speed to show how one system processes both.
4. Bind a button through [IInputSystem](../WolfEngine/Input/InputSystem.cs), handle press and release, and show how focus and UI consumption affect gameplay. Link to [screen picking](../Manual/ScreenToRay.md), [service lifetimes](../Manual/Gameplay.md) and [input tests](../Manual/Testing.md#input) after movement works.

**Pass** — Holding the key moves both cubes at different speeds. Releasing it stops them. Disabling one component stops just its cube. Explain that [disabling a parent does not disable its children](../GLOSSARY.md#entities-and-components).

### 6. Build and run the game

*“How do I choose the first scene and send someone a playable build?”*

Show [Project Settings > Project Scenes > Add Scene](../WolfEngine.Editor/UI/ProjectSettingsWindow.cs), **Make Start** if needed, **Save**, then [File > Build](../WolfEngine.Editor/UI/MenuBar.cs). **Use a dedicated output folder.** The [builder replaces the selected directory](../WolfEngine.Editor/Build/GameBuilder.cs). Show the resulting files and what to distribute. Cover a missing start scene, missing camera and [assets referenced only by code](../Manual/Prefabs.md#builds). Adapt the [command-line guide](command-line-builds.md) as a follow-up.

**Pass** — With the editor closed, I launch the desktop build, see the same shot and repeat the two-cube input test.

## Next entries, in priority order

**First week** — Extend the same project into a pickup game. Each row is a proposed Manual entry. The links show what can be reused.

| Entry | Question the walkthrough should answer | Starting material |
| --- | --- | --- |
| Entities, components and systems | How do I create, find and destroy entities, keep a valid reference, change parents and choose between frame, physics and pre-render updates? | [World](../WolfEngine.ECS/World.cs), [views](../WolfEngine.ECS/View.cs), [callbacks](../WolfEngine.ECS/SystemInterfaces.cs), [inspector attributes](../WolfEngine.ECS/InspectorAttributes.cs) |
| Input and camera control | How do I combine keys, pointer motion and axes, capture and release the cursor, and follow the player? | [Input actions](../WolfEngine/Input/InputAction.cs), [cursor lock](../WolfEngine/Input/CursorLock.cs), [camera](../WolfEngine/Rendering/Camera.cs), [screen rays](../Manual/ScreenToRay.md) |
| Asset import and version control | How do I import a model, check scale and rig, move it safely, refresh imports and keep references intact on another machine? Include supported formats, `.meta`, generated files and built-in content. | [Model importer UI](../WolfEngine.Editor/UI/Windows/AssetEditors/ModelAssetEditor.cs), [asset IDs](../WolfEngine.Editor/Projects/PathDerivedIds.cs), [built-in assets](../WolfEngine/BuiltInContent/README.md) |
| Materials, textures and lighting | How do I assign a texture and material to a pickup, light it and diagnose a dark or washed-out scene? | [Material editor](../WolfEngine.Editor/UI/Windows/AssetEditors/MaterialAssetEditor.cs), [texture editor](../WolfEngine.Editor/UI/Windows/AssetEditors/TextureAssetEditor.cs), [exposure](auto-exposure.md), [render volumes](render-volumes.md) |
| Authoring prefabs | How do I save a pickup as a prefab, place two instances, change one and tell which changes propagate? Explain edit restrictions and nested saves. | [Save as Prefab](../WolfEngine.Editor/UI/Windows/EntitiesWindow.cs), [prefab handling](../WolfEngine.Editor/Scenes/EditorPrefabUtility.cs). Lead into the existing [runtime spawning guide](../Manual/Prefabs.md). |
| Physics and triggers | How do I add a floor, move a character, detect a pickup once and diagnose missed contacts? Show fixed steps and layer filters. | Adapt [physics](physics.md) and [system callbacks](../WolfEngine.ECS/SystemInterfaces.cs). |
| Gameplay UI | How do I show a score, add a restart button and keep clicks from also moving the player? | Introduce [UI surfaces](../WolfEngine.UI/UiContracts.cs) before adapting the [Razor and CSS guide](../WolfEngine.UI/README.md). |
| Reusable game data and serialization | What replaces a ScriptableObject? How do I author a pickup definition, reference it from two entities and verify it survives a save and build? | [IDataAsset](../WolfEngine/AssetPipeline/IDataAsset.cs), [creation](../WolfEngine.Editor/Projects/DataAssetCreator.cs), [data editor](../WolfEngine.Editor/UI/Windows/AssetEditors/DataAssetEditor.cs) |
| Scene changes, pause and persistence | How do I restart, keep a score between levels, reset it for a new game and handle a failed load? Distinguish session state from saving to disk. | Adapt [scene loading](runtime-scene-loading.md), [pause tags](../WolfEngine.ECS/WorldTag.cs) and [module lifetimes](../Manual/Gameplay.md#lifetimes). |
| Debugging and profiling | Why is my component missing, why did my system stop, and where did the frame time go? Walk through one failed reload, a breakpoint and one slow frame. | [Gameplay assembly host](../WolfEngine.Editor/Projects/GameplayAssemblyHost.cs), [Profiler](../WolfEngine.Editor/UI/Windows/ProfilerWindow.cs), [testing](../Manual/Testing.md) |

**After the first game** — Group specialist workflows by the task the reader wants to complete.

- **Move an NPC and start a conversation.** Adapt [navigation](navigation.md) into a bake-and-follow example. Add a Yarn walkthrough from [project import](../WolfEngine.Editor/Projects/YarnProjectCompiler.cs) to a [line and choice](../WolfEngine.Dialogue/DialogueRunner.cs) displayed in the HUD.
- **Build an outdoor level.** Give [terrain](terrain.md#editing), [foliage](foliage.md#authoring), [splines](splines.md#editing), [water](water.md) and [cell streaming](cell-streaming.md) separate task pages. Verify design notes against the editor before publishing.
- **Optimize a large scene.** Show [model LOD naming](../WolfEngine.Editor/Projects/ModelLodGroups.cs), [impostor baking](impostors.md#baking) and measuring the result. Keep implementation plans separate from user instructions.
- **Automate imports and builds.** Give tool authors a first example from [headless project access](command-line-builds.md#game-tools) to the [Editor API](../Documentation/api/tooling/index.md).

## What other manuals contribute

| Manual | Pattern worth using |
| --- | --- |
| [Unity — Create your first project](https://docs.unity3d.com/6000.0/Documentation/Manual/create-first-project.html) | Start with requirements, installation and the first project. WolfEngine needs the equivalent for a source checkout and the generated folder layout. |
| [Stride for Unity developers](https://doc.stride3d.net/latest/en/manual/stride-for-unity-developers/index.html) | Put editor screenshots, terminology, folders, transforms and asset workflows together. This is a useful model for the Unity lookup page. |
| [Unreal Engine for Unity developers](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-engine-for-unity-developers) | Follow the vocabulary map with side-by-side coding examples. Show the same moving object in Unity and WolfEngine so the split between data and behaviour is concrete. |
| [Godot — Your first 3D game](https://docs.godotengine.org/en/stable/getting_started/first_3d_game/index.html) | Reuse one project through movement, input, scoring and replay. Provide the finished C# project so readers can compare their work. |
| [Unreal Engine for new users](https://dev.epicgames.com/documentation/unreal-engine/unreal-engine-for-new-users) | Include [packaging](https://dev.epicgames.com/documentation/unreal-engine/packaging-your-project?lang=en-US) in the beginner path. The standalone launch catches the camera problem Play can hide. |

## How to verify the revised manual

Give a Unity developer a clean checkout and the documentation home page. Ask them to complete the six checks without opening engine source, copying an internal game or asking a maintainer. Record the first point they need help, the terms they search for and whether the standalone build matches Play. Repeat on each supported desktop platform.

This audit uses the local documentation, source and test definitions at `350e0568`, including working-tree Manual edits. It is a reading walkthrough. The hosted site, editor session and standalone build were not verified live.
