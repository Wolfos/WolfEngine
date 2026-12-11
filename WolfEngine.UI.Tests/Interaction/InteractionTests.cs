using System.Numerics;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.Input;
using WolfEngine.Mathematics;

namespace WolfEngine.UI.Tests;

/// <summary>Keyboard focus, text entry, scrolling, transitions and world anchors, driven through the input system.</summary>
public sealed class InteractionTests
{
	private static readonly PointerInputContext Context = new(true, true, true, Vector2.Zero, new Vector2(1280, 720));

	private static readonly InputActionBinding[] GameplayKeys =
	[
		InputActionBinding.KeyW,
		InputActionBinding.KeySpace,
		InputActionBinding.KeyTab,
		InputActionBinding.KeyEscape,
		InputActionBinding.KeyEnter,
		InputActionBinding.KeyBackspace
	];

	private sealed class Harness<TComponent> : IDisposable
		where TComponent : IComponent
	{
		public readonly ServiceProvider Services = new ServiceCollection().BuildServiceProvider();
		public readonly GameplayUiHost Host;
		public readonly GameplayUiSurface Surface;
		public readonly InteractionModel Model = new();
		public readonly InputSystem Input = new(new PointerInputQueue());
		public readonly List<string> Gameplay = [];
		public double Time;

		public Harness(string css)
		{
			Host = new GameplayUiHost(Services)
			{
				Clock = () => Time
			};

			foreach (var key in GameplayKeys)
			{
				var name = key.ToString()[3..];
				Input.RegisterButton(
					new InputAction(name, InputActionType.Button, [key]),
					callback => Gameplay.Add(name + (callback.Value ? " down" : " up")));
			}

			Surface = (GameplayUiSurface)Host.Create<TComponent>(
				new UiSurfaceOptions(),
				css,
				new Dictionary<string, object?>
				{
					[nameof(FocusMenu.Model)] = Model
				});
			Pump();
		}

		public void Pump()
		{
			Input.ProcessPointerInput(Host, Context);
		}

		public void Press(InputActionBinding key)
		{
			Input.SetButton(key, true);
			Pump();
		}

		public void Release(InputActionBinding key)
		{
			Input.SetButton(key, false);
			Pump();
		}

		public void Key(InputActionBinding key, bool shift = false, bool command = false)
		{
			if (shift)
			{
				Input.SetButton(InputActionBinding.KeyLeftShift, true);
			}

			if (command)
			{
				Input.SetButton(InputActionBinding.KeyLeftSuper, true);
			}

			Press(key);
			Release(key);

			if (shift)
			{
				Input.SetButton(InputActionBinding.KeyLeftShift, false);
			}

			if (command)
			{
				Input.SetButton(InputActionBinding.KeyLeftSuper, false);
			}
		}

		public void Type(string text)
		{
			Input.AddTextInput(text);
			Pump();
		}

		public void Click(float x, float y)
		{
			Input.SetAxis2D(InputActionBinding.MousePosition, new Vector2(x, y));
			Input.SetButton(InputActionBinding.MouseButtonLeft, true);
			Input.SetButton(InputActionBinding.MouseButtonLeft, false);
			Pump();
		}

		public void Move(float x, float y)
		{
			Input.SetAxis2D(InputActionBinding.MousePosition, new Vector2(x, y));
			Pump();
		}

		public void Wheel(float y)
		{
			Input.SetAxis2D(InputActionBinding.MouseScroll, new Vector2(0, y));
			Pump();
		}

		public void Render()
		{
			Surface.SetParameters(new Dictionary<string, object?>
			{
				[nameof(FocusMenu.Model)] = Model
			});
		}

		public UiNode Node(string id)
		{
			return FindById(Surface.Root!, id) ?? throw new InvalidOperationException($"No element '{id}'.");
		}

		public string? FocusedId => Surface.Keyboard.Focused is { } focused
			? UiPointerController.Find(Surface.Root, focused)?.Id
			: null;

		public void Dispose()
		{
			Host.Dispose();
			Services.Dispose();
		}

		private static UiNode? FindById(UiNode node, string id)
		{
			if (node.Id == id)
			{
				return node;
			}

			foreach (var child in node.Children)
			{
				if (FindById(child, id) is { } found)
				{
					return found;
				}
			}

			return null;
		}
	}

