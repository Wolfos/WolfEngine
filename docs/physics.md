# Physics: character controllers, queries and hitboxes

WolfEngine's physics runs on Jolt through JoltPhysicsSharp 2.20.1. `RigidbodySystem` runs the simulation step and
`CharacterControllerSystem` keeps the characters. Gameplay doesn't call those systems. It takes three services as
constructor parameters:

| Service | What it does |
| --- | --- |
| `IPhysicsQueries` | Ray casts, shape casts and overlaps |
| `IPhysicsSensors` | Calls gameplay back for contacts with sensors |
| `ICharacterControllerService` | Moves characters |

`WolfEnginePhysics.ConfigureServices` registers them, with the two systems, in the editor and in the standalone runtime,
so they resolve in Play mode and in the game alike. A game can replace one by registering its own in
`IGameplayModule.ConfigureServices`. A service lives for the whole play session and serves every scene, so every call
takes the `World` it acts on, and the service finds that world's physics state from it.

This page covers the parts gameplay builds characters from:

- physics layers
- the character controller
- the scene queries
- kinematic bodies
- sensors
- bone hitboxes

## Physics layers

Every collider, character and vehicle is on one of 32 layers, set by the entity's `CollisionFilter` (layer 0,
`Default`, without one). Two bodies collide only when each one's `CollisionFilter.CollidesWith` holds the other's
layer. Queries take their own layer mask and skip bodies on layers outside it.

A game names its layers in code, once, the way it declares `PauseReason`s:

```csharp
public static class Layers
{
	public static readonly PhysicsLayer Interactable = new(6, "Interactable");
	public static readonly PhysicsLayer Npc = new(8, "NPC");
	public static readonly PhysicsLayer Player = new(9, "Player");
}
```

Masks are built from them rather than from bits. `PhysicsLayerMask` converts to the `uint` the queries take. Here
`physics` is the `IPhysicsQueries` a system took in its constructor:

```csharp
world.AddComponent(player, CollisionFilter.On(Layers.Player, PhysicsLayerMask.Everything));
physics.TryRaycast(world, ray, reach, out var hit, Layers.Interactable | Layers.Npc);
physics.TryRaycast(world, ray, reach, out var ground, PhysicsLayerMask.Everything.Except(Layers.Player));
```

Prefer a layer to `ignoredEntity` for keeping a character out of its own queries: the mask also skips its hitboxes
and anything else on its layer.

The editor reads the declared layers from the gameplay assembly and shows their names wherever a `uint` field is
marked `[PhysicsLayer]` or `[PhysicsLayerMask]`, as `CollisionFilter`'s fields are; mark a component's own mask
fields the same way. Unnamed layers show as "Layer N". Two names for one index are reported as a warning. The Unity
importer keeps Unity's layer numbers, so declaring the Unity project's layers by the same indices names imported
filters.

The XML comments on each type have the API details. Placed-foliage collision is in [foliage.md](foliage.md).

## Character controller

`CharacterController` is a component and `ICharacterControllerService` moves it. Together they wrap Jolt's
`CharacterVirtual` with an API shaped like Unity's `CharacterController`, so player and NPC movement written for Unity
ports line for line.

```csharp
var flags = characterControllers.Move(world, entity, motion, deltaTime);
var grounded = world.GetComponent<CharacterController>(entity).IsGrounded;
```

### How it behaves

- **Moves act at once.** `Move` and `SimpleMove` update the entity's transform and the component's `IsGrounded`,
  `GroundState`, `GroundNormal`, `GroundEntity`, `CollisionFlags` and `Velocity` before they return, like Unity's.
- **No gravity of its own.** Gameplay adds gravity to the motion it passes to `Move`. `SimpleMove` adds the physics
  world's gravity itself.
- **Steps and slopes.**
  - `StepOffset` drives Jolt's stair walking. With `SnapToGround`, it also drives Jolt's stick-to-floor, which keeps a
    character on the ground walking down steps and slopes without gravity in its motion.
  - Slopes steeper than `SlopeLimit` behave like walls going up and slide the character down under gravity.
  - The capsule's rounded bottom rides over edges a little taller than `StepOffset`, up to about
    `StepOffset + Radius × (1 − cos SlopeLimit)`. The StartingDungeon's 0.36 m bridge curb is climbable at
    `StepOffset` 0.3.
- **Ground.** `IsGrounded` means Jolt's ground state is `OnGround`, worked out from contacts within the predictive
  distance. This differs from Unity, where `isGrounded` is only true after a move that pushed down into the ground.
- **Collision flags.** `CollisionFlags` sorts the contacts a move collided with by where they touch the capsule: below
  the lower cap's center, above the upper cap's center, or in between. Standing on ground counts as below.
- **Teleports.** Setting the entity's transform teleports the character on its next move. A Unity-style "disable,
  set position, enable" isn't needed.
- **Layers.** The entity's `CollisionFilter` picks the character's layer and what it collides with. Characters ignore
  sensors, so triggers and hitboxes don't block them.

### Its body in the physics world

Each character has a kinematic inner body, on its layer, in the physics world.

- **Queries hit the inner body** and report the character's entity. Pass the character as `ignoredEntity` to skip
  it.
- **Characters block each other** through each other's inner bodies.
- **The simulation ignores inner bodies.** `PhysicsWorldState` rejects contacts with them, so a crate doesn't hit an
  immovable wall.

Jolt's character pushes dynamic bodies itself, with at most `PushStrength`. Bodies that move into a character push it
back.

### Physics steps

Each step, after the simulation, `CharacterControllerSystem` does three things:

- creates characters for new controllers
- removes characters whose component went away or whose entity was disabled
- updates every character that gameplay didn't move since the previous step

