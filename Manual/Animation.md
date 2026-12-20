# Animation graphs

Every animator evaluates a graph, including ordinary single-clip playback. Gameplay C# owns movement, facing, action selection, damage timing and projectile creation. Graphs compose presentation poses; they cannot call gameplay code.

## Authoritative assets

| Source | Purpose |
| --- | --- |
| `.animgraph.json` | Typed parameters, pose nodes, constrained state machines, output and separate canvas layout. |
| `.anim.json` | An authored clip: skeleton reference, frame rate, length, loop flag, bone keys on whole frames, named scalar curves and timed presentation markers. Imports to the same runtime clip as an FBX take. |
| `.data.json` (AnimationSet) | Rig reference and named clip slots, each containing a clip reference and playback-speed multiplier. |
| `.data.json` (BoneMask) | Rig reference and weighted bones, optionally including descendants. |

These files live under `Assets`. References use persistent metadata GUIDs. The asset pipeline records dependencies and produces Library artifacts. Edit curves and markers in the Timeline. Authored clips store them in `.anim.json`. Imported takes store them in their source `.meta` import settings under `AnimationClips`, keyed by the persistent sub-asset key (for example `animation:0`). Both compile into `AnimationClip`, so FBX reimport replaces motion keys while preserving annotations. Playback speed belongs to each set slot and multiplies the graph node speed. Skeletal keys of imported clips are read-only. Author or edit skeletal keys in an `.anim.json` clip with the clip editor.

For animation-only FBXs, set **Animation skeleton** in the model importer before reimporting. Binding validates joint names, ancestry, invariant joint offsets and units against the target. The target rig supplies the bind pose; the animation-only export's first animated frame is not treated as a new bind pose. Genuine entity-transform channels remain entity channels. Explicit ignored-channel settings handle known export defects and should be used narrowly. Imported skinned meshes preserve their full bind transform into rig coordinates. Rendering converts the shared rig palette into each mesh's bind coordinates for current and previous poses; sockets continue using rig coordinates.

## Migration

Opening a project upgrades version 1 and 2 animation sets to version 3. Each sequence reference becomes an inline `{ Clip, PlaybackSpeed }` entry. Set asset IDs and slot names are preserved, so scenes, prefabs and graphs keep their references. Curves and markers move into the referenced authored clip or imported take's source metadata. When wrappers attached different timelines to the same imported take, migration creates additional clip sub-assets in that source, preserving the original motion keys and each timeline without standalone wrapper files. These definitions live in `AnimationClipVariants` in the same import settings. The obsolete sequence files and their metadata are removed after the new sources are written. Legacy standalone `.animset.json` and `.animclip.json` sources are supported too.

Migration checks all sources before writing and refuses missing sequence references, missing annotated clip sources, or different timelines attached to the same authored clip (duplicate that authored clip first). Fix those conflicts before reopening; it never silently chooses one timeline. Reopening an already upgraded project makes no further source changes.

## Components and gameplay API

`Animator` has `SkeletonAsset`, `GraphAsset` and `ClipSetAsset`. An unassigned graph displays the bind pose. All renderers sharing a rig reference one animator. Bones stay in flat arrays; `ExposedBone` provides opt-in entity sockets for equipment. A socket follows its bone from the next evaluation; call `IAnimationService.PlaceSocket(world, socket)` after adding one to place it, and what it holds, right away. Take `IAnimationService` as a constructor parameter of the system that adds the socket.

Resolve typed handles when the graph instance changes, then reuse them:

```csharp
var instance = animator.Instance;
var speed = instance.Program.GetParameter("Speed", AnimationParameterType.Float);
var dead = instance.Program.GetParameter("Dead", AnimationParameterType.Bool);
// In gameplay updates:
instance.SetFloat(speed, actualMovementSpeed);
instance.SetBool(dead, isDead);
```

A trigger parameter is a one-shot request: `SetTrigger` sets it, and it stays set until a state machine transition whose conditions test it fires, which clears it. `ResetTrigger` withdraws it. Only transition conditions can test triggers.