	[Test]
	public void AutofocusTabOrderAndFocusStyle()
	{
		using var h = new Harness<FocusMenu>("FocusMenu.css");
		h.Pump();

		Assert.That(h.FocusedId, Is.EqualTo("first"));
		Assert.That(h.Node("first").Style.Background.G, Is.GreaterThan(0.5f), "the :focus rule applies");

		h.Key(InputActionBinding.KeyTab);
		Assert.That(h.FocusedId, Is.EqualTo("second"));

		h.Key(InputActionBinding.KeyTab);
		Assert.That(h.FocusedId, Is.EqualTo("third"), "tabindex=-1 is skipped");
		Assert.That(h.Model.Calls, Does.Contain("focus third"));

		h.Key(InputActionBinding.KeyTab, shift: true);
		Assert.That(h.FocusedId, Is.EqualTo("second"));
		Assert.That(h.Model.Calls, Does.Contain("blur third"));

		Assert.That(h.Surface.FocusElement("d"), Is.True);
		h.Key(InputActionBinding.KeyTab);
		Assert.That(h.FocusedId, Is.EqualTo("first"), "Tab wraps around");
		Assert.That(h.Gameplay, Is.Empty, "gameplay never saw a navigation key");

		h.Key(InputActionBinding.KeyTab);
		h.Model.DisableSecond = true;
		h.Render();
		Assert.That(h.FocusedId, Is.Null, "a disabled element loses focus");

		h.Key(InputActionBinding.KeyTab);
		Assert.That(h.Gameplay, Is.EqualTo(new[] { "Tab down", "Tab up" }), "without focus, Tab is gameplay's");
	}

	[Test]
	public void EnterAndSpaceActivateAndEscapeReturnsKeysToGameplay()
	{
		using var h = new Harness<FocusMenu>("FocusMenu.css");
		h.Pump();

		h.Key(InputActionBinding.KeyEnter);
		h.Key(InputActionBinding.KeySpace);
		Assert.That(h.Model.Calls.Count(call => call == "first"), Is.EqualTo(2));
		Assert.That(h.Model.Calls, Does.Contain("key Enter").And.Contain("key  "));

		// A key the UI does not act on still reaches gameplay while a button has focus, even with a keydown handler.
		h.Key(InputActionBinding.KeyW);
		Assert.That(h.Gameplay, Does.Contain("W down").And.Contain("W up"));

		h.Key(InputActionBinding.KeyEscape);
		Assert.That(h.FocusedId, Is.Null);
		Assert.That(h.Surface.HasKeyboardFocus, Is.False);

		h.Gameplay.Clear();
		h.Key(InputActionBinding.KeySpace);
		h.Key(InputActionBinding.KeyEscape);
		Assert.That(h.Gameplay, Is.EqualTo(new[] { "Space down", "Space up", "Escape down", "Escape up" }));
	}

	[Test]
	public void ClickingAPlainButtonDoesNotTakeTheKeyboard()
	{
		using var h = new Harness<FocusMenu>("FocusMenu.css");
		h.Key(InputActionBinding.KeyEscape);

		h.Click(150, 20);
		Assert.That(h.Model.Calls, Does.Contain("second"));
		Assert.That(h.Surface.HasKeyboardFocus, Is.False);

		h.Key(InputActionBinding.KeySpace);
		Assert.That(h.Gameplay, Does.Contain("Space down"));
	}

	[Test]
	public void PreventDefaultKeepsTabFromMovingFocus()
	{
		using var h = new Harness<FocusMenu>("FocusMenu.css");
		h.Model.PreventTab = true;
		h.Render();

		h.Key(InputActionBinding.KeyTab);
		Assert.That(h.FocusedId, Is.EqualTo("first"));
		Assert.That(h.Model.Calls, Does.Contain("key Tab"));
	}

