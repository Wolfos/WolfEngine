# Animation clip editor

Use the **Animate** workspace to create or edit animation clips, animation curves or markers.

![The animation clip editor.](images/animation-clip-editor/animation-clip-editor.png)

## Open or create a clip

- **Open an existing clip.** In the **Assets** workspace, double-click the clip to open it in **Animate**. 
- **Create a clip.** Choose **Create > Animation Clip** in **Assets**, or click **New Clip...** in the **Clip Inspector**. Enter a name, choose a skeleton, and click **Create**. Selecting a model or skeleton in Assets first fills in the skeleton for you.

You can edit bone poses in an `.anim.json` clip. For a clip imported from a model, you can edit markers and curves directly. To change the bone poses, choose **Duplicate as Editable Clip**. This creates an `.anim.json` copy beside the source file. Some imported tracks need a key on every frame to preserve the motion.

The **Skeleton** field determines which bones appear in the **Bones** panel. The **Clip Viewport** normally shows the model that came with the skeleton. To preview another model or prefab, choose **Preview model** in the inspector. Use a model with the same skeleton. For a different humanoid skeleton, see [Retargeting](AnimationGraphs.md#retargeting).

## Set a pose on the timeline

The white line in the **Timeline** is the playhead. The number above it is the current frame. Drag along the ruler to preview the pose at different frames.

![Dopesheet with arm keys at frames 0, 12 and 30. The playhead and selected key are on frame 12.](images/animation-clip-editor/dopesheet.png)

To make a swing animation in a new clip, follow these steps.

1. In the **Clip Inspector**, set **FPS** to **30** and **Length (frames)** to **30**. Turn off **Auto Key**.
2. Choose **Dopesheet**. Move to frame 0, select the arm in **Bones** or the viewport, and press **K** to record its starting pose.
3. Move to frame 30 and press **K** again to record the same pose at the end.
4. Move to frame 12. Press **E** and drag the rotation control in the viewport until the arm reaches its target. You can also enter the rotation in degrees in the inspector.
5. Press **K** or click **Set Key** before moving the playhead. Press **Space** to play or pause.

Each diamond records the bone's position, rotation, and scale on one frame. The editor fills in the motion between keys. Bones without keys keep their original pose.

**Watch for orange bones.** With **Auto Key** off, orange means the pose has changed but has no saved key for that change. Moving to another frame or starting playback discards the change. Turn on **Auto Key** to record each edit automatically.

### Viewport controls

| Action                                   | Control                                                  |
| ---------------------------------------- | -------------------------------------------------------- |
| Move, rotate, or scale the selected bone | **W**, **E**, or **R**                                   |
| Center the view on the selection         | **F**                                                    |
| Orbit or pan                             | Drag with the right or middle mouse button, respectively |
| Zoom                                     | Mouse wheel                                              |

## Adjust the timing

Drag a diamond left or right to move a pose. To move several keys, drag a box around them or hold **Shift** while selecting them. Hold **Ctrl** (**Cmd** on Mac) and click to toggle a key in the selection.

The **Summary** row groups all keys on each frame. A collapsed bone row groups that bone and its children. Expand the row before dragging if you only want to move one bone. **Keyed only** hides branches that have no keys.

| Action                   | Control                                 |
| ------------------------ | --------------------------------------- |
| Step one frame           | **Left Arrow** or **Right Arrow**       |
| Jump to the start or end | **Home** or **End**                     |
| Zoom around the pointer  | **Ctrl** or **Cmd** + mouse wheel       |
| Pan along the timeline   | **Shift** + mouse wheel                 |
| Show the whole clip      | **Fit**                                 |
| Copy selected bone keys  | Hold **Ctrl** or **Cmd** while dragging |
| Delete the selection     | **Delete**                              |

To repeat a movement, select its keys, move the playhead to the start of the repeat, and press **Ctrl+D** or **Cmd+D**. If the playhead is on the first selected key, the copy starts just after the last selected key.

Use **Speed** to slow down the preview. Use **Loop** to repeat playback. Changing **FPS** moves bone keys to the nearest frames at the new rate. Shortening a clip can remove keys and markers beyond the new end. The editor asks before removing them.

## Markers

A marker names a moment in the clip. For example, game code can use a marker named `Hit` to play a sound when the swing connects.

1. Move to frame 12 and click **+** beside **Markers**. You can also double-click an empty spot in the marker row.
2. In the **Clip Inspector**, enter `Hit` as the **Marker name**. Check that **Seconds** reads **0.400**.
3. Drag the marker to change its timing. If markers overlap, use the **Markers** dropdown to select one.

![Hit selected in the marker row. The inspector shows 0.400 seconds, a minimum weight of 0.500 and an integer payload of 1.](images/animation-clip-editor/marker.png)

**Minimum weight** controls whether the marker fires when animations blend. At **0.5**, the swing must contribute at least half of the result. At **0**, any contribution is enough.

**Payload** fields carry optional information for game code. For example, an **Integer** of **1** could identify the first swing in a sequence. Leave these fields at their defaults if your code only uses the marker name.

## Edit a curve

A curve stores a number that changes over time. In this example, a curve named `Grip` rises from 0 to 1 as the hand closes, then falls back to 0. Your game decides how to use the value.

1. Choose **Curves** in the timeline and click **+ Curve**. Enter `Grip` under **Curve name** in the inspector.
2. Move to frame 0 and click **+ Key**. Set **Value** to **0**. Repeat at frame 30.
3. Move to frame 12, click **+ Key**, and set **Value** to **1**. The peak lines up with the `Hit` marker.
4. To match the example, add keys at frame 6 with value **0.3** and frame 21 with value **0.65**. Choose **Cubic** and drag the yellow handles to adjust the bends.

![Grip curve peaking at 1 on frame 12 directly below Hit. Yellow handles control the slope on either side of the selected key.](images/animation-clip-editor/curve.png)

Select a curve name on the left to show its graph. The ruler shows time and the scale on the right shows values. **+ Key** uses the curve's current value at the playhead. Double-click the graph to place a key at a specific time and value.

Drag a diamond horizontally to change its time or vertically to change its value. Hold **Shift** to limit the drag to one direction. Markers and curve keys snap to frames when dragged. Hold **Alt** to place them between frames, or enter an exact time in **Seconds**.

| Interpolation | What happens between keys                                                                                                                                       |
| ------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Step**      | The value stays fixed until the next key. Use it for an on/off switch.                                                                                          |
| **Linear**    | The value changes at a steady rate along a straight line.                                                                                                       |
| **Cubic**     | The curve bends according to the slope at each key. **In tangent** controls the approach and **Out tangent** controls the departure. Both use units per second. |

Press **Delete** to remove a selected curve key or marker. To remove an entire curve, select its name on the left and click **Remove curve**. Click **Done** or select a bone to return to the clip settings.

## Save and undo

Click inside an Animate panel so shortcuts apply to the clip. Press **Ctrl+Z** to undo or **Ctrl+S** to save. On Mac, use **Cmd** in place of **Ctrl**. A single undo reverses a whole drag.

An asterisk beside the clip name means there are unsaved changes. Save before quitting. The editor stores changes to an editable clip in its `.anim.json` file. For imported clips it stores curves and markers in the source file's `.meta` settings so they survive reimport.

For examples of how to read these values in game code, see [Gameplay curves and markers](AnimationGraphs.md#gameplay-curves-and-markers).
