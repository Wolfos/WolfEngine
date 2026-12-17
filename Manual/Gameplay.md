# Gameplay modules and services

A game's gameplay assembly has one `IGameplayModule`, returned by a public static `CreateModule` method. The host
binds it to every runtime world it loads: Play mode in the editor, or the standalone game.

## Lifecycle

A play session starts when the editor enters Play mode, or when the standalone game starts. It calls the module in
this order:

1. `ConfigureServices(IServiceCollection)`, once per play session.
2. For each scene: `CreateSystems(IServiceProvider)`, then `OnLoaded(world)`. Then `Update` and `PhysicsUpdate` every
   frame and fixed step, and `OnUnloading(world)` when the next scene replaces it or the session ends.

Systems are recreated for every scene. Services are not: they live for the whole play session.

## Registering services

Register the game's own singletons in `ConfigureServices`. Systems take them, and engine services, as constructor
parameters when you create them with `ActivatorUtilities`:

```csharp
public sealed class GameplayModule : IGameplayModule
{
	public void ConfigureServices(IServiceCollection services)
	{
		services.AddSingleton<Inventory>();
		services.AddSingleton<QuestLog>();
	}

	public IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider)
	{
		// LootSystem(Inventory inventory, QuestLog quests, ILogService log)
		yield return ActivatorUtilities.CreateInstance<LootSystem>(serviceProvider);
	}

	// OnLoaded, OnUnloading, Update and PhysicsUpdate as before.
}
```

The provider passed to `CreateSystems` resolves the module's services first and the engine's second. A gameplay
service can also take engine services in its constructor. If the module registers an engine service type, its
registration wins.

`ConfigureServices` has a default implementation, so a module that registers nothing needs no changes.

Register singletons and transients only. Gameplay has no scopes, so scoped registrations are refused. Open generic
registrations are refused too; register each closed type.

## Lifetimes

| Event | Systems | Services | Coroutines |
| --- | --- | --- | --- |
| Scene load (`ISceneLoadService`) | Recreated | Kept | Cancelled |
| Play mode stops | Removed | Disposed | Cancelled |
| Gameplay assembly reloads in the editor | Removed | Disposed, then registered again from the new assembly | Cancelled |
| Standalone game stops | Removed | Disposed | Cancelled |

Services are disposed after the gameplay systems are detached, newest first. The host disposes only the services it
constructed; an instance passed to `AddSingleton(instance)` stays the module's to dispose.

Because services outlive scenes, don't keep a `World` or an `Entity` in them. Entities belong to one world and are
invalid once it unloads. Store the game state itself, such as item IDs and quest progress, and let each scene's
systems find their entities in `OnLoaded` or their first update.

## New game and loading a save

The engine doesn't know when the player starts a new game or loads a save; the game's own menu decides that. So the
reset lives in gameplay. A pattern that scales:

1. Each service that holds per-playthrough state implements an interface of the game's own, such as
   `IGameSessionState` with `Reset()`, `Save(SaveWriter)` and `Load(SaveReader)`.
2. Register it under both types, so the session can find all of them:

   ```csharp
   services.AddSingleton<Inventory>();
   services.AddSingleton<IGameSessionState>(provider => provider.GetRequiredService<Inventory>());
   ```

3. One service, such as `GameSession`, takes `IEnumerable<IGameSessionState>`. Its `StartNewGame()` resets each one and
   then loads the first scene through `ISceneLoadService`; `LoadSave(...)` reads each one from the save and then loads
   the saved scene.

The services are the same instances before and after, so systems that already hold them see the new state.

## Coroutines

A coroutine is an `async` method that runs on the main thread, alongside a world's systems. Use one for a flow that
plays out over several frames: a cutscene, a door that opens after a delay, a fade, a "wait until the player is in
range, then spawn the ambush". Start it on a world, or through `ICoroutineService` from code that has services rather
than a world:

```csharp
world.StartCoroutine("Open gate", async coroutine =>
{
	await coroutine.Delay(2.0f);
	OpenGate(coroutine.World);
	await coroutine.Until(() => GateIsOpen(coroutine.World));
	PlayFanfare();
});
```

The body runs at once, up to its first `await`. The rest runs right after the world's `IUpdate` systems, in the frame
its wait completes. The `Coroutine` passed to the body gives the waits:

| Wait | Resumes |
| --- | --- |
| `NextFrame()` | After the next frame's systems, paused or not |
| `Delay(seconds)` | After that much game time. Game time stops while any `PauseReason` is held |
| `DelayRealtime(seconds)` | After that much real time, which keeps running while the game is paused |
| `Until(condition)` | Once the condition returns true. It is checked now, then every frame |
| `NextPhysicsUpdate()` | After the world's next fixed physics step. Physics doesn't step while paused |

These waits allocate nothing once the scheduler has warmed up; starting a coroutine allocates its task. A lambda passed
to `Until` allocates when it captures locals, so create it once outside a loop.

A coroutine can also await an ordinary `Task`. Its continuation comes back to the main thread at the world's next
update. Pass `coroutine.CancellationToken` to that work, so it ends with the coroutine.

### Lifetime

A coroutine is cancelled:

- when its world is replaced by a scene load or unloads, before `OnUnloading` is called;
- when Play mode stops and when the gameplay assembly reloads in the editor;
- for one started with an owner, `world.StartCoroutine(entity, "Patrol", ...)`, when that entity is destroyed;
- when you call `Cancel()` on the `CoroutineHandle` that starting it returned.

Cancelling makes the await the coroutine is suspended at throw `OperationCanceledException`, so its `finally` blocks run
before the world goes away. An await in a `finally` block after that throws at once, so cleanup can't wait.

Coroutines advance only while gameplay runs: not in the editor's Edit mode, and not while Play mode is paused in the
editor. `NextFrame` and `Until` keep running while the game itself is paused by a `PauseReason`, which is what a pause
menu's fade needs; use `Delay` for a wait that should hold with the game.

### Exceptions

An exception a coroutine doesn't catch ends it and is reported with its name: in the editor, to the Log as
"Gameplay exception in coroutine 'Open gate'". The other coroutines carry on. Cancellation isn't reported.

### Diagnostics

**Window > Coroutines** lists the Play-mode world's running coroutines: name, owner entity, what each is waiting on
with the time left, and how long it has run. A coroutine shown waiting on "other awaitable" is awaiting a `Task`.

### Coroutines or systems

Use coroutines for flows and presentation: sequences with a beginning and an end, and effects that run for a few
seconds. Don't use them for long-running entity behaviour, such as an AI loop or movement that runs for every enemy for
as long as it lives. That belongs in a system over components: a system processes every entity in one pass, and its
state lives in components, which the inspector shows and scenes save, rather than in a suspended method that a scene
load cancels. A coroutine per entity that loops forever is a system written the slow way.
