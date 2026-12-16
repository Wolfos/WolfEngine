using System.Numerics;
using WolfEngine.Input;

namespace WolfEngine.Testing;

/// <summary>
/// Gives a <see cref="GameplayTestHost"/>'s game the input the platform would: keys, mouse buttons and axes, the mouse
/// position, typed text and window focus. Gameplay reads it through <see cref="IInputSystem"/>.
/// </summary>
/// <remarks>
/// Each call is delivered at once, as one batch of platform events: the gameplay UI sees the events first, and
/// gameplay gets the ones it doesn't consume, so a click on a UI element doesn't reach gameplay. Callbacks registered
/// with <see cref="IInputSystem"/> have run by the time a call returns. Mouse positions are pixels in
/// <see cref="GameplayTestHost.ViewportSize"/>, from its top left corner.
/// </remarks>
public sealed class TestInput
{
	private readonly IInputFeed _feed;
	private readonly Action _deliver;

	internal TestInput(IInputFeed feed, Action deliver)
	{
		_feed = feed;
		_deliver = deliver;
	}

	/// <summary>Holds a key or mouse button down, or lets go of it.</summary>
	public void SetButton(InputActionBinding binding, bool pressed)
	{
		_feed.SetButton(binding, pressed);
		_deliver();
	}

	/// <summary>Presses a key or mouse button and lets go of it again, within one frame.</summary>
	public void Press(InputActionBinding binding)
	{
		_feed.SetButton(binding, true);
		_feed.SetButton(binding, false);
		_deliver();
	}

	/// <summary>Sets a one-dimensional binding, such as a gamepad trigger.</summary>
	public void SetAxis1D(InputActionBinding binding, float value)
	{
		_feed.SetAxis1D(binding, value);
		_deliver();
	}

	/// <summary>
	/// Sets a two-dimensional binding: the mouse position, mouse motion, the scroll wheel or a stick. The scroll wheel
	/// and mouse motion keep their value until set again.
	/// </summary>
	public void SetAxis2D(InputActionBinding binding, Vector2 value)
	{
		_feed.SetAxis2D(binding, value);
		_deliver();
	}

	/// <summary>Moves the mouse to <paramref name="position"/>, in pixels from the top left of the viewport.</summary>
	public void MoveMouse(Vector2 position)
	{
		SetAxis2D(InputActionBinding.MousePosition, position);
	}

	/// <summary>Moves the mouse to <paramref name="position"/> and clicks <paramref name="button"/> there.</summary>
	public void Click(Vector2 position, InputActionBinding button = InputActionBinding.MouseButtonLeft)
	{
		_feed.SetAxis2D(InputActionBinding.MousePosition, position);
		_feed.SetButton(button, true);
		_feed.SetButton(button, false);
		_deliver();
	}

	/// <summary>Types committed text, such as a character or an IME composition, for the focused text field of the gameplay UI.</summary>
	public void TypeText(string text)
	{
		ArgumentNullException.ThrowIfNull(text);

		_feed.AddTextInput(text);
		_deliver();
	}

	/// <summary>
	/// Gives the window focus or takes it away. Losing focus lets go of every held key and button, and gameplay reads no
	/// mouse position until focus returns.
	/// </summary>
	public void SetFocused(bool focused)
	{
		_feed.SetPointerFocus(focused);
		_deliver();
	}
}