Assigning another `ClipSetAsset` gives the character other clips for the same graph, such as those of the weapon it draws. It gets a new instance, which carries on where the last one was: parameters, states, transitions under way, and how far along each clip was. Resolve the handles again, since they belong to the instance's program. Assigning another graph or skeleton starts over.

Use `AnimationActionHandles` and `SetAction` for externally timed actions. The input contains integer kind, variant and sequence ID plus normalized time. Increment the sequence for another occurrence of the same action. Animation follows gameplay's phase; presentation markers do not confer damage or projectile authority. Consume `Markers` after evaluation and before the next evaluation replaces the queue. Resolve a curve handle with `Program.GetCurve` and read it with `GetCurve` (see Gameplay curves and markers).

Graph nodes include bind pose, clip, two-pose blend, integer/bool selection, synchronized 1D locomotion, synchronized 2D blend, state machine, weighted bone-mask blend, scalar-curve remap and output. State inputs are pose subgraphs; transitions use typed parameter comparisons and clip progress. Authored node speed multiplies clip-wrapper playback speed. Looping, start time and restart policy belong to clip nodes. Non-looping clips hold the final pose.

Locomotion thresholds represent actual movement speeds. Walk and run share normalized phase and adjust playback frequency with measured speed. Use in-place assets and inspect displacement rather than relying on filenames. Set the node's **Phase rate** to **Blend clip lengths** (`AnimationSyncRate.BlendedLength`) to time the blend by its clips instead: the clips still share a phase, but it advances over their blend-weighted average length whatever the parameter, thresholds are plain blend positions that may be negative, and a clip that does not loop holds its last pose. A **2D blend** places its clips at points on a plane spanned by two float parameters, such as sideways and forward speed for strafing, and weights them by gradient band interpolation, from Rune Skovbo Johansen's 2009 thesis "Automated Semi-Procedural Animation for Character Locomotion". Its clips share a phase over their blend-weighted average length, like **Blend clip lengths**. Clip sets substitute slots within a compatible rig family, or between humanoid skeletons through retargeting; missing slots or incompatible rigs produce diagnostics before playback.

Bone channels default to bind pose. Entity-transform and scalar-property channels default to captured target values. Channels blend by binding identity, independent of imported track order. Extend `AnimationPropertyBindings.Register<T>` with typed component getters/setters for additional property targets; unresolved targets report diagnostics.

## Gameplay curves and markers

Clips can carry gameplay flags as well as poses: a curve says what holds while the clip plays (can the character walk, is a combo window open), and a marker says what happens at a moment (a hit lands, a sound plays). Gameplay reads both after each evaluation.

### Curves

`Program.GetCurve(name)` resolves a handle and `GetCurve(handle)` reads the blended value. A curve a clip does not have samples as 0, so name a flag so that 0 is its neutral value: `BlockWalk`, not `CanWalk`. A curve then falls back to neutral as its clip blends out, with no reset code and no way to stay latched after a transition the clip missed.

`GetCurveWeight(handle)` gives how much of the value comes from clips that have the curve, from 0 to 1. A flag whose neutral value is not 0 can use it, for example `weight > 0 ? value : defaultValue`. There is deliberately no per-curve default value: one would have to be agreed by every clip and graph that uses the name, and 0 with a weight covers the same cases without that.

Where two poses meet, a Blend or Mask Blend node combines each curve by its **Curve blend** mode (`AnimationNode.CurveBlend`), and **Curve overrides** (`CurveBlendOverrides`) set another mode for named curves:

| Mode | What it does |
| --- | --- |
| Blend by weight (`BlendByWeight`, the default) | Lerps between the two inputs. A side without the curve counts as 0, so a full-weight layer without the curve clears it. |
| Use base when missing (`UseBaseWhenMissing`) | Blends by the overlay's presence: a layer without the curve keeps the base's value, a layer with it blends in by its weight. Suits layers that animate only some curves. |
| Override (`Override`) | The overlay replaces the base by its presence times the blend weight. |
| Max (`Max`) | The larger of the two where the overlay has the curve, else the base. For flags that any layer may raise. |

