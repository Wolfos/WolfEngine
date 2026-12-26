# 2. Create a project

[Previous · Run WolfEngine](RunWolfEngine.md)

Give the game its own folder beside the engine. The editor can open a game from any folder, but the generated solution looks for the engine there when you open it in an IDE.

## Choose the parent folder

1. Choose **File > New Project…**.
2. Enter **Catch** for **Project Name**. The C# examples use this exact spelling.
3. Choose **Browse** and select **Work**, the folder that contains the WolfEngine checkout. For example, if the solution is at `C:\Work\WolfEngine\WolfEngine.sln`, select `C:\Work`.
4. Choose **Create**. The editor creates the Catch folder itself. It needs a name that isn't already in use.

![New Project dialog with Project Name, Parent Folder, Browse and Create.](images/getting-started/project.png)

![Opening project while the editor loads the gameplay assembly.](images/getting-started/first.png)

Wait for **Opening project** to finish. A gameplay assembly is the compiled C# code for your game. WolfEngine creates a small starting project so you can add code later.

## Check the files

Open `Work` in Explorer or Finder. Your two solutions should sit at the same depth.

```text
Work/
  WolfEngine/
    WolfEngine.sln
  Catch/
    Catch.sln
    WolfEngineProject.json
    Assets/
    Gameplay/
      Catch.Gameplay.csproj
      GameplayBootstrap.cs
    Library/
```

Open **Catch.sln** in your IDE. In the solution, look for **Catch.Gameplay** and open **GameplayBootstrap.cs**. Leave it unchanged for now. You'll return to its `CreateSystems` method in chapter 5.

If your IDE can't resolve WolfEngine, check the folder names above. From `Catch/Gameplay`, the generated project looks for the engine in `../../WolfEngine`. An extra folder around a downloaded checkout breaks this path. To keep the engine elsewhere, set the `WolfEngineRoot` environment variable to the folder containing `WolfEngine.sln`. The solution file still lists the engine's own projects by relative path, so those show as missing.

## Reopen or share the project

In WolfEngine, use **File > Open Project…** and select the **Catch** folder containing `WolfEngineProject.json`. The IDE opens the solution file. The editor opens the folder.

Keep the solution, project manifest, source files, assets and their `.meta` files together in version control. The metadata keeps references intact. Include `WolfEngineBuild.json` once you create it in chapter 6. You can leave out `Library`, `bin` and `obj`. WolfEngine rebuilds the asset database when the Library is missing.

If you're using the [finished project](samples/Catch.zip), extract the archive into `Work` so it creates `Work/Catch`. Open it, then find **Scenes > Arena** in the **Assets** workspace and open the Arena scene. Press Play to try it. To follow the lessons from scratch, use a separate empty project.

**Next** · [Explore the editor and make the paddle](EditorTour.md)
