using System.Numerics;
using WolfEngine.Input;

namespace WolfEngine.Tests;

public sealed class CursorLockTests
{
	private static readonly PointerInputContext Context = new(true, true, true, Vector2.Zero, new(100, 100));

	[Test]
	public void LockTakesEffectOnlyWhenRequestedAndAllowed()
	{
		var cursorLock = new CursorLockState();

		Assert.That(cursorLock.IsLocked, Is.False);

		cursorLock.SetLockRequested(true);
		Assert.That(cursorLock.IsLocked, Is.True);

		cursorLock.SetHostAllowsLock(false);
		Assert.That(cursorLock.LockRequested, Is.True);
		Assert.That(cursorLock.IsLocked, Is.False);

		cursorLock.SetHostAllowsLock(true);
		cursorLock.SetLockRequested(false);
		Assert.That(cursorLock.IsLocked, Is.False);
	}

	[Test]
	public void RepeatedEqualMouseDeltasReachGameplay()
	{
		var input = new InputSystem(new PointerInputQueue());
		var deltas = new List<Vector2>();

		input.RegisterAxis2D(
			new InputAction("Look", InputActionType.Axis2D, [InputActionBinding.MouseDelta]),
			callback => deltas.Add(callback.Value));

		input.SetAxis2D(InputActionBinding.MouseDelta, new Vector2(3, -1));
		input.ProcessPointerInput(NullPointerInputRouter.Instance, Context);

		input.SetAxis2D(InputActionBinding.MouseDelta, new Vector2(3, -1));
		input.ProcessPointerInput(NullPointerInputRouter.Instance, Context);

		Assert.That(deltas, Is.EqualTo(new[] { new Vector2(3, -1), new Vector2(3, -1) }));
	}
}
