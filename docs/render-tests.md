# Render tests

Status: built. One scene so far.

The render tests render each scene of the `RenderTests/Project` project through the editor's capture automation (see `visual-validation.md`) and compare the frame with a reference image in `RenderTests/References`. They catch a renderer that crashes, a shader that no longer compiles for the device, and a change that alters the picture.

## WARP

The references are rendered on WARP, the software Direct3D 12 adapter, so the tests run on CI machines that have no GPU. `WOLF_D3D_ADAPTER=warp` makes the D3D12 renderer use it (`GraphicsConfig.UseWarpAdapter`).

The engine requires feature level 12_2. The WARP that ships with Windows stops at 12_1, because it has only tier 1 variable rate shading; WARP from the `Microsoft.Direct3D.WARP` NuGet package reaches 12_2. Direct3D 12 loads that package's `d3d10warp.dll` when it sits next to the executable. Without it, `WOLF_D3D_ADAPTER=warp` stops with an error that says so.

On a GitHub Windows runner, WARP 1.0.23 renders the 640 by 360 primitives scene in about 0.75 s a frame, and two runs give identical pixels. The WARP that ships with Windows does not: two runs on it differed in about 1% of the pixels.

## Running them

`RenderRegressionTests` in `WolfEngine.Editor.Tests` runs only with `WOLF_RENDER_TESTS=1`, and only on Windows; otherwise it is skipped. It starts the editor built in the tests' configuration, `WolfEngine.Editor/bin/<configuration>/net10.0/WolfEngine.Editor.exe`, or the one `WOLF_RENDER_TEST_EDITOR` names.

The `render-tests` job of the .NET workflow builds `WolfEngine.Editor.Tests`, puts the pinned WARP's `d3d10warp.dll` beside the editor, and runs the tests in the `Render` category. The captures, diffs and editor logs are uploaded as the `render-tests` artifact.

To run them locally, put the same `d3d10warp.dll` (WARP 1.0.23, `build/native/bin/x64` in the package) next to the editor, then:

```sh
WOLF_RENDER_TESTS=1 dotnet test WolfEngine.Editor.Tests --filter Category=Render
```

Without that DLL, `WOLF_D3D_ADAPTER=hardware` renders on the GPU instead. A GPU does not match WARP exactly: on an RTX 3060 about 0.03% of the pixels of the primitives scene differ by more than the tolerance, which passes, but a GPU run proves less than a WARP run.

Each scene's output goes to its own folder under `WOLF_RENDER_TEST_OUTPUT`, or under the test work directory:

- `actual.png`, the capture;
- `diff.png`, the reference darkened, with every pixel that differs by more than the tolerance in red;
- `editor.log`, the editor's output.

## Comparison

A pixel differs when one of its colour channels is more than 8/255 away from the reference. A scene fails when more than 0.1% of its pixels differ. WARP renders the same pixels every run, so the tolerance only leaves room for another WARP build or CPU; a missing object or a lighting change goes far past it.

## Changing a reference

When a change to the picture is intended, take the new `actual.png` from the `render-tests` artifact and copy it over the scene's reference. With the pinned WARP installed locally, `WOLF_UPDATE_RENDER_REFERENCES=1` writes the references instead of comparing. Look at the image before committing it.

Updating `WARP_VERSION` in the workflow may change pixels; update the references in the same commit.

## Adding a scene

1. Make the scene in `RenderTests/Project` with the editor. Keep it small: WARP is slow, and every scene adds its frames to the job.
2. Add its name to the `TestCase` list of `SceneMatchesItsReference`.
3. Get its reference as above, and commit the scene, its `.meta` files and the reference together. `.gitignore` excludes `*.meta` except under `RenderTests/Project/Assets`.

The project's gameplay assembly reaches the engine by relative paths inside the repository, so the project works where it is checked out.

## Not yet

- More scenes: ray traced reflections and DDGI, impostors and foliage, water, transparency. The primitives scene uses the default render configuration.
- Metal. GitHub's macOS runners have no usable GPU, so Metal is covered only by its shader compilation tests.
