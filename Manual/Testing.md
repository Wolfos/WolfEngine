# Testing gameplay

Gameplay tests run a game's systems and services without the editor. `GameplayTestHost`, in the `WolfEngine.Testing`
assembly, runs them on the engine's own services and systems, stepped the way Play mode steps them, without a window or
renderer. A test creates a host, puts entities in its world, adds the systems under test, gives input, steps frames and
checks the result.

Reference the assembly from the game's test project, next to the gameplay project:

```xml
<ItemGroup>
  <ProjectReference Include="..\Gameplay\MyGame.Gameplay.csproj" />
  <ProjectReference Include="..\..\WolfEngine\WolfEngine.Testing\WolfEngine.Testing.csproj" />
</ItemGroup>
```

The examples use NUnit, but the host works with any test framework.

## A first test

```csharp
using System.Numerics;
using NUnit.Framework;
using WolfEngine.ECS;
using WolfEngine.Input;
using WolfEngine.Testing;

public sealed class JumpTests
{
    [Test]
    public void SpaceMakesTheHeroJump()
    {
        using var game = new GameplayTestHost();
        game.AddSystem(game.Create<HeroMovementSystem>());
        var hero = game.World.CreateEntity("Hero", Vector3.Zero, Quaternion.Identity, Vector3.One);
        game.World.AddComponent(hero, new Hero { JumpHeight = 1.0f });

        game.Input.Press(InputActionBinding.KeySpace);
        game.Run(0.2f);

        Assert.That(game.World.GetComponent<LocalTransform>(hero).LocalPosition.Y, Is.GreaterThan(0.5f));
    }
}
```

`Create<T>` constructs a system or service the way a gameplay module does with `ActivatorUtilities`: constructor
parameters come from the arguments you pass, then from the host's services, so `HeroMovementSystem(IInputSystem input,
IPhysicsQueries physics)` gets the engine's input and physics. `AddSystem` runs a system every frame after the engine's
own systems. Dispose the host at the end of the test: it unloads the world and shuts the physics down.

## Services

The host registers the engine's real implementations of the services gameplay takes: `IInputSystem`, `ILogService`,
`IPhysicsQueries`, `IPhysicsSensors`, `ICharacterControllerService`, `ITerrainQueries`, `IWaterQueries`,
`INavigationService`, `IPrefabService`, `IAnimationService`, `IVfxService`, `ICoroutineService`, `ISceneLoadService`,
`ICellStreamingService`, `IApplicationQuitService`, `ICursorLockService`, `IFrameProfiler` and `IGameplayUiHost`.
Resolve one with `GetService<T>`, or let `Create<T>` pass it to a constructor.

Services that need a renderer, a window, an audio device or project assets are not registered, such as
`IGraphicsSettings`, `IRenderFeatureRegistry` and `IAudioService`. Register your own implementation, a hand-written fake or
a mock where the code under test takes one.

Register the game's own services, and replace engine services, in the constructor's callback. Those registrations
come first when gameplay resolves a service, exactly as `IGameplayModule.ConfigureServices` does in Play mode:

```csharp
var scenes = new RecordingSceneLoads();
using var game = new GameplayTestHost(services =>
{
    services.AddSingleton<Inventory>();
    services.AddSingleton<ISceneLoadService>(scenes);
});
```

A replacement serves gameplay. The engine's own systems keep using the engine's service.

To run a whole gameplay module, pass it to the host. Its services are registered, its systems are created for the
world and `OnLoaded` runs before the constructor returns; `Update` and `PhysicsUpdate` run every frame, and
`OnUnloading` runs when the host is disposed. Registrations in the callback come after the module's, so a test can
replace one of the module's services too.

```csharp
using var game = new GameplayTestHost(new GameplayModule(), services => services.AddSingleton<IAudioService>(new SilentAudio()));
```

## Frames

`Step` runs one frame the way Play mode does: the input given since the last frame, as many fixed physics steps as the
frame time has accumulated, the module's and every system's update, and the pre-render phase, in which transforms
propagate to `WorldTransform`. `Run(seconds)` steps frames until that much time has passed. The default frame time and
`FixedDeltaTime` are both 1/60 s, so each default frame runs exactly one physics step.

While the world is paused with `World.Pause`, physics doesn't advance and only systems tagged to run while paused
update, as in Play mode. That makes menus that pause the game testable as they behave in the game.

Tests that need their own order call the phases one at a time: `StepPhysics` runs one fixed step, and `PreRender`
runs the pre-render phase.

```csharp
using var game = new GameplayTestHost();
var projectiles = new ProjectileSystem(game.GetService<IPhysicsQueries>());