Within a state machine the outgoing and incoming states blend by weight, so a flag eases out over a transition just as the pose does. Step curves (constant interpolation) keep their value between keys, which suits windows such as a combo window that opens and closes at set times.

### Markers

`instance.Markers` lists the markers the last evaluation crossed, as `AnimationPresentationMarker`s. Each has its name, the node and clip time it came from, a sequence number, the weight it fired at and the clip's payload: `IntValue`, `FloatValue` and `StringValue`. The weight is the share the marker's clip had of its blend; for a state fading in it is the share faded in so far, so an attack whose hit lands early in a transition reports that.

A marker's `MinimumWeight` (0 to 1, set in the Clip Inspector) silences it below that weight: a footstep from a clip at 10% of a locomotion blend can stay quiet while the clip at 90% sounds. A marker with a minimum weight of 0 fires whenever its clip has any weight.

```csharp
var walk = instance.Program.GetCurve("BlockWalk");
var window = instance.Program.GetCurve("ComboWindow");
// After the animation system has run:
var canWalk = instance.GetCurve(walk) < 0.5f;
var comboOpen = instance.GetCurve(window) > 0.5f;
foreach (var marker in instance.Markers)
{
	if (marker.Name == "Hit")
	{
		DealDamage(combo: marker.IntValue);
	}
}
```

### Culling

`Animator.Culling` (`AnimatorCullingMode`) chooses what an animator does while visibility culling stops it from posing its bones:

- **Advance clock** (`AdvanceClock`, the default): time moves on, and transitions, curves and markers wait until it is visible again. Use it for animators that only present.
- **Update gameplay** (`UpdateGameplay`): time moves on and the animator still evaluates its transitions, curves, markers and root motion every frame, without sampling or blending bones (`EvaluateGameplay`). Use it for characters whose gameplay reads curves or markers, so a character off screen still finishes its attack and lands its hit. When it comes back into view it poses at once and delivers only markers it has not delivered.
- **Always animate** (`AlwaysAnimate`): never culled. Use it when something reads the bones themselves, such as weapon sweeps traced against the pose.

Animators whose clips drive entity transforms or component properties are never culled, since what they drive is visible on its own.

## Retargeting

Clips, clip sets and bone masks made for one humanoid skeleton play on another, whatever their bone names, proportions and bone orientations. Generic rigs are not retargeted; bake their clips per rig.

### Describing a humanoid

A skeleton is a humanoid when it maps at least the required roles to its bones. Roles are the humanoid role names (`HumanoidBone`), covering the torso, neck and head, and per side the arm, leg and finger bones. The required roles are the hips, spine and head and, on both sides, the upper arm, lower arm, hand, upper leg, lower leg and foot. Each bone plays at most one role, and a role's bone must lie below the bone of its nearest mapped parent role.

Select a skeleton in Assets to edit its mapping in the Asset Editor: pick a bone per role, then **Apply**. The mapping is stored in the model's import settings under `HumanoidRigs`, keyed by the skeleton sub-asset (`skeleton:0`), so it survives reimport, and applying reimports the model. An incomplete or invalid mapping is kept and its problems are listed, but the skeleton is not a humanoid until they are fixed. Importers fill it with `HumanoidRigAuthoring.SetMapping`. At runtime `Skeleton.Humanoid` gives the bone per role.

Retargeting carries each role's rotation away from the source's reference pose onto the target's reference pose, so both skeletons' reference poses should be the same pose, normally a T-pose facing +Z. A difference between them shows as a constant offset. By default the bind pose is the reference pose. A skeleton bound in another pose, such as an A-pose, or taken from a prefab saved mid-animation, needs its T-pose as the reference pose: `HumanoidRigAuthoring.SetDescription` stores one as a local transform by bone name under the rig's `ReferencePose` in `HumanoidRigs`, bones left out keep their bind transform, and at runtime it is `HumanoidRig.ReferencePoseLocal`.

### Playback

When an animator's clip set names another skeleton and both are humanoid, the graph compiles against the clip set's skeleton: clips bind to its bones by name and are sampled and blended there. Each evaluation then retargets the output once onto the animator's skeleton:

