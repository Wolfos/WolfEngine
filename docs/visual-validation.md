# Visual validation

The editor can run a scene unattended and write a PNG of the Play-mode camera output. This is intended for automated visual review. The capture itself keeps no baselines; the render tests compare captures of fixed scenes with reference images, see `render-tests.md`.

From a development checkout, run the editor project with the target project supplied explicitly:

```sh
dotnet run --project WolfEngine.Editor/WolfEngine.Editor.csproj -- \
  --project /path/to/WolfEngineGame \
  --scene Assets/Scenes/Example/Example.scene.json \
  --frames 10 \
  --capture Artifacts/visual/example-after.png \
  --quit
```

`--project` defaults to the current directory. `--scene`, `--frames`, and `--capture` are required. `--width` and `--height` default to 1280 and 720. The command exits with a non-zero status when arguments, project loading, Play-mode startup, rendering, or PNG writing fail.

For visual work, capture a `before.png` before making a change and an `after.png` after it. Keep both under an ignored artifact directory such as `Artifacts/visual/<task>/`; inspect them before reporting the task complete.

The editor opens a native window and needs the normal operating-system display permissions for the environment. Frame capture is supported by the Metal and Direct3D12 renderers.

## One-shot Edit-mode capture

When the automation server is idle, call `capture_scene` once with arguments like these.

```json
{
  "projectPath": "/path/to/WolfEngineGame",
  "scenePath": "Assets/Scenes/Example/Example.scene.json",
  "outputPath": "Artifacts/visual/example/overview.png",
  "camera": {
    "x": 0, "y": 155, "z": 0,
    "targetX": 500, "targetY": 60, "targetZ": 650,
    "fov": 45
  },
  "settleFrameCount": 24
}
```

The tool starts the editor, loads the scene, sets the optional camera in memory, waits for completed scene frames (24 by default), writes a scene-only PNG and shuts down the editor. Relative scene and output paths resolve against the project. The result includes the absolute output path, pixel dimensions and frame sequence numbers.

Omit `camera` to keep the initial editor view. The camera accepts optional `fov` (vertical degrees), `nearPlane` and `farPlane`. Optional top-level `width` and `height` set the initial window size together. The viewport determines the actual PNG dimensions.

An existing editor session is left untouched and the call fails. For multiple views in a persistent session use `set_editor_camera`, `wait_for_render_frames` and `capture_frame` instead.

## Validating the editor UI

`capture_frame` reads back the scene color target, so the returned PNG contains the rendered scene and nothing else: no panels, dock tabs, or menus. Editor-UI work needs the other two automation tools.

`capture_editor_window(output_path)` reads back the final presented target instead, after the editor UI has been drawn over the scene. Use it whenever the thing under test is the interface rather than the image the renderer produced.

The editor UI is drawn after the render graph, in a submission of its own, so a frame can present the UI without drawing the scene. That happens when the viewport frame limit is on: `set_viewport_frame_limit(fps)` sets it in memory, and `wait_for_render_frames` then reports a scene-frame sequence that advances more slowly than the presented-frame sequence. `wait_for_render_frames` counts scene frames, so a wait still means the scene was redrawn. On a frame that draws no scene, `capture_frame` returns the image the viewport is showing.

`get_editor_ui_state()` reports the same frame as structured data: every registered panel with its open state, dock node, whether it is that node's selected tab, whether it is focused or hovered, and its position and size in ImGui points. Dock nodes are also grouped, so an assertion like "Components is still the selected tab of the right-hand node" needs no screenshot at all. The values are recorded while the panels draw, so wait for render frames after a change before reading them.

A workspace or docking regression is checked by reading the state, changing something, and reading it again:

```text
set_workspace_window_open("components", true) -> wait_for_render_frames(5) -> get_editor_ui_state()
activate_workspace(<other>) -> wait_for_render_frames(10)
activate_workspace(<first>) -> wait_for_render_frames(15) -> get_editor_ui_state()
```

The selected window id per dock node should be identical in both snapshots. Capture the window as well when the report is for a person to look at.
