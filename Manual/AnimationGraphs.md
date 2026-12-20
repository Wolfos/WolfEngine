# Animation graphs

Use the **Animation Graph** workspace to choose which clips a character plays and how they blend together.

![Idle, Walk and Run feed a Locomotion blend called Ground movement. Its output supplies the final pose.](images/animation-graphs/movement.png)

Read the graph from left to right. Each **Clip** node supplies a pose. **Ground movement** uses the character's speed to blend those poses. **Output** sends the result to the character.

## Open or create a graph

- **Open an existing graph.** In the **Assets** workspace, double-click the graph.
- **Create a graph.** In **Assets**, choose **Create > Animation Graph**. Rename the asset and double-click it. A new graph starts with **Bind Pose** connected to **Output**.

To change the poses, curves, or markers inside a clip, use the [Animation clip editor](AnimationClipEditor.md).

## Play a clip

A graph refers to clips by **slot name**. A clip set assigns an animation to each slot. Two characters can use the same graph with different walk animations if both sets have a slot called `Walk`.

1. In **Assets**, choose **Create > Data Asset > AnimationSet**.
2. Select the new set. In the **Asset Editor**, choose the **Skeleton** the clips were made for.
3. Click **Add clip slot**. Enter `Idle` as the **Slot name**, assign your idle animation to **Clip**, and leave **Playback speed** at **1**.
4. Open a new graph. Click **+ Node > Clip**. In the **Inspector**, set **Node name** and **Clip slot** to `Idle`. Turn on **Loop**.
5. Drag from the dot on the right of **Idle** to **Final pose** on **Output**. This replaces the connection from **Bind Pose**. Right-click the unused **Bind Pose** node and choose **Delete node**.
6. Press **Ctrl+S** to save. On Mac, use **Cmd** instead of **Ctrl**.

![The Idle clip connects directly to Output. The Inspector shows the Idle slot, playback speed of 1 and Loop enabled.](images/animation-graphs/clip.png)

**Node name** is the label on the canvas. **Clip slot** must match the name in the clip set, including capital letters. Renaming a node does not change the clip it plays.

## Preview the graph

1. Open **Preview** on the right.
2. Set **Preview model / prefab** to a character with an **Animator**. Choose the set you made under **Preview clip set**.
3. Click **Play**. Use **Pause**, **Restart**, or **Step frame** to inspect the movement. Drag the time slider to jump to a particular pose. Jumping through the animation skips markers.

The preview runs independently of scene Play mode. Change **Preview speed** to slow down playback. Expand **Parameters and evaluation** below the model to test parameter values. The readout shows which clips contribute to the pose, their weights, the current state, curve values, and markers.

If an edit breaks the graph, the preview can keep showing the last working version. Check **Preview diagnostic** for missing slots, incompatible skeletons, or unconnected inputs.

To use the graph in a scene, assign the skeleton, graph, and clip set to the character's **Animator**. Open **Live** to inspect a scene animator while the game runs. The values in **Live** are read-only.

## Work with nodes

Select a node to edit it in the **Inspector**. You can connect nodes on the canvas or choose a source under **Pose inputs**. A pose can feed several nodes. A connection cannot lead back to the node it came from.

| Action                          | Control                                                      |
| ------------------------------- | ------------------------------------------------------------ |
| Add a node                      | Click **+ Node** or right-click empty space                  |
| Move a node                     | Drag the node                                                |
| Select several nodes            | Drag a box around them or hold **Shift** and click           |
| Remove a connection             | Right-click the input and choose **Disconnect input**        |
| Cancel a connection             | Press **Esc**                                                |
| Pan                             | Drag with the middle mouse button or hold **Space** and drag |
| Zoom                            | Use the mouse wheel or pinch                                 |
| Show the whole graph            | Click **Fit all** or press **Home** over the canvas          |
| Center a node                   | Select it and click **Focus**, or use **Find node**          |
| Arrange the nodes automatically | Click **Unspaghettify**                                      |
| Undo an edit                    | Press **Ctrl+Z**                                             |

## Parameters

A parameter is a value that the graph reads while it runs. For example, game code can set `Speed` to the character's current movement speed.

Open **Parameters**, click **+ Add parameter**, and set **Name** and **Type**. Choose a **Default** value if the field is available. Select the node that needs the value and choose the parameter in its inspector.

