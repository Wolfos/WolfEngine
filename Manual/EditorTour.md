# 3. Explore the editor

[Previous · Create a project](FirstProject.md)

Choose the **Scene** workspace at the top of the editor. Choose **File > New Scene** to start with an empty hierarchy. If you're working in another scene, save any changes you want to keep first.

![An empty Scene workspace with Entities on the left, the viewport in the middle and Components on the right.](images/getting-started/empty.png)

The black viewport is expected. You're looking at a scene without a light or any objects.

## Find the tools

A **workspace** is a layout of windows for a particular task. Switching between **Scene** and **Assets** keeps your scene open. The **Window** menu brings back a panel you've closed.

| In Unity | In WolfEngine | Use it to |
| --- | --- | --- |
| Hierarchy | Entities | Select and organize the objects in the scene. WolfEngine calls each one an *entity*. |
| Inspector | Components | Edit the selected entity's name, transform and other data. |
| Project | Assets | Browse files in your project and the engine's built-in content. Select an asset to inspect it in Asset Editor. |
| Scene and Game | Scene viewport | Work through the editor camera, then switch to the game camera with Play. |
| Console | Log | Read messages and errors. The adjacent Console tab accepts commands. Try `help`. |

## Create a light and a paddle

1. Right-click the empty area of **Entities**. Choose **Create > Directional Light**. Select the new entity and type `Sun` into the name field at the top of **Components**.
2. In **Transform**, set **Local position** to `(-4, 3, 0)` and **Rotation**, which is in degrees, to `(35, -40, 0)`. The numbers are X, Y and Z in that order. Rotation sets the light direction. Position keeps the light icon away from the action.
3. Right-click empty space in **Entities** again and choose **Create > Cube**. Name it `Paddle`.

![The Create submenu in Entities offers Entity, Point Light, Directional Light, Cube and Sphere.](images/getting-started/create.png)

4. Select **Paddle**. Set **Local position** to `(0, -2.5, 0)` and **Local scale** to `(2, 0.4, 0.6)`. Leave rotation at zero. The cube is now a wide, shallow block.
5. Try dragging the red arrow in the viewport. It moves the paddle along X. Press **Ctrl+Z** on Windows or **Cmd+Z** on Mac to undo the move. Check that X is back at zero.

![The selected Paddle with its Transform and MeshRenderer. The ball, board and camera are added in the next chapter.](images/getting-started/paddle.png)

The **MeshRenderer** tells WolfEngine which mesh and material to draw. Keep the built-in cube and default material.

## Move around the scene

Hold the **right mouse button** inside the viewport. Move the mouse to look around. While holding the button, use **W/S** to travel forward and back, **A/D** to move sideways and **Q/E** to move down and up. Hold **Left Shift** for a speed boost. Release the mouse button to work with the panels again.

Move until you can see your paddle. Flying the editor camera leaves the paddle's transform unchanged. In the next chapter you'll give the player a fixed view.

**Next** · [Finish the arena and save the scene](FirstScene.md)