- Every role both skeletons map takes the source bone's model-space rotation away from its reference pose, applied to the target bone's reference orientation; local rotations follow down the target's hierarchy, so bone axis conventions do not matter.
- The hips move by the source's hips displacement from its reference pose, scaled by the ratio of the hips heights in the reference poses, or of the leg lengths when a hips height is not positive, and placed from where the target's hips are in its reference pose. Other bones keep the target's bind position and scale, so the target keeps its proportions.
- Target bones without a shared role follow their parent. One with a shared role below it, such as the ankle of a digitigrade leg, holds its reference rotation; the rest, such as props, twist bones and tails, keep their bind pose. Source bones without one are dropped.
- Other animated transforms, property values, curves and markers pass through unchanged.

A clip set for the animator's own skeleton takes the ordinary path, without retargeting. A clip set for another skeleton is refused with a diagnostic unless both are humanoid. The transfer is built once per pair of skeletons (`HumanoidRetarget.Get`); evaluation costs one pass over the mapped bones and their ancestors and does not allocate.

A bone mask for the clip set's skeleton applies as authored. A mask for another humanoid skeleton, such as the animator's own, maps each bone through its role, or by name for a bone without one, and includes children along the clip set skeleton's hierarchy. Bones with no counterpart are left out.

Root-motion curves are in the clip set skeleton's units and pass through unscaled. The root motion an instance integrates from them (see Root motion) is scaled by `Program.RootMotionScale`, which is 1 without retargeting; turning needs no scaling.

## Root motion

Clips carry root motion as four curves, named in `RootMotionCurves`: `RootMotion.VelocityX`, `VelocityY` and `VelocityZ` in metres per second in the character's frame (+Z is the way it faces), and `RootMotion.YawRate` in degrees per second about +Y, positive turning +Z towards +X. Step curves holding each baked frame's average velocity reproduce baked root motion. Some clips also carry a 0/1 curve named `RootMotion` (`RootMotionCurves.Enabled`) that says when gameplay should follow the clip; the engine does not read it.

After each evaluation `AnimationGraphInstance.RootMotion` holds how far the clips moved and turned the character: a `RootMotionDelta` with a translation in metres, in the character's frame as the evaluation started, and a yaw in radians. Each clip contributes the integral of its curves between the clip times it played, so the deltas summed over a clip equal its travel at any frame rate, a looping clip wraps, and a clip that does not loop stops moving at its end. Contributions are weighted by each clip's share of the output:

- blends, locomotion and 2D blend nodes weight by their blend;
- a state machine transition fades the new state's motion in as its pose fades in, since the pose it leaves is held still;
- a masked blend takes its overlay's motion by the mask's weight on the hips (a rig that is not humanoid: its first bone), so an upper-body layer leaves root motion to the layer below.

A `Seek` moves nothing, and `AdvanceClock` clears the delta. Retargeted programs scale the translation by `Program.RootMotionScale`.

### Applying it

Add a `RootMotion` component to the entity that should move, normally the character's root with its `CharacterController`. It reads the `Animator` on the same entity, or else the first one below it. Root motion is in that entity's frame, so it moves the way the entity faces and is scaled by the entity's scale. `RootMotionSystem` runs right after `AnimationSystem` in the editor's Play mode and in `RuntimeHost`. Each frame it:

- stores the delta it took in `RootMotion.Delta`, once per evaluation;
- with `Mode` `Apply` (the default), turns the entity by the yaw and then moves it by the translation, the way `ICharacterControllerService.Move` does when the entity has a character controller, otherwise by its local position;
- with `Mode` `Manual`, moves nothing, leaving it to gameplay.

An animator a `RootMotion` reads keeps evaluating while it is off screen, so a character mid-attack behind the camera still moves. Root motion adds no gravity.

### Mixing it with gameplay movement

A common setup drives locomotion from gameplay and takes root motion only while an attack's `RootMotion` curve is 1. Use `Manual` mode and blend the two into one move. Gameplay systems run after `RootMotionSystem`, so `Delta` is this frame's:

