# Building a game from the command line

The editor builds a project into a runnable game without opening its window:

```sh
dotnet run --project WolfEngine.Editor/WolfEngine.Editor.csproj -- --build <projectPath> <outputPath> [--target <rid>] [--debug]
```

or, with the editor already built, `dotnet WolfEngine.Editor.dll --build ...`. The build is the one File > Build... runs in the
editor, so the output is the same.

- `<projectPath>` is the project folder, which holds `WolfEngineProject.json` and the `Assets` folder.
- `<outputPath>` is the folder the game is written to. The build replaces what is there.
- `--target <rid>` builds for another runtime identifier than the machine's own. Besides the host's, a Mac can build
  `ios-arm64`: the cooked content an iOS app bundles, without a desktop executable.
- `--debug` builds the gameplay assembly and the runtime in Debug with symbols, instead of the configuration the project's
  build settings choose.

## What it does

1. Opens the project with `HeadlessEditor`, the editor's asset pipeline without its window, renderer or GPU. Opening
   refreshes the project's `Library` the way the editor does when it opens a project: old source formats are upgraded,
   changed sources are imported, and the engine's built-in content is mounted. A gameplay type needed during the import
   is resolved by building and loading the gameplay project, as the editor does.
2. Builds the game with `GameBuilder`, as File > Build... does: it compiles the gameplay project in the build's
   configuration, cooks the content the project's scenes reach into packs, compiles the engine's shaders, and for a
   desktop target publishes the runtime executable, named after the project, beside them.

## Exit codes

| Code | Meaning |
|------|---------|
| 0 | The game was built. |
| 1 | The project could not be opened or built. The reason is written to standard error. |
| 2 | The arguments are not a valid build command. The usage is written to standard error. |

## Requirements

- The project's build settings, `WolfEngineBuild.json` in the project folder, list at least one scene. The editor's
  Project Settings write it.
- The editor is built from an engine checkout. The build publishes the runtime, compiles the shaders and builds the
  gameplay against that checkout, whatever the working directory. A gameplay project gets its path as the MSBuild
  property `WolfEngineRoot`.
- The editor does not have the project open. Both write the project's `Library`.

## Textures

Texture compression runs on the GPU, which the command line does not use. Textures the editor imported earlier are
reused as they are. A texture that compresses to a block format and was never imported, or changed since, is not
imported: before building, the build reports on standard error how many sources it deferred, naming the first, and it
fails if the game uses one. Open the project in the editor once to import them, then build again. On a build machine,
that means keeping the project's `Library` from a run of the editor.

## Game tools

Tools that import or author assets in code open the project the same way, through `WolfEngine.Editor.HeadlessEditor`;
its documentation comments describe the services it provides.
