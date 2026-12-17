# API surface analyzer

`ApiSurface.cs` reports which public types and members of the engine's assemblies other assemblies actually reference. It reads compiled IL, so it also sees what source generators emit and what reflection-free code paths use. Use it to find public API nothing outside the engine needs, and engine internals that game code reaches into.

## Running it

Build everything the config names first, then:

```sh
dotnet run scripts/api-surface/ApiSurface.cs -- path/to/api-surface.json report.json
```

It prints a table of public types per assembly, grouped by the first consumer category that references each one. The optional JSON report lists every type and member with the assemblies that use it.

## Config

The config lives with the projects that consume the engine, not in this repository. Paths are relative to the config file.

```json
{
  "categoryOrder": ["gameplay", "game-tools", "engine", "gameplay-tests", "engine-tests"],
  "producers": [
    "WolfEngine/WolfEngine/bin/Debug/net10.0/WolfEngine.dll"
  ],
  "consumers": [
    { "path": "MyGame/Gameplay/bin/Debug/net10.0/MyGame.Gameplay.dll", "category": "gameplay" },
    { "path": "WolfEngine/WolfEngine.Editor/bin/Debug/net10.0/WolfEngine.Editor.dll", "category": "engine" }
  ]
}
```

- `producers` are the assemblies whose public surface is measured.
- `consumers` are the assemblies that reference them. A producer can also be a consumer of the others.
- `categoryOrder` decides how a type is classified: by the first category in the list that references it. A type no consumer references is reported as "own assembly only".

## Reading the results

- A type used only by `engine` consumers can become `internal`, with `InternalsVisibleTo` for those assemblies.
- A type used only by tests needs `InternalsVisibleTo` for the test assemblies. Moq also needs `DynamicProxyGenAssembly2` for internal interfaces it mocks.
- A type used by nothing outside its own assembly can become `internal` with no further changes.
- "Exposed by the public members" counts types that public members of top-category types use in their signatures. Making one of them internal means making those members internal too, or the compiler reports inconsistent accessibility.
- Each type's `exposedBy` in the JSON report lists every public type of the measured assemblies that names it, whoever uses that type: in a member signature (including generic arguments, arrays, pointers, `ref`/`in`/`out` and spans), as a base type or interface, or in a generic constraint. A type with an empty `exposedBy` that no consumer uses can become `internal` without touching anything else. Members of `internal` types do not count, because they never expose anything outside the assembly.

Usage only shows what consumers reference today. It is evidence for what the public API should be, not its definition.
