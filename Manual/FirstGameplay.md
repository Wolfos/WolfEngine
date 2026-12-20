# 5. Write the gameplay

[Previous · Set up the scene](FirstScene.md)

Stop Play and open `Catch.sln` in your IDE. You'll make the paddle follow the keyboard and send the ball back to the top each time you catch it.

## Define two components

Select the **Paddle** cube in **Entities**. It already has two components you know. **Transform** stores its position, rotation and scale. **MeshRenderer** tells the engine what to draw. Neither tells the game how fast the paddle should move.

If you're coming from Unity, you might put a speed field and an `Update` method in the same `MonoBehaviour`. In WolfEngine, start with the data. A **component** belongs to an entity. A **system** reads that data and performs the movement.

In the **Catch.Gameplay** project, create `CatchComponents.cs` next to `GameplayBootstrap.cs`. Add these two component types.

```csharp
using WolfEngine.ECS;

namespace Catch.Gameplay;

public struct Paddle : IEntityComponent
{
    public float Speed;
}

public struct Ball : IEntityComponent { }
```

Both types are public C# structs that implement `IEntityComponent`. This makes them available in **Add Component** after you reload the gameplay code.

- **Paddle** has a public field called `Speed`. Each entity you add it to gets its own value. You can edit that value in **Components** and save it with the scene.
- **Ball** is a *marker component*. Its presence tells the system which sphere to move. A second sphere without this component could be part of the scenery. The system never needs to check either entity's name.

## Attach the components in the editor

Save `CatchComponents.cs`. Return to WolfEngine and click **Build and reload gameplay**, the circular arrow immediately to the left of Play. Wait for the build to finish. If it fails, open **Log** and fix the first compiler error before trying again.

![The circular arrow next to Play with the Build and reload gameplay tooltip.](images/getting-started/reload.png)

1. Select the **Paddle** cube. In **Components**, click **Add Component**, search for `Paddle` and select it.
2. Find the new **Paddle** section below **MeshRenderer**. Set **Speed** to **6**. That's six scene units per second. Leaving the field at its initial value of zero would keep the paddle still.
3. Select the **Ball** sphere and choose **Add Component > Ball**. You should see a **Ball** heading with no fields.
4. Save the scene with **Ctrl+S** or **Cmd+S**.

![The Paddle component below MeshRenderer with Speed set to 6.](images/getting-started/component.png)

Select the paddle again. **Speed** should still read **6**. If you press Play now, both objects will stay still. You've described them, but nothing reads those components yet. Stop Play before continuing.

## Write the system

Create `CatchSystem.cs` in the same folder. The system runs once per frame. Look for `world.View<Paddle, LocalTransform>()` below. It finds each enabled entity with both components enabled. The order inside the angle brackets determines what you get back. `player.First.Speed` reads the value you just set, and `player.Second.LocalPosition` reads the position you set in chapter 3.

```csharp
using WolfEngine.ECS;
using WolfEngine.Input;

namespace Catch.Gameplay;

public sealed class CatchSystem : IUpdate
{
    private bool left, right;
    private float fallSpeed = 2;

    public CatchSystem(IInputSystem input)
    {
        input.RegisterButton(
            new InputAction("Left", InputActionType.Button, [InputActionBinding.KeyA]),
            key => left = key.Value);
        input.RegisterButton(
            new InputAction("Right", InputActionType.Button, [InputActionBinding.KeyD]),
            key => right = key.Value);
    }

    public WorldTag GetTag() => WorldTag.Game;

    public void Update(float deltaTime, World world)
    {
        foreach (var player in world.View<Paddle, LocalTransform>())
        {
            var pad = player.Second.LocalPosition;
            int direction = (right ? 1 : 0) - (left ? 1 : 0);
            pad.X = Math.Clamp(pad.X + direction * player.First.Speed * deltaTime, -4f, 4f);
            world.SetLocalPosition(player.Entity, pad);

            foreach (var ball in world.View<Ball, LocalTransform>())
            {
                var pos = ball.Second.LocalPosition;
                float previousY = pos.Y;
                pos.Y -= fallSpeed * deltaTime;

                // Half the paddle height plus the ball radius.
                float contact = pad.Y + 0.2f + 0.35f;
                if (previousY > contact && pos.Y <= contact && MathF.Abs(pos.X - pad.X) <= 1)
                {
                    pos.X = -pos.X;
                    pos.Y = 2.5f;
                    fallSpeed = Math.Min(6f, fallSpeed + 0.5f);
                }
                else if (pos.Y < -3)
                {
                    pos.X = 2;
                    pos.Y = 2.5f;
                    fallSpeed = 2;
                }

                world.SetLocalPosition(ball.Entity, pos);
            }
        }
    }
}
```

### How the game works

- **Input.** Each callback remembers whether its key is held. D contributes +1 and A contributes −1. Holding both cancels the movement. Multiplying speed by the elapsed seconds, `deltaTime`, keeps movement consistent across frame rates.
- **Movement.** `WorldTag.Game` makes the system run in the playing game. After changing a position, call `SetLocalPosition` to write it back. The paddle is two units wide. Keeping its center between −4 and 4 keeps its ends over the ten-unit board.
- **Catching.** When the ball's center crosses the contact height, check whether it's above the paddle's two-unit span. Checking the previous and current heights catches a crossing even if it happens between frames. A catch flips the starting X coordinate and adds half a unit per second to the speed, up to 6. A miss restarts on the right at speed 2. No physics components are needed.

Use one paddle for this game. The ball loop runs once for each paddle, so adding a second paddle would also move the ball twice per frame.

## Register the system

Open `GameplayBootstrap.cs`. Add this line with the other imports at the top.

```csharp
using Microsoft.Extensions.DependencyInjection;
```

Inside `GameplayModule`, replace the generated `CreateSystems` method with this one. Keep the rest of the file, including `GameplayEntrypoint`, unchanged.

```csharp
public IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider)
{
    yield return new CatchSystem(serviceProvider.GetRequiredService<WolfEngine.Input.IInputSystem>());
}
```

The engine supplies the input service and runs the registered system's `Update` each frame. Leave the module's own `Update` empty. For more on registration and scene changes, see [Gameplay modules and services](Gameplay.md).

Save `CatchSystem.cs` and `GameplayBootstrap.cs`. Click **Build and reload gameplay** again. The components you attached earlier are already in the scene.

## Make your first catch

Press **Play**. Click inside the viewport to give it keyboard focus. Hold **D** briefly until the paddle is under the ball, then release it. After the first catch, move left with **A**.

![After a catch the next ball appears on the left while the paddle is still on the right.](images/getting-started/caught.png)

Let one fall past the paddle. The next ball should start on the right at the original speed. Try making five catches without missing.

| Symptom | What to check |
| --- | --- |
| Paddle or Ball is missing from Add Component | Check that the file is in the Gameplay project, both structs are public and the reload succeeded. |
| Nothing moves | Check that you replaced `yield break`, pressed Play and added the enabled Paddle component. The ball loop runs inside the player loop. |
| Only the ball moves | Check Speed, click the viewport and try A and D again. |
| Only the paddle moves | Check the sphere's Ball component and the enabled checkbox on its entity. |

Try changing **Speed** from **6** to **3** with Play stopped. Press Play again. The paddle should move half as fast without recompiling any code. Stop Play and restore **6** before saving.

[Download the finished project](samples/Catch.zip) to compare the three C# files and scene with your own.

**Next** · [Build and play outside the editor](FirstBuild.md)