for (var frame = 0; frame < 30; frame++)
{
    game.StepPhysics();
    projectiles.Update(GameplayTestHost.DefaultDeltaTime, game.World);
}
```

## Input

`game.Input` gives the game the input the platform would. Each call is delivered at once: the gameplay UI sees it
first, and gameplay gets what the UI doesn't consume, so callbacks registered with `IInputSystem` have run by the time
the call returns.

| Call | What it does |
| --- | --- |
| `SetButton(binding, pressed)` | Holds a key or mouse button down, or lets go |
| `Press(binding)` | Presses and releases within one frame |
| `SetAxis1D`, `SetAxis2D` | Sets a trigger, a stick, the scroll wheel or mouse motion |
| `MoveMouse(position)` | Moves the mouse, in pixels from the top left of the viewport |
| `Click(position, button)` | Moves the mouse and clicks there |
| `TypeText(text)` | Types text into the focused UI text field |
| `SetFocused(focused)` | Gives the window focus or takes it away |

`game.ViewportSize` is the window size in pixels, 1280 by 720 unless changed. Mouse positions are pixels in it, the
gameplay UI lays screen surfaces out to it, and cameras render at it, so a test that projects world points to the
screen sets it to the size it projects for.

## The gameplay UI

`IGameplayUiHost` is the engine's real UI host, so a test can render the game's Razor components and click on them. A
click that lands on a UI element doesn't reach gameplay, as in the game. `game.Ui` reports what was rendered:
`GetStatistics(surface)` for one surface, and `Statistics` for all of them together.

```csharp
using var game = new GameplayTestHost();
using var surface = game.GetService<IGameplayUiHost>().Create<ShopPanel>(
    new UiSurfaceOptions(),
    "ShopPanel.css",
    new Dictionary<string, object?> { ["View"] = view });

Assert.That(game.Ui.GetStatistics(surface).NodeCount, Is.GreaterThan(0));
```

## Logs, console commands, scenes and quitting

- `game.Log` holds what was logged through `ILogService`: `Infos`, `Warnings` and `Errors`, in order.
- `RunConsoleCommand("time 7.5")` runs a console command against the world, as typed into the console. Commands
  registered with `AddConsoleCommand` in the callback or the module are available.
- When gameplay loads a scene with `ISceneLoadService`, the next `Step` replaces `game.World` with a new, empty world
  whose `SceneId` is the requested scene, runs the module's unload and load, and completes the request. The host has
  no scene content, so add what the scene would hold after that step.
- `RegisterSceneTarget(entity, sceneId)` registers an entity with a `SceneEntityTarget` as loading its scene would, so a
  `SceneEntityRef` to it resolves.
- `QuitRequested` tells whether gameplay asked to quit through `IApplicationQuitService`.

## Assets

The host has no asset database. Code that resolves an `AssetRef<T>` through `AssetDatabase` finds what the registry
installed with `AssetDatabase.SetInstanceRegistry` returns; install an `IAssetInstanceRegistry` that serves the test's
assets, and clear it in the test's tear-down.

## Running tests

The engine keeps some state in statics, such as the physics library, the asset instance registry and the screen size,
so run tests that use a host one at a time, as NUnit does unless tests are marked `[Parallelizable]`.
