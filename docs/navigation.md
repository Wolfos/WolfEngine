# Navigation: navmeshes, paths and agents

`WolfEngine.Navigation` bakes navmeshes and walks agents on them. It's built on DotRecast 2026.3.1, a C# port of
Recast and Detour by ikpil, under the zlib licence. It replaces the Unity A\* Pathfinding Project package.

The XML comments on each type have the API details.

| Need | Use |
| --- | --- |
| A scene's navmesh and its bake settings | `NavMeshSurface` component, holding a `NavMeshData` asset |
| A path between two points | `INavigationService.FindPath` |
| The nearest navmesh point, like `AstarPath.GetNearest` | `INavigationService.TryGetNearest` |
| A straight walk along the navmesh to the first wall | `INavigationService.Raycast` |
| An entity that walks to a destination | `NavMeshAgent` component |
| A door or cart that cuts the navmesh, like `NavmeshCut` | `NavMeshObstacle` component |
| A jump or ladder between two navmesh points, like `NodeLink2` | `NavMeshOffMeshLink` component |
| A collider that bakes as a cheaper or dearer area | `NavMeshArea` component, with costs in `NavMeshSurface.AreaCosts` |

## Baking

Open **Window > Navigation** and press **Bake navmesh**. If the scene has no `NavMeshSurface`, the bake adds one on a
`Navigation` entity. Its settings are in the inspector:

- cell size
- agent size, climb and slope
- tile size
- which collision layers count
- an optional box to bake

The bake writes `<Scene> NavMesh.data.json` beside the scene and points the surface at it, as one undo step. Save the
scene to keep the reference. Baking again overwrites the same asset.

### What gets baked

`NavMeshBuildInput.Collect` copies this geometry out of the scene:

- **Terrain heightfields**, tile by tile.
- **Static colliders.** Box, sphere, capsule and mesh colliders with no `Rigidbody`, or a static non-sensor one.
- **Placed foliage with collision**, from `FoliageCollision.GetShapesInRegion`. Trunks become holes.

Spheres and capsules are baked as 8-sided prisms. A triangle is walkable when it's flatter than the slope limit, facing
up or down, so mesh winding doesn't matter.

These are left out of the bake:

- characters
- dynamic and kinematic bodies
- sensors
- disabled entities
- entities with a `NavMeshObstacle`, which are cut in at run time instead

### How the bake works

`NavMeshBuilder` voxelises the geometry with Recast, one tile at a time, on every core. It keeps each tile's walkable
height layers as compressed tile-cache layers. Tiles are `TileSizeCells × CellSize` metres, 19.2 m by default.

Bake times on an M-series Mac:

| Scene | Tiles | Compressed size | Time |
| --- | --- | --- | --- |
| A dungeon scene with 1,685 colliders | 78 | 46 KiB | 0.12 s |
| One 1 km terrain tile with 4,500 tree shapes | 2,809 | 5.3 MiB | 3.5 s |

Bake an open world with bounds. A bake larger than `NavMeshBuilder.MaximumTileCount` tiles is refused. Without bounds,
a 10 km low-resolution background terrain would be baked too.

## At run time

`NavigationSystem` registers after the character controllers, in the editor and in `RuntimeHost`. Each frame it does
four things:

1. Loads the world's navmesh, from the first enabled `NavMeshSurface` whose asset is set. It reloads when the asset is
   re-baked.
2. Rebuilds the tiles an off-mesh link starts or ends in when the link changes.
3. Queues obstacle cuts. At most 8 tiles are rebuilt a frame.
4. Updates the crowd and moves the agents.

The queries on `INavigationService` load the navmesh on first use, so they also work in the authoring scene and in tests.
`INavigationService.Synchronize` cuts pending obstacles at once. Gameplay systems take `INavigationService` as a
constructor parameter; every query takes the `World` it searches:

```csharp
if (_navigation.TryGetNearest(world, clickPoint, 5.0f, out var hit))
{
	_navigation.FindPath(world, npcPosition, hit.Position, _path);
}
```

The editor and `RuntimeHost` register the engine's implementation. A gameplay module can register its own in its place,
and a test can pass a fake.

### Large navmeshes

A navmesh of up to 1,024 layers, such as a dungeon's, is built whole when it loads. In a larger one, loading only
registers the compressed layers, and a tile is built the first time something needs it:

- **Queries** build the tiles they search at once. `FindPath` first builds the box around both ends plus 2 tiles, and
  when that gives a partial path, plus 8 tiles. A way round that leads further out isn't found.
- **Agents** ask for the tiles around them and on the way to their destination. `NavigationSystem` builds those for
  about 2 ms a frame, and `Status` is `PathPending` until they are there.

Built tiles stay until the navmesh unloads.

For the NPC area of a test overworld, 1.6 by 1.7 km with 17,608 layers, registering takes 20 ms and a tile about 2 ms
to build in a Debug build on an M-series Mac. Baking it takes 9.5 s.

### Agents

```csharp
ref var agent = ref world.GetComponent<NavMeshAgent>(npc);
agent.SetDestination(target);

// In later frames, read agent.Status, agent.RemainingDistance, agent.Velocity and agent.IsOnOffMeshLink.
```

DetourCrowd plans each agent's velocity along its corridor and around other agents. That avoidance is RVO-like and
can be switched off per agent with `AvoidOtherAgents`.

How the system then moves the entity:

- **With a `CharacterController`:** the way `ICharacterControllerService.Move` moves a character, with gravity, so the
  agent collides, climbs steps and falls like any character.
- **Without one:** it places the entity on the navmesh.

Next frame the crowd picks up wherever the entity actually is. An agent pushed more than 1 m away, or teleported, is
placed again and replans.

On an off-mesh link the entity is moved along the link directly, and `IsOnOffMeshLink` is set so gameplay can play a
jump.

`AngularSpeed` turns the entity to face where it walks.

### Obstacles and links

`NavMeshObstacle` is a box, turned with the entity about Y, or an upright cylinder. It's cut into the tiles it touches,
and cut again when it moves or turns past `MoveThreshold`.

`NavMeshOffMeshLink` goes from the entity to `End`, or to `EndOffset` when `End` is unset. Both ends must be within
`Radius` of the navmesh. The end must lie in the start's tile or a neighbouring one, because Detour only joins links
across adjacent tiles.

A link is closed while an obstacle stands between its ends, so a link through a doorway needs no care of its own when
the door has an obstacle. Agents cross a link at their `Speed` and wait on it while that is 0.

## Debug view

The **Show navmesh** checkbox in the Navigation window draws these within the draw radius of the camera:

- polygon edges
- walkable-area boundaries
- off-mesh links
- obstacle cuts
- agents' paths ahead

In Play mode it draws the running scene's navmesh. Gizmos only show while the editor is in Edit mode or Play mode is
paused.

## Validating

The editor automation host has six tools:

- `bake_navmesh`, which takes optional bounds, cell size and agent radius
- `set_navmesh_debug_draw`
- `get_navmesh_state`
- `find_nav_path`
- `place_nav_agent`
- `move_nav_agent`, which waits in real time until the agent arrives

Capture the debug view with `capture_editor_window` while Play mode is paused.

## Open issues

- **Asset size.** The navmesh is one data asset, base64 inside JSON: 22 MB for the 1.6 by 1.7 km above. Keep large ones in
  Git LFS. A binary sidecar would save a third of that and the 0.15 s it takes to parse.
- **Terrain layer areas.** Area costs from terrain layers are not baked yet. Use `NavMeshArea` on colliders.
- **One agent size.** Each surface bakes for one agent radius and height. Crowd agents with a larger radius than the bake
  can still clip corners.