	[Test]
	public void ArrowKeysMoveFocusByPosition()
	{
		using var h = new Harness<FocusMenu>("FocusMenu.css");
		Assert.That(h.Surface.FocusElement("a"), Is.True);

		h.Key(InputActionBinding.KeyArrowRight);
		Assert.That(h.FocusedId, Is.EqualTo("b"));

		h.Key(InputActionBinding.KeyArrowDown);
		Assert.That(h.FocusedId, Is.EqualTo("d"));

		h.Key(InputActionBinding.KeyArrowLeft);
		Assert.That(h.FocusedId, Is.EqualTo("c"));

		h.Key(InputActionBinding.KeyArrowUp);
		Assert.That(h.FocusedId, Is.EqualTo("a"));
	}

	[Test]
	public void TypingEditsTheFieldAndKeepsKeysFromGameplay()
	{
		using var h = new Harness<TextForm>("TextForm.css");

		h.Type("ignored");
		Assert.That(h.Model.Name, Is.Empty, "text without a focused field goes nowhere");

		h.Click(50, 15);
		Assert.That(h.FocusedId, Is.EqualTo("name"));

		h.Press(InputActionBinding.KeyW);
		h.Type("W");
		h.Release(InputActionBinding.KeyW);
		h.Type("olf é");
		Assert.That(h.Model.Name, Is.EqualTo("Wolf é"), "@bind:event=oninput follows every edit");
		Assert.That(h.Gameplay, Is.Empty, "keys typed into a field never reach gameplay");
		Assert.That(h.Node("echo").Children[0].Text, Is.EqualTo("Wolf é"));

		h.Key(InputActionBinding.KeyBackspace);
		h.Key(InputActionBinding.KeyArrowLeft);
		h.Type("X");
		Assert.That(h.Model.Name, Is.EqualTo("WolfX "));

		h.Key(InputActionBinding.KeyEnter);
		Assert.That(h.Model.Committed, Is.EqualTo("WolfX "));

		h.Key(InputActionBinding.KeyA, command: true);
		h.Type("Abcdefghijklmnop");
		Assert.That(h.Model.Name, Is.EqualTo("Abcdefghijkl"), "maxlength caps the value");

		h.Key(InputActionBinding.KeyEscape);
		Assert.That(h.Surface.HasKeyboardFocus, Is.False);
		Assert.That(h.Model.Committed, Is.EqualTo("Abcdefghijkl"), "blurring commits with onchange");
	}

	[Test]
	public void FieldShowsPlaceholderMasksPasswordsAndRepeatsHeldKeys()
	{
		using var h = new Harness<TextForm>("TextForm.css");
		var name = h.Node("name");
		Assert.That(name.Children.Single().IsPlaceholder, Is.True);
		Assert.That(name.Children.Single().Text, Is.EqualTo("Your name"));

		h.Click(50, 45);
		h.Type("secret");
		Assert.That(h.Node("code").Children.Single().Text, Is.EqualTo("******"));

		h.Press(InputActionBinding.KeyBackspace);
		h.Time = 0.3;
		h.Pump();
		Assert.That(h.Node("code").TextEdit!.Text, Is.EqualTo("secre"));

		h.Time = 0.45;
		h.Pump();
		h.Time = 0.5;
		h.Pump();
		h.Release(InputActionBinding.KeyBackspace);
		Assert.That(h.Node("code").TextEdit!.Text, Is.EqualTo("sec"));
	}

	[Test]
	public void CaretBlinksOnRealTimeAndOnlyThenRepaints()
	{
		using var h = new Harness<TextForm>("TextForm.css");
		h.Click(50, 15);
		var revision = h.Surface.Performance.Revision;

		h.Time = 0.2;
		h.Pump();
		Assert.That(h.Surface.Performance.Revision, Is.EqualTo(revision), "no repaint while the caret stays lit");
		Assert.That(h.Node("name").TextEdit!.CaretVisible, Is.True);

		h.Time = 0.6;
		h.Pump();
		Assert.That(h.Surface.Performance.Revision, Is.GreaterThan(revision));
		Assert.That(h.Node("name").TextEdit!.CaretVisible, Is.False);
	}