| Type        | When to use it                      | Example                                                  |
| ----------- | ----------------------------------- | -------------------------------------------------------- |
| **Float**   | A number that can include fractions | `Speed` is 3.5 metres per second                         |
| **Bool**    | A choice between two values         | `IsArmed` is true or false                               |
| **Integer** | A numbered choice                   | `Weapon` is 0 for unarmed, 1 for a sword, or 2 for a bow |
| **Trigger** | A request for a state change        | `Attack` requests one swing                              |

A trigger starts unset. It stays set until a transition that tests it succeeds or game code clears it. Only transition conditions can use triggers.

## Nodes

| What you want to do                                   | Node                                                           |
| ----------------------------------------------------- | -------------------------------------------------------------- |
| Show the skeleton at rest or play an animation        | [Bind pose](#bind-pose) or [Clip](#clip)                       |
| Mix two poses across the whole body or specific bones | [Blend](#blend) or [Masked blend](#masked-blend)               |
| Switch poses instantly or wait for a condition        | [Select](#select) or [State machine](#state-machine)           |
| Mix movement clips using speed or direction           | [Locomotion blend](#locomotion-blend) or [2D blend](#2d-blend) |
| Adjust one curve                                      | [Curve remap](#curve-remap)                                    |
| Send the final pose to the character                  | [Output](#output)                                              |

### Bind pose

Returns the skeleton's original pose. It has no inputs and plays no animation. Connect it directly to **Output** to check how the model looks at rest.

### Clip

Plays one slot from the clip set. Turn on **Loop** for a repeating movement such as walking. Turn it off for a single action such as a swing. The clip holds its last pose when it finishes.

**Playback speed** multiplies the speed in the clip set. A node speed of **2** and a slot speed of **0.5** give normal playback. Enable **Restart when activated** to start over when the graph returns to this node.

Under **Advanced playback**, you can change how time advances.

| Setting                        | What it does                                                                                              |
| ------------------------------ | --------------------------------------------------------------------------------------------------------- |
| **Speed multiplier parameter** | Scales playback speed while the clip plays.                                                               |
| **Start time (seconds)**       | Starts playback partway through the clip.                                                                 |
| **External normalized time**   | Uses a Float supplied by game code. A value of 0 is the start, 0.5 is halfway, and 1 is the end.          |
| **Action sequence**            | Uses an Integer to identify a new occurrence of the same action. Increase it each time the action starts. |

### Blend

Mixes two poses. Connect the base pose to **Input 0** and the second pose to **Input 1**. Choose a **Control parameter** or enter a **Constant value**.

For example, connect a relaxed pose and an aiming pose. At **0** the character is relaxed. At **0.5** the poses contribute equally. At **1** the character is aiming. To raise the weapon gradually, increase the parameter over time.

### Masked blend

Works like **Blend**, but a **Bone mask** controls how much the second pose affects each bone. Use it to play a swing with the upper body while the legs keep walking.

1. In **Assets**, choose **Create > Data Asset > BoneMask** and assign the skeleton.
2. Click **Add bone**. Enter the name of the spine bone, set **Weight** to **1**, and enable **Include descendants** to include the chest, shoulders, and arms.
3. Add a **Masked blend** to the graph. Connect the walking pose to **Input 0** and the swing to **Input 1**.
4. Assign the mask to **Bone mask**. Set **Constant value** to **1** to check which bones move.

A bone weight of **0** keeps the base pose. A weight of **0.5** halves the effect of the blend on that bone. The mask only applies to bones. Use **Curve blend** to control named curves.

### Select

Chooses one pose immediately. Use a **Bool** or **Integer** as the **Control parameter**. Click **+ Add input** to add more choices.

With a Bool, false selects **Choice 0** and true selects **Choice 1**. With an Integer, the number selects the matching choice. Values outside the range select the first or last choice. Use a **State machine** if you want to fade between choices.

### Locomotion blend

Blends clips using one number. The clips share the same progress through a cycle, so the feet can stay in step as the character changes speed.

To build the [movement graph at the top of this page](#animation-graphs), start with the Idle graph.

1. Add `Walk` and `Run` slots to the clip set and assign the clips.
2. Add a **Float** parameter called `Speed`. Add a **Clip** node for each new slot and enable **Loop** on all three clips.
3. Add a **Locomotion blend**. Click **+ Add input** once to give it three samples.
4. Set **Phase rate** to **Match movement speed** and **Speed parameter** to `Speed`.
5. Assign the samples and thresholds below. Connect the blend to **Output**.

| Sample | Clip | Speed threshold |
| ------ | ---- | --------------- |
| 0      | Idle | 0               |
| 1      | Walk | 2               |
| 2      | Run  | 5               |

In **Preview**, set `Speed` to **2** to see the walk. At **3.5**, Walk and Run contribute equally. At **5**, only Run plays. Use the actual speeds of your clips when setting up your character.

**Match movement speed** adjusts the playback rate to match movement. It requires looping clips and thresholds of zero or higher. **Blend clip lengths** uses the lengths of the clips to set the cycle time. It allows negative thresholds and clips that play once. Enter thresholds in increasing order for both modes.

### 2D blend

Blends clips using two **Float** parameters. For example, set **X parameter** to `Sideways` and **Y parameter** to `Forward`.

![A 2D blend with Left, Idle, Right and Forward clips. The Inspector shows a different X and Y position for each sample.](images/animation-graphs/direction.png)

Use **+ Add input** to make four samples. Set each sample's **Position** to the values below. Moving a node on the canvas only changes the layout.

| Clip    | X   | Y   |
| ------- | --- | --- |
| Left    | -1  | 0   |
| Idle    | 0   | 0   |
| Right   | 1   | 0   |
| Forward | 0   | 1   |

At **(0, 0)** the character stands still. At **(1, 0)** it moves right. Between positions the graph mixes the nearby clips. Each sample needs a unique position. The clips share a cycle based on their lengths.

Both **Locomotion blend** and **2D blend** need at least two **Clip** nodes as direct inputs. Leave **External normalized time** on **Constant / internal**. If two blends need the same animation, make a separate Clip node for each blend and use the same slot.

### State machine

Keeps track of the current pose and switches to another when a transition's conditions are met. Each input is a state. A state can be a single clip or the result of several connected nodes.

![An Action state machine with Idle as state 0 and Swing as state 1. The Inspector lists two transitions.](images/animation-graphs/states.png)

To play one swing and return to idle, add a **Trigger** parameter called `Attack`. Connect a looping Idle clip to **State 0**. Click **+ Add input** and connect a Swing clip to **State 1**. Turn off **Loop** on Swing and enable **Restart when activated**.

Click **+ Add transition** twice. Expand each transition and set its **From** and **To** fields.

| From  | To    | When to switch                                                                                               |
| ----- | ----- | ------------------------------------------------------------------------------------------------------------ |
| Idle  | Swing | Click **+ Condition**. Choose `Attack`, set **Comparison** to **Equal**, and set **Compare value** to **1**. |
| Swing | Idle  | Enable **Wait for exit progress** and set **Exit progress** to **1**. Leave the conditions empty.            |

Connect the state machine to **Output**. In **Preview**, click **Play**, expand **Parameters and evaluation**, and check **Attack (trigger)**. The character should swing once and return to Idle.

**Blend duration (seconds)** controls how long the change takes. **Exit progress** controls when it can start. For example, **0.8** allows the transition after 80% of the current clip.

All conditions on a transition must pass. The first matching transition in the list wins. **Any state** allows a transition from any current state. **Restart when activated** on the state machine returns it to **State 0** when the graph activates it again.

### Curve remap

Changes one named curve while passing the pose through unchanged. It multiplies the curve value by **Scale**, then adds **Offset**.

![Swing passes through Invert grip before Output. Curve name is Grip, Scale is -1 and Offset is 1.](images/animation-graphs/remap.png)

For example, the [swing clip](AnimationClipEditor.md#edit-a-curve) has a `Grip` curve. Set **Scale** to **-1** and **Offset** to **1** to invert it. A value of **0.25** becomes **0.75**. The original clip stays unchanged.

### Output

Sends the pose connected to **Final pose** to the character. Every graph needs an active **Output**. Adding a new Output makes it active. To switch back, select the previous one and click **Use as graph output**.

## Gameplay curves and markers

A **curve** gives you a value over time, such as how tightly the hand grips a weapon. A **marker** tells you that playback crossed a particular moment, such as the point where a swing connects. Add both in the [clip editor](AnimationClipEditor.md#markers).

### Curves

A clip without a curve contributes zero by default. Choose names that make sense when the value is zero. For example, `BlockWalk` at zero lets the character walk.

On **Blend** and **Masked blend**, choose **Curve blend** to decide how the second pose affects curves from the first. Click **+ Curve override** to give one named curve a different rule.

| Mode                   | What happens when the second pose contributes                                                  |
| ---------------------- | ---------------------------------------------------------------------------------------------- |
| **BlendByWeight**      | Mix the two values using the blend weight. A missing curve counts as zero.                     |
| **UseBaseWhenMissing** | Keep the first value if the second pose has no matching curve. Otherwise, blend the values.    |
| **Override**           | Use the second clip's value if it has the curve, even at a low blend weight.                   |
| **Max**                | Keep the larger value if both poses have the curve. Use this for a flag either pose can raise. |

During a state transition, curves fade with the poses. Use **Step** interpolation in the clip editor for a value that should change instantly between keys.

### Markers

A marker's **Minimum weight** can prevent two clips from playing a footstep sound at once. For example, set it to **0.5**. If Walk contributes 10% and Run contributes 90%, only the Run marker fires.

Game code reads the markers after the graph runs. Each marker includes its name, source node, clip time, sequence number, blend weight, and optional integer, float, and string values. Read them before the next update replaces the list. Keep decisions such as dealing damage and creating projectiles in game code.

### Set parameters and read the result

Get a handle for each parameter or curve when the animator gets a new graph instance. A handle identifies the value in that graph. Reuse it until the instance changes.

```csharp
var instance = animator.Instance!;
var speed = instance.Program.GetParameter("Speed", AnimationParameterType.Float);
var grip = instance.Program.GetCurve("Grip");
```

Set the speed before the graph runs. Read the resulting curve and markers after the animation update. This example assumes the graph has a `Speed` parameter and uses a clip with a `Grip` curve.

```csharp
// Before the animation update
instance.SetFloat(speed, actualMovementSpeed);

// After the animation update
float gripStrength = instance.GetCurve(grip);
foreach (var marker in instance.Markers)
{
    if (marker.Name == "Hit")
    {
        PlayImpactSound(marker.IntValue);
    }
}
```

`PlayImpactSound` stands for your game's sound code. Use `GetCurveWeight(grip)` to check how much of the result came from clips that contain the curve. A weight of zero lets you apply your own fallback value.

Use `SetTrigger` to request an action and `ResetTrigger` to cancel a pending request. If game code controls the timing, use `AnimationActionHandles` and `SetAction`. Supply the action kind, variant, sequence number, and normalized time. Increase the sequence number when repeating the same action.

## Set up a character

On the **Animator**, set `SkeletonAsset`, `GraphAsset`, and `ClipSetAsset`. Renderers that share a skeleton should use the same animator. Without a graph, the character stays in the bind pose.

- **Change equipment.** Assign a different clip set with matching slot names. The new instance keeps the parameter values, current states, transitions, and playback progress. Get new handles from its program. Changing the graph or skeleton starts playback over.
- **Attach an object to a bone.** Use `ExposedBone` to make an entity follow a bone. It moves on the next animation update. To place it immediately, call `IAnimationService.PlaceSocket(world, socket)` after adding it.
- **Animate other properties.** Register a getter and setter with `AnimationPropertyBindings.Register<T>`. Bones without tracks keep their bind pose. Other transforms and properties without tracks keep their captured starting values.

### Culling

Choose **Animator.Culling** based on what needs to keep working while the character is off screen.

| Mode               | What keeps updating                                                                                                                  |
| ------------------ | ------------------------------------------------------------------------------------------------------------------------------------ |
| **AdvanceClock**   | Only time advances. Transitions, curves, and markers wait until the character is visible. This is the default.                       |
| **UpdateGameplay** | Transitions, curves, markers, and root motion continue. The engine skips bone poses. Use this when game code reads animation values. |
| **AlwaysAnimate**  | The full pose updates. Use this when game code needs bone positions, such as the tip of a moving weapon.                             |

Animations that drive entity transforms or component properties keep running off screen. An animator used by a **RootMotion** component also continues to update.

## Retargeting

Retargeting lets two humanoid characters share animations even when their bone names and proportions differ. For other skeletons, use clips made for that skeleton.

1. Select the source skeleton in **Assets**. In the **Asset Editor**, assign a bone to each required role.
2. Map the hips, spine, and head. On each side, map the upper arm, lower arm, hand, upper leg, lower leg, and foot.
3. Click **Apply** to reimport the model. Fix any errors listed in the editor, then repeat for the target skeleton.
4. Keep the source skeleton on the clip set. Assign the target skeleton to the character's Animator and preview the graph.

Each bone can have only one role. Keep the roles in order down the skeleton. For example, the hand must be below the lower arm. The editor saves the mapping in the model's `HumanoidRigs` import settings.

**If the arms or legs are always offset**, check that both skeletons use the same reference pose. A T-pose facing +Z is a common choice. The bind pose is the default. If a model uses an A-pose, you can supply a separate T-pose with `HumanoidRigAuthoring.SetDescription`. Bones left out of `ReferencePose` keep their bind transforms.

The graph blends the clips on the source skeleton first. It then transfers the rotation of each shared role relative to its reference pose. Hip movement scales with hip height, or leg length if needed. Other bones keep the target's proportions. Extra bones follow their parent. A bone between mapped roles keeps its reference rotation.

A bone mask from another humanoid maps by role, then by name for bones without a role. **Include descendants** follows the clip set's skeleton. Curves, markers, property values, and other animated transforms pass through unchanged.

## Root motion

Use root motion when the clip should move or turn the character. For example, a lunge can move the character forward by the distance recorded in the animation.

Add **RootMotion** to the entity that should move, usually the one with the character controller. It looks for an Animator on that entity first, then on its children.

| Mode       | What it does                                                                                                  |
| ---------- | ------------------------------------------------------------------------------------------------------------- |
| **Apply**  | Turns and moves the character automatically. Uses the character controller when present. This is the default. |
| **Manual** | Stores the movement in `RootMotion.Delta` for game code to apply.                                             |

Root motion uses the character's facing direction and scale. It does not add gravity. Avoid applying the same movement in both the component and game code.

### Root motion curves

| Curve                  | Meaning                                                                  |
| ---------------------- | ------------------------------------------------------------------------ |
| `RootMotion.VelocityX` | Sideways speed in metres per second                                      |
| `RootMotion.VelocityY` | Vertical speed in metres per second                                      |
| `RootMotion.VelocityZ` | Forward speed in metres per second, with +Z forward                      |
| `RootMotion.YawRate`   | Turn speed in degrees per second around +Y. Positive turns +Z toward +X. |

The engine adds up the movement over the part of each clip that played. Use **Step** curves with each frame's average velocity to reproduce recorded movement. The result in `AnimationGraphInstance.RootMotion` contains translation in metres and yaw in radians. Seeking adds no movement. `AdvanceClock` clears the delta.

Blends weight movement by each clip's contribution. During a transition, the old pose stays still while the new state's movement fades in. A masked blend uses the mask weight at the hips, or the first bone on a generic rig. This lets a walking character swing a weapon without changing stride. Retargeting scales translation by `Program.RootMotionScale` and leaves turning unchanged.

### Mix animation with gameplay movement

To use gameplay movement for walking and root motion for attacks, choose **Manual**. Add a curve called `RootMotion` that is zero while walking and one during the attack. Game code reads this optional curve to decide how much movement to take from the clip.

```csharp
var program = animator.Instance!.Program;
var hasFlag = program.TryGetCurve(RootMotionCurves.Enabled, out var flag);

var rootMotion = world.GetComponent<RootMotion>(player);
var follow = hasFlag ? animator.Instance.GetCurve(flag) : 0.0f;
var animated = RootMotion.ToWorld(world, player, rootMotion.Delta);
var motion = Vector3.Lerp(ownVelocity * deltaTime, animated, follow);
motion += Vector3.UnitY * verticalSpeed * deltaTime;
characterControllers.Move(world, player, motion, deltaTime);
```

If the clip turns, apply `rootMotion.Delta.Yaw * follow` as well. `RootMotionSystem` runs after `AnimationSystem`, so the delta is ready for gameplay systems in the same frame.

## Files and imports

| File              | Contents                                                             |
| ----------------- | -------------------------------------------------------------------- |
| `.animgraph.json` | Nodes, connections, parameters, active output, and canvas layout     |
| `.anim.json`      | An editable clip with bone keys, curves, and markers                 |
| `.data.json`      | An `AnimationSet` with clip slots or a `BoneMask` with bone weights  |
| Model `.meta`     | Import settings, including curves and markers for each imported clip |

Keep source files under `Assets`. The editor tracks references by ID and rebuilds the imported files in `Library`. Rename a graph in **Assets** to change its name in the toolbar.

For an FBX containing only animation, choose **Animation skeleton** in the model importer and reimport. The importer checks bone names, parent relationships, fixed joint offsets, and units. It uses the target skeleton's bind pose. The first frame of the animation can be a different pose.

# 

## Frame order and scheduling

Set parameters before animation runs. The graph evaluates a shared node once per update. It applies the final pose and updates sockets before transforms reach the renderer. Interrupted transitions start from the current blended pose. States stop sending markers when the graph leaves them.

`AdvanceClock` separates playback time from pose sampling with `EvaluatePose`. The renderer skips skinning and ray tracing geometry updates when the pose stays the same. For rendering comparisons, set `WOLF_FORCE_SKINNING_UPDATES=1` to force updates.
