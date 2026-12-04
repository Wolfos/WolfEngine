# Runtime scene loading

Gameplay systems can resolve `ISceneLoadService` from the service provider passed to
`IGameplayModule.CreateSystems`. Store a target scene in an `AssetRef<SceneAsset>` field;
the editor's asset picker accepts scene assets for this type.

```csharp
Task pendingLoad = scenes.LoadAsync(world, targetScene);
```

The host consumes requests between frames. Do not synchronously wait on the task from
`Update`, `PhysicsUpdate`, or a lifecycle callback. The task completes after the new
world and gameplay module are bound; rendering completes on later frames. A missing
or invalid scene faults the task and keeps the current scene running. Requests queued
by a world that is no longer active are canceled.

The standalone runtime loads cooked scenes from its mounted packs. Include scene IDs
in `WolfEngineBuild.json` or reference them through serialized asset fields so the
build includes their dependency closure. `IRuntimeSceneLoader.Load` only constructs a
world; `GameplayWorldSession` owns registration, view rebinding, and teardown.

Replacement calls `OnUnloading` for the outgoing world, stops audio playback, and
notifies world-removal listeners before detaching gameplay systems. Physics and
animation state are cleared, private skinning geometry and the old RT scene are
retired through the GPU submission fences, and the render view drops scene history.
Immutable asset caches remain shared across scene loads. Gameplay systems are
recreated through `CreateSystems` and `OnLoaded` receives the new world. Services the
module registered in `ConfigureServices` are kept across the replacement; see
`Manual/Gameplay.md`. Cleanup
continues if a removal listener throws; the standalone runtime treats lifecycle
failures as fatal rather than continuing with partially torn-down state.

Editor Play mode uses the same request service and loads an isolated runtime copy
of the requested scene. It preserves the authoring scene and current playing or
paused state. Stopping Play returns to the original authoring scene. The automation
host's `load_play_scene` tool exercises this path; `load_scene` loads an authoring
scene through the editor UI path.

## Cross-scene entity references

An entity in one scene can refer to an entity in another scene, such as a dungeon door that leads to an exit point
in the overworld, a fast-travel destination, or an AI marker an NPC's schedule points to. No persistent scene has to
hold those targets.

**Mark the target.** Add a `SceneEntityTarget` component to the entity other scenes may refer to. Its `Id` is the
entity's own persistent scene GUID: the cooker writes it, Play mode fills it in, and the inspector shows it read-only.
A duplicated entity or a placed prefab gets its own id, so two targets can't collide. Entities spawned at runtime have
no scene GUID and can't be targets; games identify those their own way.

**Refer to it.** Give the referring component a `SceneEntityRef` field. It holds the target's scene and GUID. The
inspector's picker lists the marked entities of every scene in the project, read from the saved scene files (and the
open scene from memory) without loading those scenes.

```csharp
public struct DungeonDoor : IEntityComponent
{
	public SceneEntityRef Exit;
}
```

**Resolve it.** `reference.TryResolve(world, out var entity)` succeeds while the target's scene and cell are loaded in
that world, and returns false otherwise. Each world keeps an index of its loaded targets only
(`World.SceneTargets`): the scene loader adds them as cells load, a cell streamer calls `RemoveCell` when a cell
unloads, and every lookup checks that the entity is still alive, still has the component and still has the same id,
so a target destroyed by gameplay stops resolving on its own.

**Find a target without loading it.** Every scene has a target table: each target's cell, world position and
rotation, and name. The build cooks it into the scene manifest (`SceneManifestDocument.Targets`); the editor builds
the same table from the authored scene. Resolve `ISceneEntityTargetDirectory` from the gameplay service provider to
load the right scene before resolving a reference, place the player at a target while its cell loads, or list
fast-travel destinations:

```csharp
if (targets.TryGetTarget(door.Exit, out var exit))
{
	await scenes.LoadAsync(world, door.Exit.Scene);
	// The scene load replaced the world; resolve door.Exit in the new one.
}
```

**Editor safety.** Deleting a marked entity, or removing its `SceneEntityTarget`, warns in the Console and as a
notification when saved references in any scene, prefab or data asset point at it; the edit still happens and can be
undone. `SceneEntityReferenceScanner.FindMissingTargets` lists saved references whose scene or target is missing.

Automation: `list_scene_entity_targets`, `set_scene_entity_ref`, `validate_scene_entity_refs` and
`follow_scene_entity_ref`, which in Play mode follows a reference through the gameplay scene-load path the way a door
does. `new_scene` starts an empty scene for building test scenes.