	[Test]
	public void WheelScrollsTheListWithoutLayoutAndHitsMovedContent()
	{
		using var h = new Harness<ScrollList>("ScrollList.css");
		var list = h.Node("list");
		Assert.That(list.ScrollMax.Y, Is.EqualTo(900).Within(0.01f), "rows keep their height in a scroll container");

		h.Move(50, 50);
		h.Wheel(-1);
		Assert.That(h.Node("list").ScrollOffset.Y, Is.EqualTo(UiScrollController.WheelStep));
		Assert.That(h.Surface.Performance.LayoutRan, Is.False);

		// Item 1 was at 50..100; scrolled by 48 it now sits under y = 10.
		h.Click(50, 10);
		Assert.That(h.Model.Calls, Does.Contain("item 1"));

		for (var i = 0; i < 40; i++)
		{
			h.Wheel(-1);
		}

		Assert.That(h.Node("list").ScrollOffset.Y, Is.EqualTo(900).Within(0.01f), "scrolling stops at the end");
	}

	[Test]
	public void WheelOutsideAScrollContainerReachesGameplay()
	{
		using var h = new Harness<ScrollList>("ScrollList.css");
		var scrolls = new List<Vector2>();
		h.Input.RegisterAxis2D(
			new InputAction("Zoom", InputActionType.Axis2D, [InputActionBinding.MouseScroll]),
			callback => scrolls.Add(callback.Value));

		h.Move(900, 500);
		h.Wheel(1);
		Assert.That(scrolls, Has.Count.EqualTo(1));

		h.Move(50, 50);
		h.Wheel(1);
		Assert.That(scrolls, Has.Count.EqualTo(1), "the list takes the wheel even at its top");
	}

	[Test]
	public void DraggingContentScrollsAndCancelsTheClick()
	{
		using var h = new Harness<ScrollList>("ScrollList.css");

		h.Input.SetAxis2D(InputActionBinding.MousePosition, new Vector2(50, 90));
		h.Input.SetButton(InputActionBinding.MouseButtonLeft, true);
		h.Pump();
		h.Move(50, 60);
		h.Move(50, 30);
		h.Input.SetButton(InputActionBinding.MouseButtonLeft, false);
		h.Pump();

		Assert.That(h.Node("list").ScrollOffset.Y, Is.EqualTo(60).Within(0.01f));
		Assert.That(h.Model.Calls, Is.Empty, "a drag is not a click");
	}

	[Test]
	public void FocusScrollsTheFocusedElementIntoView()
	{
		using var h = new Harness<ScrollList>("ScrollList.css");

		Assert.That(h.Surface.FocusElement("item-5"), Is.True);
		var list = h.Node("list");
		Assert.That(list.ScrollOffset.Y, Is.EqualTo(200).Within(0.01f), "item 5 (250..300) ends at the list's bottom edge");

		h.Key(InputActionBinding.KeyTab, shift: true);
		Assert.That(h.FocusedId, Is.EqualTo("item-4"));
		Assert.That(h.Node("list").ScrollOffset.Y, Is.EqualTo(200).Within(0.01f), "item 4 is already visible");

		h.Key(InputActionBinding.KeyTab, shift: true);
		Assert.That(h.FocusedId, Is.EqualTo("item-3"));
		Assert.That(h.Node("list").ScrollOffset.Y, Is.EqualTo(150).Within(0.01f), "item 3 is revealed at the top");
	}

	[Test]
	public void OpacityTransitionRunsOnRealTimeWithoutLayout()
	{
		using var h = new Harness<ScrollList>("ScrollList.css");
		Assert.That(h.Node("fade").PaintOpacity, Is.EqualTo(1));

		h.Model.Faded = true;
		h.Render();
		Assert.That(h.Node("fade").Style.Opacity, Is.EqualTo(0));
		Assert.That(h.Node("fade").PaintOpacity, Is.EqualTo(1), "the transition starts from the drawn value");

		h.Time = 0.25;
		h.Pump();
		Assert.That(h.Node("fade").PaintOpacity, Is.EqualTo(0.75f).Within(0.001f));
		Assert.That(h.Surface.Performance.LayoutRan, Is.False);

		h.Time = 2;
		h.Pump();
		Assert.That(h.Node("fade").PaintOpacity, Is.EqualTo(0));

		var revision = h.Surface.Performance.Revision;
		h.Time = 3;
		h.Pump();
		Assert.That(h.Surface.Performance.Revision, Is.EqualTo(revision), "a finished transition stops repainting");
	}

