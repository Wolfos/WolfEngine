# 6. Build and play

[Previous · Write the gameplay](FirstGameplay.md)

Make a desktop build of Catch that you can run without opening WolfEngine. Stop Play and save **Arena**. The editor knows which scene you're editing. The standalone game needs you to pick a starting scene.

## Set the starting scene

1. Choose **Window > Project Settings**.

![The Window menu lists Project Settings below Preferences.](images/getting-started/window.png)

2. Under **Project Scenes**, open **Add Scene** and select **Arena**. If the list is empty, check that you saved the scene under the project's Assets folder. Use **File > Refresh Asset Database** if you moved files outside the editor.

![The Add Scene dropdown offers Arena.](images/getting-started/add.png)

3. Look for **Start: Arena**. The first scene in the list starts the game. If another scene comes first, choose **Make Start** beside Arena.
4. Keep **Release** and **Self-contained** selected. A self-contained build includes the .NET runtime. Leave the executable name empty to use the project name, **Catch**.
5. For this test, clear **Fullscreen** and use **1280 × 720**. You can change these later in [Graphics settings](GraphicsSettings.md).

![Arena as the starting scene, Release selected and the window size set to 1280 by 720.](images/getting-started/settings.png)

6. Scroll to the bottom and click **Save**. This writes `WolfEngineBuild.json` in the Catch folder. Saving the scene and saving Project Settings are separate actions.

![Save and Reload at the bottom of Project Settings, below the startup options.](images/getting-started/save.png)

## Build the game

> [!WARNING]
> The build replaces the contents of the folder you choose. Create a dedicated empty folder such as `Work/Builds/Catch`. Never choose your project, the engine checkout or a folder containing other work.

Choose **File > Build…** and select your empty output folder. Wait for the completion message. The first build may take several minutes while WolfEngine compiles the gameplay and shaders, packages the assets used by Arena and publishes the desktop runtime.

Open the output folder. On Windows, launch **Catch.exe**. On macOS, run the **Catch** executable from the output folder with `./Catch`. Keep the **Content** directory and supporting libraries beside the executable. To share the build with someone on the same platform, package the entire output folder.

## Check the result

- The game opens directly into Arena after the splash screen. You should see the board, paddle and ball without the editor panels.
- Move right with **D**. Catch the first ball and move left with **A**. Let the next one fall past you to check that the speed resets.
- Close and reopen the game. The paddle should be centered again.

If the game reports no active camera, return to [the scene setup](FirstScene.md), enable the camera and save Arena before rebuilding. If you see an older version of the game, confirm the start scene and output folder, then rebuild. **Build and reload gameplay** updates the editor session. **File > Build…** updates the standalone game.

## Try a change

Make the paddle narrower. Change its X scale from 2 to 1.5, then change the horizontal catch test in `CatchSystem.cs` from `<= 1` to `<= 0.75f` so it uses half the new width. Reload gameplay, save Arena and compare the difficulty in Play and in a new build.

To extend Catch, try [playing a sound](Audio.md) on each catch or [writing a gameplay test](Testing.md) for the controls. You can also [download the original project](samples/Catch.zip) or [return to the chapter list](GettingStarted.md).
