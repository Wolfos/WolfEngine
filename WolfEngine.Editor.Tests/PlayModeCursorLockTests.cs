using System.Numerics;
using System.Reflection;
using WolfEngine.Input;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.Tests;

public sealed class PlayModeCursorLockTests
{
	/// <summary>
	/// The game view as it is after Play was clicked in the toolbar: visible, but the editor's pointer is outside it and
	/// another window has ImGui focus.
	/// </summary>
	private static readonly SceneViewportUiState PointerElsewhere = new(
		visible: true,
		contentSizePixels: new Int2(100, 100),
		resolutionScale: 1.0f,
		requestedDebugViewId: string.Empty,
		hovered: false,
		focused: false,
		pointerAvailable: false,
		pointerCaptured: false,
		rightMousePressStartedHere: false,
		imageMin: Vector2.Zero,
		imageMax: new Vector2(100, 100));

	[Test]
	public void AButtonHeldWhileTheGameLocksTheCursorStaysHeld_WhereverTheEditorPointerIs()
	{
		var input = new InputSystem(new PointerInputQueue());
		var cursor = new CursorLockState();
		var session = DispatchProxy.Create<IEditorPlaySession, PlayingSession>();
		var cursorLock = new PlayModeCursorLock(cursor, input, session, new EditorViewportStateBus());
		var held = false;
		input.RegisterButton(
			new InputAction("Block", InputActionType.Button, [InputActionBinding.MouseButtonRight]),
			callback => held = callback.Value);

		var unlocked = cursorLock.CreatePointerContext(true, PointerElsewhere);
		cursor.SetLockRequested(true);
		cursorLock.Update();
		var locked = cursorLock.CreatePointerContext(true, PointerElsewhere);

		input.SetButton(InputActionBinding.MouseButtonRight, true);
		for (var frame = 0; frame < 3; frame++)
		{
			input.ProcessPointerInput(NullPointerInputRouter.Instance, locked);
		}

		Assert.Multiple(() =>
		{
			Assert.That(unlocked.Focused, Is.False, "an unlocked pointer outside the view isn't the game's");
			Assert.That(locked.Focused, Is.True);
			Assert.That(locked.Available, Is.False, "gameplay UI must not hit-test a hidden cursor");
			Assert.That(held, Is.True);
		});
	}

	/// <summary>A play session that is playing; nothing else of it is used.</summary>
	public class PlayingSession : DispatchProxy
	{
		protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
		{
			return targetMethod?.Name switch
			{
				"get_State" => EditorPlayState.Playing,
				"get_IsActive" => true,
				"add_RuntimeSceneUnloading" or "remove_RuntimeSceneUnloading" or "add_Stopped" or "remove_Stopped" => null,
				_ => throw new NotSupportedException(targetMethod?.Name)
			};
		}
	}
}