	[Test]
	public void WorldAnchoredElementFollowsTheCameraWithoutRendering()
	{
		using var h = new Harness<ScrollList>("ScrollList.css");
		var view = CameraLookingDownMinusZ();
		var renders = h.Model.Renders;

		Assert.That(h.Node("marker").PaintHidden, Is.True, "an anchored element without its anchor is hidden");

		h.Surface.SetWorldAnchor("enemy", new Vector3(0, 0, -10));
		h.Host.SetWorldView(view);
		var marker = h.Node("marker");
		Assert.That(marker.PaintHidden, Is.False);
		Assert.That(marker.PaintLeft, Is.EqualTo(640 - 10).Within(0.01f));
		Assert.That(marker.PaintTop, Is.EqualTo(360 - 5).Within(0.01f));

		h.Surface.SetWorldAnchor("enemy", new Vector3(0, 0, 10));
		h.Host.SetWorldView(view);
		Assert.That(h.Node("marker").PaintHidden, Is.True, "behind the camera");

		h.Surface.SetWorldAnchor("enemy", new Vector3(5, 0, 10), new UiWorldAnchorOptions(ClampToScreen: true, ScreenMargin: 20));
		h.Host.SetWorldView(view);
		marker = h.Node("marker");
		Assert.That(marker.PaintHidden, Is.False);
		Assert.That(marker.PaintLeft + 10, Is.EqualTo(1280 - 20).Within(0.5f), "pinned to the right edge");

		Assert.That(h.Model.Renders, Is.EqualTo(renders), "moving anchors never renders the component");
		Assert.That(h.Surface.Performance.LayoutRan, Is.False);
	}

	[Test]
	public void RoundedClipCutsChildGeometryAndHitTesting()
	{
		using var h = new Harness<ScrollList>("ScrollList.css");

		h.Click(603, 3);
		Assert.That(h.Model.Calls, Is.Empty, "the circle's corner is outside its clip");

		h.Click(650, 50);
		Assert.That(h.Model.Calls, Does.Contain("inside"));
	}

	[Test]
	public void TransformsMoveWhereElementsAreHit()
	{
		using var h = new Harness<FocusMenu>("TransformedMenu.css");
		h.Key(InputActionBinding.KeyEscape);
		h.Model.Calls.Clear();

		h.Click(150, 20);
		Assert.That(h.Model.Calls, Is.Empty, "the menu was translated away from its layout box");

		h.Click(350, 120);
		Assert.That(h.Model.Calls, Is.EqualTo(new[] { "second" }));

		// The third button's layout box, translated, spans 530–630 by 100–140; turned a quarter about its centre
		// (580, 120) it spans 560–600 by 70–170.
		h.Click(620, 120);
		Assert.That(h.Model.Calls, Is.EqualTo(new[] { "second" }), "outside the turned button");

		h.Click(580, 160);
		Assert.That(h.Model.Calls, Is.EqualTo(new[] { "second", "third" }));
	}

	[Test]
	public void OpacityIsAppliedOncePerGroup()
	{
		var sheet = CssStyleSheet.Parse(".parent { opacity: 0.5; }");
		var parent = new UiNode { Name = "div" };
		parent.Attributes["class"] = "parent";
		var child = new UiNode { Name = "div" };
		parent.Children.Add(child);

		sheet.Apply(parent, 100, 100);

		Assert.That(parent.Style.Opacity, Is.EqualTo(0.5f));
		Assert.That(child.Style.Opacity, Is.EqualTo(1), "the frame builder multiplies it into the subtree");
	}

	private static ViewProjection CameraLookingDownMinusZ()
	{
		var view = Matrix4x4.CreateLookAt(Vector3.Zero, new Vector3(0, 0, -1), Vector3.UnitY);
		var projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2, 1280.0f / 720.0f, 0.1f, 100.0f);
		Assert.That(ViewProjection.TryCreate(view, projection, out var viewProjection), Is.True);
		return viewProjection;
	}
}
