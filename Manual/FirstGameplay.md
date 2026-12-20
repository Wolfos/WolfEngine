# 5. Write the gameplay

[Previous · Set up the scene](FirstScene.md)

Stop Play and open `Catch.sln` in your IDE. You'll make the paddle follow the keyboard and send the ball back to the top each time you catch it.

If you're used to attaching a Unity `MonoBehaviour`, split the job in two. A **component** holds data on an entity. A **system** runs code over the entities that have the components it needs. You'll attach a Paddle component to the cube and a Ball component to the sphere. One system will move both.

## Add the components and system

In the **Catch.Gameplay** project, create `CatchSystem.cs` next to `GameplayBootstrap.cs`. Put the following code in the new file.

```csharp
using WolfEngine.ECS;
using WolfEngine.Input;

namespace Catch.Gameplay;

public struct Paddle : IEntityComponent
{
    public float Speed;
}

public struct Ball : IEntityComponent { }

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
- **Movement.** `WorldTag.Game` makes the system run in the playing game. Each `View` finds entities with both requested components. For the player, `First` is the paddle data and `Second` is its local transform. After changing a position, call `SetLocalPosition` to write it back. The paddle is two units wide. Keeping its center between −4 and 4 keeps its ends over the ten-unit board.
- **Catching.** When the ball's center crosses the contact height, check whether it's above the paddle's two-unit span. Checking the previous and current heights catches a crossing even if it happens between frames. A catch flips the starting X coordinate and adds half a unit per second to the speed, up to 6. A miss restarts on the right at speed 2. No physics components are needed.

The example assumes one paddle. The empty `Ball` component marks the sphere to move. The system never looks at names, so renaming an entity won't break the game.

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

## Load the code and connect the objects

1. Save both files. Return to WolfEngine. Click the circular arrow immediately to the left of Play, **Build and reload gameplay**. Wait for the build to finish. If it fails, look in **Log** and fix the first compiler error before trying again.

![The circular arrow next to Play with the Build and reload gameplay tooltip.](images/getting-started/reload.png)

2. Select the **Paddle** cube. In **Components**, click **Add Component**, search for `Paddle` and select it. Set **Speed** to **6**. Its initial value is zero, which would keep the paddle still.
3. Select the **Ball** sphere. Choose **Add Component > Ball**. This component has no fields.
4. Save the scene with **Ctrl+S** or **Cmd+S**.

![The Paddle component below MeshRenderer with Speed set to 6.](images/getting-started/component.png)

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

[Download the finished project](samples/Catch.zip) to compare the two C# files and scene with your own.

**Next** · [Build and play outside the editor](FirstBuild.md)