That update has no motion of its own. It's what lets a crate shoved into an idle NPC push the NPC aside. The editor
and `RuntimeHost` register the system after `RigidbodySystem`.

An idle character costs one Jolt character update per step. That's fine for the player and the NPCs near them, but
far-away NPCs shouldn't keep their controllers enabled.

### Placed foliage

Foliage has collision only near a `PhysicsObserver`. Give the player and active NPCs one, or they walk through trees.

## Queries

`IPhysicsQueries` has these queries:

| Shape | One hit | Every hit, into a collection | Every hit, into a span |
| --- | --- | --- | --- |
| Ray | `TryRaycast` | `RaycastAll` | `RaycastNonAlloc` |
| Sphere cast | `TrySphereCast` | `SphereCastAll` | `SphereCastNonAlloc` |
| Box cast | `TryBoxCast` | `BoxCastAll` | `BoxCastNonAlloc` |
| Capsule cast | `TryCastCapsule` | | |
| Sphere overlap | | `OverlapSphere` | `OverlapSphereNonAlloc` |
| Box overlap | | `OverlapBox` | `OverlapBoxNonAlloc` |
| Capsule overlap | | `OverlapCapsule` | `OverlapCapsuleNonAlloc` |

All of them take a layer mask and an entity to ignore.

Each hit reports:

- the entity
- the point and normal
- the distance, for rays and casts
- the penetration depth, for overlaps
- whether the collider is a sensor
- its layer
- Jolt's sub-shape id

### Allocation and threads

The `NonAlloc` variants write into a span. When it's full they keep the closest hits, or the deepest overlaps.

All but the single-hit `TryRaycast`, `TryCastCapsule` and `OverlapCapsule` reuse cached shapes, filters and buffers.
They serialize on a lock, so several threads can call them, but only one runs at a time. Once warm, each call
allocates about 100 bytes inside JoltPhysicsSharp's collectors, however many hits it finds.

### One hit per collider

A collider made of parts, such as a mesh or a terrain, is reported once, by its closest or deepest part.

Placed foliage is the exception. One foliage body holds a whole cell of trees, so each part hit is reported under
the terrain's entity, with its `SubShapeId`.

`OverlapCapsule` is older and doesn't merge parts: it reports each part it overlaps. `OverlapCapsuleNonAlloc` follows
the rules above.

JoltPhysicsSharp 2.20.1 doesn't expose a compound's sub-shape user data, which is where the foliage instance index
is stored. Turning a `SubShapeId` into a tree needs either a native call or foliage bodies whose child order is known.

## Kinematic bodies

A `Rigidbody` whose `BodyType` is `Kinematic` follows its entity. Move it with the `World` transform setters, such as
`SetWorldPosition`: the next step moves the body there with Jolt's `MoveKinematic`, so it has the velocity that pushes
and carries dynamic bodies, rather than teleporting.

## Sensors

A collider whose `Rigidbody.IsSensor` is set reports contacts without colliding, for trigger zones, pickups and pads.
`IPhysicsSensors.RegisterSensorCallback<TSensor, TOther>` calls gameplay back for contacts between a sensor on an
entity with `TSensor` and a collider on an entity with `TOther`, with the sensor entity first:

```csharp
public void OnLoaded(World world)
{
	_boosters = _sensors.RegisterSensorCallback<BoosterPad, Vehicle>(world, OnVehicleHitBooster);
}

public void OnUnloading(World world)
{
	_boosters?.Dispose();
}
```

- **When.** Callbacks run after the simulation step, once dynamic bodies are written back to the world, for each
  contact that started, persisted or ended in it. Both entities are alive and have the components.
- **Per world.** A registration belongs to the world it was made for and lives in that world's physics state, so
  whichever `RigidbodySystem` steps the world dispatches it. It ends when the subscription is disposed or the world is
  removed. Register again for the next scene; `OnLoaded` is the natural place.

Only contacts with sensors reach gameplay. Contacts between solid bodies are recorded every step for the engine, but
there is no gameplay callback for them yet.

## Bone hitboxes

A hitbox is an entity with three things:

- a box, sphere or capsule collider
- `BoneHitbox`, naming the character it belongs to
- an `ExposedBone`, on the entity itself or on its parent, which also lets the collider be offset and turned to fit a
  limb

`BoneHitboxSystem` runs after animation. It gives a hitbox without a `Rigidbody` a kinematic sensor one, then places
each kinematic hitbox body at its bone's pose. Queries later in the frame then hit the pose being rendered.

The bodies are placed, not swept.

Being sensors, hitboxes neither push bodies nor block characters. Put them on their own layer and query that layer.
`BoneHitbox.TryGetCharacter` turns a hit into its character.

An animator culled for being off screen doesn't move its exposed bones, so its hitboxes keep their last pose.

## Validating

The editor automation host has two tools for walking a character in Play mode:

- `place_character` makes a character, or turns an existing entity into one, and gives it a physics observer.
- `walk_character` runs one `Move` per 1/60 s step with gravity. It reports the distance covered against the intended
  distance, the height range, side hits, the share of moves on the ground, and samples along the way.

These run against static geometry: simulated bodies don't move during a walk. For a capsule sweep, use `cast_capsule`.

### Gameplay tests

A gameplay test that needs real physics builds its own provider. It steps the world with the provider's
`RigidbodySystem` and hands the services to the code under test:

```csharp
var services = new ServiceCollection();
WolfEnginePhysics.ConfigureServices(services);
using var provider = services.BuildServiceProvider();
var rigidbodies = provider.GetRequiredService<RigidbodySystem>();
var projectiles = new ProjectileSystem(provider.GetRequiredService<IPhysicsQueries>());

rigidbodies.PhysicsUpdate(1.0f / 60.0f, world);
projectiles.Update(1.0f / 60.0f, world);
```

Disposing the provider shuts the physics down.
