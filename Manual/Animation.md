# Animation

WolfEngine uses **animation clips** to store movements and an **animation graph** to decide how to play them. A clip can also contain curves that change over time and markers that identify moments such as a foot touching the ground.

The character's **Animator** connects the graph to a skeleton and a **clip set**. The clip set assigns animations to names such as `Idle`, `Walk`, and `Run`. This lets characters share a graph while using different animations.

For example, game code passes the character's speed to the graph. As the character speeds up, the graph blends from idle to walking and then to running. The Animator applies the resulting pose to the skeleton.

## Guides

- [Animation clip editor](AnimationClipEditor.md) covers posing bones, moving keys, and editing curves and markers in **Animate**.
- [Animation graphs](AnimationGraphs.md) covers setting up clip sets, connecting nodes, and previewing how a character responds to gameplay.
- [Retargeting](Retargeting.md) explains how to play the same clips on characters with different humanoid skeletons.
- [Root motion](RootMotion.md) shows how to move and turn a character using animation curves.