```csharp
var program = animator.Instance!.Program;
var hasFlag = program.TryGetCurve(RootMotionCurves.Enabled, out var rootMotionFlag);

// Each frame:
var rootMotion = world.GetComponent<RootMotion>(player);
var follow = hasFlag ? animator.Instance!.GetCurve(rootMotionFlag) : 0.0f;
var animated = RootMotion.ToWorld(world, player, rootMotion.Delta);
var motion = Vector3.Lerp(ownVelocity * deltaTime, animated, follow) + Vector3.UnitY * verticalSpeed * deltaTime;
characterControllers.Move(world, player, motion, deltaTime);
// Turn by rootMotion.Delta.Yaw * follow as well, if the clip turns.
```

## Animate workspace: the clip editor

The **Animate** workspace edits skeletal keys with forward kinematics. Its panels are **Clip Viewport**, **Bones**, **Clip Inspector** and **Timeline**; they share one open clip, one selected bone and one playhead.

Open a clip with **Open in Animate** in the Asset Editor, or by selecting a clip in an Assets panel while Animate is showing. Authored `.anim.json` clips are editable. Imported clips open read-only; use **Duplicate as Editable Clip** to copy one into an `.anim.json` next to its source. Tracks whose keys all sit on frames and interpolate linearly or in steps are copied as they are. Any other track is resampled to a linear key on every frame, so mocap duplicates are dense.

Create a clip with **Create > Animation Clip** in Assets, or **New Clip...** in the Clip Inspector. A clip is bound to a skeleton, which decides the bones shown; pick it in the Clip Inspector. Selecting a skeleton or model before creating a clip in Assets pre-selects its skeleton. The preview model defaults to the model imported with the skeleton; choose another model or prefab in the inspector. The clip editor does not retarget: tracks bind by bone name, so preview on a model of the clip's skeleton. To see a clip on another humanoid, play it through a graph (see Retargeting).

Clips store keys on whole frames, interpolate linearly (normalized lerp for rotation) and hold one key per bone per frame covering position, rotation and scale. Untracked bones keep their bind pose. Property tracks round-trip unchanged but are not edited here.

### Posing and keying

- Click a joint or bone in the viewport, or a bone in Bones or Timeline, to select it. A bone segment selects the bone it ends at.
- The gizmo moves, rotates and scales the selected bone (**W**, **E**, **R**), in local space by default. The Clip Inspector edits the same local transform as position, Euler degrees and scale.
- With **Auto Key** off, an edit is unkeyed: the bone shows orange, and moving the playhead or playing discards the edit. **Set Key** (**K**) keys the bone's current transform on the current frame.
- With **Auto Key** on, every edit writes a key. A gizmo drag or one field interaction is a single undo step.
- The viewport orbits with the right mouse button, pans with the middle button, zooms with the wheel and frames the selection with **F**.

### Timeline

The transport plays, pauses, steps and scrubs. **Space** plays or pauses, the arrow keys step a frame, and **Home** and **End** jump to the ends whenever a clip panel has focus. The ruler scrubs. Frame rate, length and loop are set in the Clip Inspector. Changing the frame rate keeps keys at the same time and snaps them to the new frames. Shortening the clip asks before deleting keys past the new end.

The dopesheet lists a **Summary** row and the skeleton hierarchy. A folded bone shows its subtree's keys on one row, and **Keyed only** hides bones with no keys below them. A diamond on the Summary or a folded row stands for every key on that frame beneath it.

- Click a diamond to select it. **Shift** adds and **Ctrl**/**Cmd** toggles. Drag across empty space to box-select.
- Drag the selection to move it. Hold **Ctrl**/**Cmd** while dragging to copy it instead. Keys cannot be moved past either end of the clip.
- **Delete** removes the selected keys. **Ctrl**/**Cmd**+**D** copies them so the first lands on the playhead, or straight after the selection when the playhead is already on its first key.
- **Ctrl**/**Cmd** + wheel zooms the timeline, **Shift** + wheel pans it, and **Fit** shows the whole clip.

### Markers and curves

The **Dopesheet** and **Curves** views share the same ruler, playhead and marker row. You can edit annotations on authored clips and imported takes, even without a skeleton.

