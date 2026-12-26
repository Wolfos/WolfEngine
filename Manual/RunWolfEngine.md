# 1. Run WolfEngine for the first time

[Previous · Getting started](GettingStarted.md)

## Prepare your computer

WolfEngine ships as source. You build the editor once from the engine folder. You can use that editor for multiple games.

- On Windows, use a machine with Direct3D 12 graphics. On macOS, use a Metal-capable Mac with Xcode and its Metal toolchain. Run `xcrun -f metal` in Terminal to check for the compiler. If it's missing from a recent Xcode installation, run `xcodebuild -downloadComponent MetalToolchain`.
- Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Run `dotnet --list-sdks` in a new terminal and look for a version beginning with `10.`. The SDK includes the compiler you need to build the editor and your game.
- Have a C# editor ready. Rider and Visual Studio can open the solution you'll create in chapter 2.

## Build and launch

Create a folder called `Work`. Put your copy of the engine source in `Work/WolfEngine`. If you have repository access and Git, you can get it by running this command from `Work`.

```sh
git clone https://github.com/Wolfos/WolfEngine.git WolfEngine
```

Open a terminal in `Work/WolfEngine`, the folder containing `WolfEngine.sln`. Run these commands on either platform.

```sh
dotnet build WolfEngine.Editor/WolfEngine.Editor.csproj
dotnet run --project WolfEngine.Editor/WolfEngine.Editor.csproj --no-build
```

The first command restores packages and compiles the editor. Wait for it to succeed before running the second. The first launch can take a while as the engine prepares shaders and built-in content. Leave the terminal open while you work.

The editor opens the project you had open last. To open a specific one, for example from a script or another application, run the built editor with `--project`. Add `--content-root` to load the engine's shaders and built-in content from another WolfEngine folder.

```sh
WolfEngine.Editor.exe --project "C:\Projects\My_Game" --content-root "C:\WolfEngine\0.2.0\WolfEngine"
```

Use `--create-project` in place of `--project` to create and open a project. The final folder name becomes the project name. The editor creates missing parent folders and accepts an empty destination. An invalid name, a file, a non-empty folder or combining both options produces an error and a nonzero exit code.

```sh
WolfEngine.Editor --content-root "/Editors/1.0.0/WolfEngine" --create-project "/Projects/MyGame"
```

![The File menu in WolfEngine with New Project and Open Project at the top.](images/getting-started/file.png)

Open **File** at the top left. If you see **New Project…**, you're ready. The scene behind the menu can vary depending on what the editor opened last.

If the terminal can't find the project, check that `WolfEngine.Editor` and `WolfEngine.sln` are both in the current folder. If launch fails, read the first error in the terminal. Check the SDK version for build errors and the graphics driver or Metal compiler for renderer errors.

**Next** · [Create the Catch project](FirstProject.md)
