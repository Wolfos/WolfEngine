# WolfEngine

WolfEngine is a modern, 3D game engine built around a simple philosophy: the obvious way should be the right way. It prioritizes intuitive workflows, predictable behavior, and powerful tools that stay out of the developer's way.

The engine features a fully integrated editor, runtime, and renderer, with an architecture designed to scale from small games to large, seamless worlds. WolfEngine is under active development.

## Features

- Familiar editor workflows - Build worlds with an intuitive scene editor, featuring terrain painting, prefab and material editing, asset management, and integrated profiling tools.
- Build your games in C# - WolfEngine is built on top of the modern dotnet ecosystem. Use familiar tooling such as Visual Studio or Jetbrains Rider and benefit from the convenience of managed code.
- Modern, high-fidelity rendering - Bring worlds to life with dynamic global illumination, realistic lighting and shadows, volumetric effects, and modern post-processing.
- Designed for large, detailed worlds - GPU-driven rendering and an ECS-based architecture provide a foundation for complex scenes and expansive environments.
- Physics and gameplay out of the box - Create interactive worlds with integrated physics, vehicles, input handling, and a flexible gameplay foundation.
- Cross-platform from the start - Native Direct3D 12 and Metal rendering backends for Windows and macOS.

## Platform support
| Platform   | Status |
|--------|---------|
| Windows | Actively supported |
| MacOS | Actively supported |
| iOS   | A successful proof-of-concept port was made |

## Current status
WolfEngine is **NOT** production-ready for third parties. It is currently being used to create games internally. Documentation is scarce and major features are still missing. The current plan is to start testing with third party developers in the second half of 2027.

## The vision
WolfEngine aims to fill the gap between Unity and Unreal: a game engine built specifically for PC and current-generation console development. It aims to extract maximum performance from modern hardware, rather than being developed for the constraints posed by low-end mobile devices or web browsers.

WolfEngine is designed for small to medium-sized teams that value sensible defaults and systems that scale. Instead of choosing between multiple input systems, render pipelines, UI frameworks, or foliage solutions, WolfEngine provides one integrated approach for each.
The goal is to spend less time assembling the engine and less time worrying about whether its core systems will hold up as the project grows.

When a built-in system does not fit your game, there's no need to replace the entire stack or work around a closed implementation. Simply change the code.

As part of this vision, WolfEngine is distributed as source code only. An engine should be modified to fit the game, not the other way around.

## AI disclosure
Like the leading game engines, WolfEngine uses generative AI to speed up development. It is not vibe coded. Much of the earliest code was written by hand, including the ECS, the dual threaded architecture, and the render graph. It is expected that contributors have a solid understanding of the area they're contributing in.

## Technology
- C# and .NET
- Slang for GPU shaders
- Direct3D 12 and Metal backends
- Silk.NET, ImGui, and Jolt Physics

## Manual

- [Getting started — build Catch in six chapters](Manual/GettingStarted.md)
- [Gameplay modules and services](Manual/Gameplay.md)
- [Screen points and world rays](Manual/ScreenToRay.md)
- [Animation](Manual/Animation.md)
  - [Animation clip editor](Manual/AnimationClipEditor.md)
  - [Animation graphs](Manual/AnimationGraphs.md)
  - [Retargeting](Manual/Retargeting.md)
  - [Root motion](Manual/RootMotion.md)
- [Audio](Manual/Audio.md)
- [Graphics settings: fullscreen, resolution and vsync](Manual/GraphicsSettings.md)
- [Spawning prefabs at runtime](Manual/Prefabs.md)
- [Visual effects](Manual/Vfx.md)
