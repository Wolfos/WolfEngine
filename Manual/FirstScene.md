# 4. Set up the scene

[Previous · Explore the editor](EditorTour.md)

Keep the Sun and Paddle you made in the Scene workspace. Add three more entities from the **Create** menu in **Entities**. Right-click the empty area each time so all five objects are at the root of the scene.

## Lay out the arena

Create a **Sphere** called `Ball`, an **Entity** called `Camera` and another **Cube** called `Board`. Use the name field and **Transform** in **Components**. Here's the complete scene for comparison.

| Name | Create | Local position (X, Y, Z) | Rotation in degrees (X, Y, Z) | Local scale (X, Y, Z) |
| --- | --- | --- | --- | --- |
| Sun | Directional Light | −4, 3, 0 | 35, −40, 0 | 1, 1, 1 |
| Paddle | Cube | 0, −2.5, 0 | 0, 0, 0 | 2, 0.4, 0.6 |
| Ball | Sphere | 2, 2.5, 0 | 0, 0, 0 | 0.7, 0.7, 0.7 |
| Camera | Entity | 0, 0, −6 | 0, 0, 0 | 1, 1, 1 |
| Board | Cube | 0, −3.2, 0 | 0, 0, 0 | 10, 0.25, 2 |

The ball and paddle share the same Z coordinate. Positive X goes right and positive Y goes up in the player's view. The Board marks the bottom of the play area and catches shadows. All the movement rules will live in C#.

## Give the player a camera

Select **Camera** and choose **Add Component** at the bottom of **Components**. Search for **Camera** and select it. Naming the entity alone leaves it empty. Check that you now see a separate **Camera** section with **Fov** set to **70**.

![The Camera entity at Z −6 with a Camera component. The white lines outline the camera's field of view.](images/getting-started/camera.png)

With no rotation, the camera looks along positive Z from six units behind the action. The editor camera is still free to move. Choose **Window > Components** if you closed the panel.

## Save and find Arena

1. In **Scene**, press **Ctrl+S** on Windows or **Cmd+S** on Mac.
2. In **Save New Scene**, choose the **Assets/Scenes** folder inside Catch. Create **Scenes** if needed. Enter `Arena` and save. WolfEngine creates a folder for the scene and its cell files. A cell holds the entities in part of a scene.
3. Switch to **Assets**. Open **Scenes**, then **Arena**. The scene file on disk is `Assets/Scenes/Arena/Arena.scene.json`. Keep the whole folder together, including the global cell and metadata.

![The Assets workspace showing the project Scenes folder and the separate Engine Content tree.](images/getting-started/assets.png)

## Test the shot

Return to **Scene**. Fly off to one side with the editor camera. Press the triangular **Play** button at the top left. The view should snap to the front, with the ball above and to the right of the paddle. Everything stays still until chapter 5.

![Play mode with the camera facing the arena. The ball starts on the right, and the paddle is centered above the board.](images/getting-started/play.png)

Press **Pause** to inspect the running scene through the editor camera. Resume to see the player view again. Press the square **Stop** button to return to editing. Play uses a temporary copy of your scene. Changes you make to that copy disappear when you stop.

**If Play keeps your editor view**, check that the Camera entity is enabled, has an enabled Camera component and sits at Z = −6. Play can fall back to the editor camera. The desktop game needs an active scene camera to run.

**Next** · [Make the paddle move and the ball fall](FirstGameplay.md)