- Double-click an empty spot in the **Markers** row to add a marker there, or click **+** beside the row to add one at the playhead. Drag to retime it. Use the dropdown to select overlapping markers.
- Switch to **Curves** and pick a track on the left or click **+ Curve**. Double-click the graph to place a key at a time and value. **+ Key** samples the curve at the playhead. Drag a diamond to edit it. Hold **Shift** to constrain the drag to one axis.
- Horizontal drags snap to frames. Hold **Alt** for subframe timing. Select a key or marker to jump to its nearest frame. **Delete** removes the selected key or marker. Each drag is one undo step.
- The **Clip Inspector** shows the selection's exact time in seconds and its frame position. Edit marker names, payloads and minimum weight there. For curves, choose Step, Linear or Cubic interpolation. Cubic keys have draggable tangent handles and numeric slopes in units per second. Select the track name to rename or remove the whole curve.
- Click **Done** or select a bone to return to the clip and bone settings.

### Saving and undo

The clip editor keeps its own undo history. While one of its panels has keyboard focus, **Ctrl**/**Cmd**+**Z**, redo, **Ctrl**/**Cmd**+**S**, **Delete** and **Ctrl**/**Cmd**+**D** act on the clip and never on the scene. Saving writes the `.anim.json` and reimports it, so scenes using the clip update. Opening another clip or closing this one asks to save, discard or cancel when there are unsaved edits. Unsaved edits survive switching workspaces, but not quitting the editor.

## Animation Graph workspace

Open a graph from Assets to use the **Animation Graph** workspace (called **Animation** before the clip editor existed; an unrenamed workspace is renamed once). Edit clip sets, clip metadata and bone masks as DataAssets in the **Asset Editor**. The default workspace contains only the Animation window. Existing customized layouts and the active workspace are preserved; the former four-panel default is migrated. Rename/delete/save workspaces normally.

The Animation window has draggable dividers between graph and preview and between canvas and node inspector. The graph starts with most of the space. The Animation window provides a node canvas with middle-button pan, wheel zoom, node dragging, right-click creation/deletion menus and pose connections. The graph name follows the source filename; rename it in Assets. Connect an output button to a pose-input button, or choose inputs in the selected-node inspector. State-machine inputs can be inspected as subgraphs. Undo/redo preserves node IDs and layout. Save writes authoritative JSON through the normal asset refresh path.

Select a preview model or curated prefab and a clip set. The isolated preview uses the runtime evaluator with play/stop, step, speed and scrub controls, parameter editing and evaluation inspection. Scrubbing emits no markers. Invalid edits retain the last valid compiled preview and show a diagnostic. Hidden previews stop advancing and submitting render views. Closing the project/window releases the preview view and retires its private deformed geometry. Scene animators can be inspected read-only.

## Frame order and scheduling

Gameplay writes inputs, animation samples once per shared subgraph, resolved outputs/sockets are applied, transforms propagate, then rendering snapshots the result. `AdvanceClock` and `EvaluatePose` separate logical time from pose sampling for later crowd scheduling. Marker intervals account for skipped samples and loop boundaries. Exited state branches stop delivering markers; interrupted transitions capture their current blended pose.

Pose generations increment only when skeletal matrices change. Skinning dispatches and skinned BLAS updates stop for unchanged poses; rendered-pose history still settles motion vectors after a change. Set `WOLF_FORCE_SKINNING_UPDATES=1` or use the automation reference toggle to compare against unconditional deformation.

## Legacy conversion

Run the one-time migration before opening legacy scenes/prefabs:

```sh
dotnet WolfEngine.Editor/bin/Debug/netcoreapp10.0/WolfEngine.Editor.dll --migrate-animation /absolute/project/path
```

It creates ordinary single-clip graph/set/wrapper assets under `Assets/Animation/Migrated`, preserves prior loop/speed/time/playback settings, and replaces legacy Animator fields. The conversion is idempotent. The POC runtime interface and public direct-clip playback path have been removed; a test-only sampler verifies equivalent single-clip output.

IK and additive poses are future work. Clip editing has no curve editor, tangents, mirroring, copy/paste between bones, multi-bone posing or onion skinning yet.
