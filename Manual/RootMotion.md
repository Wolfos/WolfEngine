# Root motion

Root motion lets an animation move or turn a character in the scene. For example, a sword swing can move the character forward as the arm extends, then stop when the front foot lands.

WolfEngine reads the speed and turn rate from named curves in the clip. The **RootMotion** component uses those values to move the character.

![The Swing clip's RootMotion.VelocityZ curve rises to 2 metres per second at frame 6 and returns to zero at frame 21.](images/animation/root-motion.png)

## Make a character lunge forward

The swing above lasts one second at 30 frames per second. The character moves forward at 2 metres per second for half a second, covering one metre.

1. Open a one-second clip in the [animation clip editor](AnimationClipEditor.md#edit-a-curve). Use a clip where the character stays in place.
2. In the **Timeline**, choose **Curves** and click **+ Curve**.
3. In the **Clip Inspector**, enter `RootMotion.VelocityZ` as the **Curve name**. Set **Interpolation** to **Step** so each speed holds until the next key.
4. Move the playhead to each frame below, click **+ Key**, and enter the **Value**.

| Frame | Seconds | Value | Movement |
| --- | --- | --- | --- |
| 0 | 0.000 | 0 | Stand still |
| 6 | 0.200 | 2 | Start moving forward |
| 21 | 0.700 | 0 | Stop moving |

Save the clip with **Ctrl+S** or **Cmd+S**.

## Apply the movement in a scene

1. Set up an [animation graph](AnimationGraphs.md#play-a-clip) that plays the swing. Turn off **Loop** on the **Clip** node and connect it directly to **Output**.
2. Assign the skeleton, graph, and clip set to the character's **Animator**.
3. Add **RootMotion** to the entity that should move. This is usually the character's root entity, where the character controller sits. The component looks for an Animator on the same entity first, then uses the first one it finds below it.
4. Leave **Mode** set to **Apply** and enter Play mode. Watch the character's position as the swing plays. Dragging the playhead to another frame skips the movement.

With a scale of 1, the original skeleton, and a clear path, the character should finish one metre ahead of its starting position. Turn the character around and play again to see it move in the opposite direction.

| Mode | When to use it |
| --- | --- |
| **Apply** | Let the animation turn and move the entity. The engine moves it through the character controller if present, or updates its transform directly. |
| **Manual** | Let game code decide how far to move. The engine records the movement in `RootMotion.Delta` and leaves the entity in place. |

Root motion adds no gravity. Use **Manual** if you want to combine gravity, player input, and animation in one move.

## Root motion curves

Use the exact curve names below. Directions are relative to the character at the start of the frame.

| Curve | Meaning |
| --- | --- |
| `RootMotion.VelocityX` | Sideways speed in metres per second |
| `RootMotion.VelocityY` | Vertical speed in metres per second |
| `RootMotion.VelocityZ` | Forward speed in metres per second, with +Z forward |
| `RootMotion.YawRate` | Turn speed in degrees per second around +Y. Positive values turn +Z toward +X. |

For example, to turn 90 degrees in half a second, hold `RootMotion.YawRate` at **180** for that half second, then set it to **0**. To reproduce recorded motion, use **Step** keys with each frame's average speed.

## Mix animation with gameplay movement

Suppose player input controls walking, but the swing should take over during the lunge. Set **Mode** to **Manual**. Add a separate **Step** curve named `RootMotion` to the swing. Give it values of **0**, **1**, and **0** at frames **0**, **6**, and **21**.

This extra curve is a signal for your code. The engine only uses the four speed curves above to calculate movement. In this example, **0** uses player input, **1** uses the animation, and values in between mix the two.

```csharp
var instance = animator.Instance!;
var follow = instance.Program.TryGetCurve(RootMotionCurves.Enabled, out var flag)
    ? instance.GetCurve(flag)
    : 0.0f;

var rootMotion = world.GetComponent<RootMotion>(player);
var animated = RootMotion.ToWorld(world, player, rootMotion.Delta);
var motion = Vector3.Lerp(ownVelocity * deltaTime, animated, follow);
motion += Vector3.UnitY * verticalSpeed * deltaTime;
characterControllers.Move(world, player, motion, deltaTime);
```

Here, `ownVelocity` is the horizontal velocity from player input and `verticalSpeed` includes gravity. `RootMotion.ToWorld` accounts for the entity's facing direction and scale. The result is already a distance for this frame. If the clip also turns, rotate the character by `rootMotion.Delta.Yaw * follow` radians.

`RootMotionSystem` runs after `AnimationSystem`. Read `Delta` after both systems have run. The graph exposes the same movement through `AnimationGraphInstance.RootMotion`, with translation in metres and yaw in radians. Seeking produces no movement, and `AdvanceClock` clears the previous result.

## Check the distance

- **The character moves twice as far as expected.** Check whether game code also applies movement while **Apply** is active, or whether the clip already moves the model forward.
- **The character moves less during a transition.** Each clip contributes according to its blend weight. During a state change, the old pose stays still while the new state's movement fades in.
- **An upper-body action changes the stride.** A [masked blend](AnimationGraphs.md#masked-blend) uses the mask weight at the pelvis, or at the first bone on a generic skeleton. Keep that weight at zero to leave movement to the walking clip.
- **The same clip covers different distances on two characters.** Check the entity scales. [Retargeting](Retargeting.md) also scales distance by `Program.RootMotionScale` to suit the target skeleton. The turn angle stays the same.
