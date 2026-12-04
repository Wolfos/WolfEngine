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

| Event | Systems | Services |
| --- | --- | --- |
| Scene load (`ISceneLoadService`) | Recreated | Kept |
| Play mode stops | Removed | Disposed |
| Gameplay assembly reloads in the editor | Removed | Disposed, then registered again from the new assembly |
| Standalone game stops | Removed | Disposed |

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
