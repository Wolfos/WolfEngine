# Public API baselines

The public API of the engine is guarded by `Microsoft.CodeAnalysis.PublicApiAnalyzers`, which `Directory.Build.props` adds to the Gameplay API and Editor API projects. Each of them lists its public API in `PublicAPI.Shipped.txt` (as of the last release) and `PublicAPI.Unshipped.txt` (changes since). Adding public API without listing it fails the build with RS0016, and removing listed API fails it with RS0017. Apply the RS0016 code fix in the IDE, or list a whole project's new API at once:

```sh
dotnet format analyzers WolfEngine/WolfEngine.csproj --diagnostics RS0016 --severity info
```

RS0017 has no bulk fix. Delete the entry if it is in `PublicAPI.Unshipped.txt`; if it is in `PublicAPI.Shipped.txt`, add it to `PublicAPI.Unshipped.txt` prefixed with `*REMOVED*`, and give the change an entry in the migration guide.

The code fix writes to `PublicAPI.Unshipped.txt`. A release moves those entries into `PublicAPI.Shipped.txt`; see `docs/release-checklist.md`.
