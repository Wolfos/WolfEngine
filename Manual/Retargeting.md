# Retargeting

Retargeting lets you play the same animation on humanoid characters with different skeletons. For example, a knight and a guard can share a sword swing even if their arms have different lengths and their bones have different names.

The **source** skeleton is the one the clips were made for. The **target** skeleton belongs to the character that will play them. If both characters already use the same skeleton, you can share the clip set without mapping any bones.

## Map the bones

1. In **Assets**, select the source model. Under **Sub-assets**, select its skeleton. Find "Humanoid" in the **Asset Editor**.
2. Choose a bone for each role marked with an asterisk. For example, if the hip bone is named `Hips`, choose it for **Pelvis**.
3. Click **Apply**. The editor saves the mapping in the model's import settings and reimports the model.
4. Check the message above **Apply**. It should identify the skeleton as humanoid and show at least 15 mapped roles. Fix any errors and apply again.
5. Repeat these steps for the target skeleton.

![The Asset Editor confirms 15 mapped humanoid roles. Required roles have an asterisk and optional roles can be left empty.](images/animation/retargeting.png)

**Revert** discards changes you have made since the last time you applied the mapping. **Clear all** empties the fields. Click **Apply** to save that change.

### Required roles

| Body part      | Roles                                        |
| -------------- | -------------------------------------------- |
| Torso and head | `Pelvis`, `SpineLower`, `Head`               |
| Left arm       | `UpperArmLeft`, `ForearmLeft`, `HandLeft`    |
| Right arm      | `UpperArmRight`, `ForearmRight`, `HandRight` |
| Left leg       | `ThighLeft`, `CalfLeft`, `FootLeft`          |
| Right leg      | `ThighRight`, `CalfRight`, `FootRight`       |

Use each bone only once. Follow the order of the bones in the skeleton. For example, the hand must be below the forearm, but there can be other bones between them. Leave optional roles such as fingers empty if the skeleton has no matching bones.

## Play the clips on another character

For the sword swing example, the knight supplies the animation and the guard plays it.

1. Open the knight's **AnimationSet** in **Assets**. Keep **Skeleton** set to the knight's skeleton and assign the swing clip to the slot the graph uses.
2. Open the [animation graph](AnimationGraphs.md#preview-the-graph). In **Preview**, choose the guard under **Preview model / prefab** and the knight's set under **Preview clip set**.
3. Click **Play**. Check the guard's shoulders, hands, and feet as the swing plays.
4. To use the result in the scene, assign the guard's skeleton, the graph, and the knight's clip set to the guard's **Animator**.

The graph blends clips on the source skeleton first. It then transfers the rotation of each shared role to the target. The target keeps its own proportions. Hip movement scales with the characters' hip heights, or their leg lengths if either hip height is zero or negative.

## Check the result

- **The graph reports incompatible skeletons.** Check that both skeletons have valid humanoid mappings. For a skeleton that does not fit the humanoid roles, use clips made for that skeleton.
- **The arms or legs stay at the wrong angle.** Compare the reference poses. Both characters should start from the same pose, usually a T-pose facing +Z.
- **A bone does not move as expected.** Check its role on both skeletons. Extra bones follow their parents. An unmapped bone between two mapped bones keeps its reference rotation.

The reference pose is the starting pose used to measure rotations. By default, the engine uses the skeleton's bind pose. If a character was bound in an A-pose, editor tools can supply a T-pose with `HumanoidRigAuthoring.SetDescription`. Bones omitted from `ReferencePose` keep their bind transforms. The model stores the mapping and reference pose in `HumanoidRigs`.

## Bone masks and root motion

A [bone mask](AnimationGraphs.md#masked-blend) from another humanoid matches bones by role. For bones without a role, it uses the bone name. **Include descendants** follows the hierarchy of the clip set's skeleton.

Curves, markers, property values, and other animated transforms pass through unchanged. [Root motion](RootMotion.md) scales the distance travelled to suit the target character. The turn angle stays the same.
