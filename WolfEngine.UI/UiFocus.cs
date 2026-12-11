using System.Globalization;
using System.Numerics;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using WolfEngine.Input;

namespace WolfEngine.UI;

/// <summary>A direction to move keyboard focus in, by Tab order or by on-screen position.</summary>
internal enum UiFocusMove
{
	Next,
	Previous,
	Up,
	Down,
	Left,
	Right
}

/// <summary>Why focus moved: keyboard and code reveal the element in its scroll containers, a click does not.</summary>
internal enum UiFocusReason
{
	Pointer,
	Keyboard,
	Program
}

/// <summary>
/// Keyboard focus for one surface, and everything the keyboard does while an element has it: Tab and arrow
/// navigation, Enter and Space activation, Escape, key events, and text editing in an <c>&lt;input&gt;</c>.
/// </summary>
/// <remarks>
/// Only a focused surface takes keys, and only while something in it has focus: otherwise every key goes to
/// gameplay. Navigation is expressed as <see cref="UiFocusMove"/>, so gamepad input can drive the same model.
/// </remarks>
internal sealed class UiFocusController(GameplayUiSurface surface)
{
	private const double RepeatDelay = 0.4;
	private const double RepeatInterval = 1.0 / 30.0;

	private readonly HashSet<long> _autofocused = [];
	private readonly HashSet<long> _autofocusLive = [];
	private readonly List<UiNode> _candidates = [];
	private readonly List<UiNode> _path = [];
	private bool _enabled;
	private long? _deferredFocusEvent;
	private PointerInputEvent? _repeat;
	private double _repeatAt;

	public long? Focused { get; private set; }

	public void BeginFrame(PointerInputContext context)
	{
		_enabled = context.Enabled && context.Focused;
		if (_enabled == false)
		{
			_repeat = null;
			return;
		}

		FlushDeferred();

		if (_repeat is { } held && surface.Now >= _repeatAt)
		{
			_repeatAt = surface.Now + RepeatInterval;
			Press(held, repeat: true);
		}
	}

	/// <summary>Routes a key or committed text. Returns whether gameplay should not see it.</summary>
	public bool Route(PointerInputEvent input)
	{
		if (_enabled == false)
		{
			return false;
		}

		if (input.IsText)
		{
			return InsertText(input.Text!);
		}

		if (input.IsKey == false)
		{
			return false;
		}

		if (input.Pressed)
		{
			return Press(input, repeat: false);
		}

		Release(input);
		return true;
	}

	/// <summary>Drops focus without events, for a surface that stops taking input or is disposed.</summary>
	public void Reset()
	{
		_repeat = null;
		_deferredFocusEvent = null;
		if (Focused is null)
		{
			return;
		}

		Focused = null;
		surface.RefreshInteraction();
	}

	/// <summary>
	/// Moves focus to <paramref name="identity"/>, or clears it, firing <c>onchange</c> for an edited field, then
	/// <c>onblur</c> and <c>onfocus</c>.
	/// </summary>
	public void SetFocus(long? identity, UiFocusReason reason)
	{
		if (Focused == identity)
		{
			return;
		}

		var previous = Focused;
		_repeat = null;
		_deferredFocusEvent = null;

		if (previous is { } blurred && Find(blurred) is { } blurredNode && blurredNode.TextEdit is not null)
		{
			Commit(blurredNode);
		}

		Focused = identity;

		if (previous is { } left && Find(left) is not null)
		{
			surface.Dispatch(left, "onblur", static _ => new FocusEventArgs { Type = "blur" }, bubble: false);
		}

		if (identity is { } entered && Find(entered) is { } node)
		{
			if (node.TextEdit is { } edit)
			{
				edit.CommittedText = edit.Text;
				edit.LastActivity = surface.Now;
				if (reason != UiFocusReason.Pointer)
				{
					UiTextEditing.SelectAll(edit);
				}
			}

			surface.Dispatch(entered, "onfocus", static _ => new FocusEventArgs { Type = "focus" }, bubble: false);
			if (reason != UiFocusReason.Pointer)
			{
				surface.ScrollIntoView(entered);
			}
		}

		surface.RefreshInteraction();
	}

	/// <summary>Moves focus by Tab order or on-screen direction. Returns whether focus moved.</summary>
	public bool Move(UiFocusMove move)
	{
		var root = surface.Root;
		if (root is null)
		{
			return false;
		}

		_candidates.Clear();
		CollectTabOrder(root, _candidates);
		if (_candidates.Count == 0)
		{
			return false;
		}

		var current = Focused is { } focused
			? _candidates.FindIndex(node => node.Identity == focused)
			: -1;
		UiNode? next;

		switch (move)
		{
			case UiFocusMove.Next:
				next = _candidates[current < 0 ? 0 : (current + 1) % _candidates.Count];
				break;

			case UiFocusMove.Previous:
				next = _candidates[current < 0 ? _candidates.Count - 1 : (current - 1 + _candidates.Count) % _candidates.Count];
				break;

			default:
				next = current < 0
					? _candidates[0]
					: Nearest(_candidates[current], move);
				break;
		}

		if (next is null || next.Identity == Focused)
		{
			return false;
		}

		SetFocus(next.Identity, UiFocusReason.Keyboard);
		return true;
	}

	/// <summary>
	/// Called on every freshly built tree, before styles: drops focus from an element that left or was disabled,
	/// and focuses a newly rendered <c>autofocus</c> element when nothing has focus. Events wait for the next frame,
	/// because a rebuild must not run component code.
	/// </summary>
	public void AfterTreeBuilt(UiNode root)
	{
		if (Focused is { } focused &&
		    (UiPointerController.Find(root, focused) is not { } node || IsFocusable(node, tabOrder: false) == false))
		{
			Focused = null;
			_repeat = null;
		}

		_autofocusLive.Clear();
		CollectAutofocus(root);

		foreach (var identity in _autofocusLive)
		{
			if (_autofocused.Contains(identity))
			{
				continue;
			}

			if (Focused is null)
			{
				Focused = identity;
				_deferredFocusEvent = identity;
			}
		}

		_autofocused.Clear();
		_autofocused.UnionWith(_autofocusLive);
	}

	/// <summary>Fires the events of a focus change that happened during a rebuild.</summary>
	public void FlushDeferred()
	{
		if (_deferredFocusEvent is not { } identity)
		{
			return;
		}

		_deferredFocusEvent = null;
		if (Focused != identity || Find(identity) is not { } node)
		{
			return;
		}

		if (node.TextEdit is { } edit)
		{
			edit.CommittedText = edit.Text;
			edit.LastActivity = surface.Now;
		}

		surface.Dispatch(identity, "onfocus", static _ => new FocusEventArgs { Type = "focus" }, bubble: false);
		surface.ScrollIntoView(identity);
	}

	/// <summary>Focusable by Tab (<paramref name="tabOrder"/>) or by click and code.</summary>
	public static bool IsFocusable(UiNode node, bool tabOrder)
	{
		if (node.IsText || node.Identity == 0 || node.Disabled)
		{
			return false;
		}

		var tabIndex = TabIndex(node);
		if (tabOrder && tabIndex < 0)
		{
			return false;
		}

		if (node.Name == "button" || UiTextInputController.IsTextInput(node))
		{
			return true;
		}

		return tabIndex.HasValue;
	}

	/// <summary>
	/// A click focuses text fields and elements with an explicit <c>tabindex</c>, but not plain buttons: a clicked
	/// HUD button must not keep Space and Enter from gameplay.
	/// </summary>
	public static bool IsClickFocusable(UiNode node)
	{
		if (IsFocusable(node, tabOrder: false) == false)
		{
			return false;
		}

		return UiTextInputController.IsTextInput(node) || TabIndex(node).HasValue;
	}

	private bool Press(PointerInputEvent input, bool repeat)
	{
		var node = FocusedNode();
		if (node is null)
		{
			return false;
		}

		var (key, code) = UiKeys.Describe(input.Binding, input.ShiftKey);
		var result = surface.Dispatch(
			node.Identity,
			"onkeydown",
			_ => new KeyboardEventArgs
			{
				Key = key,
				Code = code,
				Repeat = repeat,
				Type = "keydown",
				ShiftKey = input.ShiftKey,
				CtrlKey = input.CtrlKey,
				AltKey = input.AltKey,
				MetaKey = input.MetaKey
			},
			bubble: true);

		var handled = result.DefaultPrevented == false && DefaultAction(input);

		if (repeat == false && UiKeys.Repeats(input.Binding))
		{
			_repeat = input;
			_repeatAt = surface.Now + RepeatDelay;
		}

		var focused = FocusedNode();
		var editing = focused?.TextEdit is not null;

		return editing ||
			handled ||
			result.DefaultPrevented ||
			UiKeys.IsNavigation(input.Binding);
	}

	private void Release(PointerInputEvent input)
	{
		if (_repeat is { } held && held.Binding == input.Binding)
		{
			_repeat = null;
		}

		var node = FocusedNode();
		if (node is null)
		{
			return;
		}

		var (key, code) = UiKeys.Describe(input.Binding, input.ShiftKey);
		surface.Dispatch(
			node.Identity,
			"onkeyup",
			_ => new KeyboardEventArgs
			{
				Key = key,
				Code = code,
				Type = "keyup",
				ShiftKey = input.ShiftKey,
				CtrlKey = input.CtrlKey,
				AltKey = input.AltKey,
				MetaKey = input.MetaKey
			},
			bubble: true);
	}

	private bool DefaultAction(PointerInputEvent input)
	{
		var node = FocusedNode();
		if (node is null)
		{
			return false;
		}

		var edit = node.TextEdit;
		var command = input.CtrlKey || input.MetaKey;

		switch (input.Binding)
		{
			case InputActionBinding.KeyTab:
				Move(input.ShiftKey ? UiFocusMove.Previous : UiFocusMove.Next);
				return true;

			case InputActionBinding.KeyEscape:
				SetFocus(null, UiFocusReason.Keyboard);
				return true;

			case InputActionBinding.KeyEnter:
			case InputActionBinding.KeyNumpadEnter:
				if (edit is not null)
				{
					Commit(node);
					return true;
				}

				Activate(node);
				return true;

			case InputActionBinding.KeySpace:
				if (edit is not null)
				{
					return true;
				}

				Activate(node);
				return true;
		}

		if (edit is null)
		{
			var move = input.Binding switch
			{
				InputActionBinding.KeyArrowUp => UiFocusMove.Up,
				InputActionBinding.KeyArrowDown => UiFocusMove.Down,
				InputActionBinding.KeyArrowLeft => UiFocusMove.Left,
				InputActionBinding.KeyArrowRight => UiFocusMove.Right,
				_ => (UiFocusMove?)null
			};

			if (move is { } direction)
			{
				Move(direction);
				return true;
			}

			return false;
		}

		// macOS moves by word with Option and to the line ends with Command; Windows moves by word with Control.
		var word = input.AltKey || input.CtrlKey;
		var line = input.MetaKey;
		var extend = input.ShiftKey;

		switch (input.Binding)
		{
			case InputActionBinding.KeyArrowLeft:
				if (line)
				{
					UiTextEditing.MoveTo(edit, 0, extend);
				}
				else
				{
					UiTextEditing.Move(edit, forward: false, word, extend);
				}

				CaretMoved(edit);
				return true;

			case InputActionBinding.KeyArrowRight:
				if (line)
				{
					UiTextEditing.MoveTo(edit, edit.Text.Length, extend);
				}
				else
				{
					UiTextEditing.Move(edit, forward: true, word, extend);
				}

				CaretMoved(edit);
				return true;

			case InputActionBinding.KeyHome:
			case InputActionBinding.KeyArrowUp:
			case InputActionBinding.KeyPageUp:
				UiTextEditing.MoveTo(edit, 0, extend);
				CaretMoved(edit);
				return true;

			case InputActionBinding.KeyEnd:
			case InputActionBinding.KeyArrowDown:
			case InputActionBinding.KeyPageDown:
				UiTextEditing.MoveTo(edit, edit.Text.Length, extend);
				CaretMoved(edit);
				return true;

			case InputActionBinding.KeyBackspace:
				if (edit.ReadOnly == false && UiTextEditing.DeleteBackward(edit, word || line))
				{
					TextEdited(node.Identity, edit);
				}

				return true;

			case InputActionBinding.KeyDelete:
				if (edit.ReadOnly == false && UiTextEditing.DeleteForward(edit, word))
				{
					TextEdited(node.Identity, edit);
				}

				return true;

			case InputActionBinding.KeyA when command:
				UiTextEditing.SelectAll(edit);
				CaretMoved(edit);
				return true;
		}

		return true;
	}

	private bool InsertText(string text)
	{
		var node = FocusedNode();
		if (node?.TextEdit is not { } edit)
		{
			return false;
		}

		if (edit.ReadOnly == false && UiTextEditing.Insert(edit, text))
		{
			TextEdited(node.Identity, edit);
		}

		return true;
	}

	/// <summary>After an edit: <c>oninput</c>, then a rebuild so the field shows the new value.</summary>
	private void TextEdited(long identity, UiTextEditState edit)
	{
		edit.LastActivity = surface.Now;
		var value = edit.Text;
		surface.Dispatch(identity, "oninput", _ => new ChangeEventArgs { Value = value }, bubble: true);
		surface.RebuildText();
	}

	private void CaretMoved(UiTextEditState edit)
	{
		edit.LastActivity = surface.Now;
		surface.RequestRepaint();
	}

	/// <summary><c>onchange</c>, when the value differs from when focus arrived or the last change.</summary>
	private void Commit(UiNode node)
	{
		if (node.TextEdit is not { } edit ||
		    string.Equals(edit.Text, edit.CommittedText, StringComparison.Ordinal))
		{
			return;
		}

		edit.CommittedText = edit.Text;
		var value = edit.Text;
		surface.Dispatch(node.Identity, "onchange", _ => new ChangeEventArgs { Value = value }, bubble: true);
	}

	/// <summary>Enter or Space on a focused element clicks it, as a browser does for a button.</summary>
	private void Activate(UiNode node)
	{
		surface.Dispatch(
			node.Identity,
			"onclick",
			target =>
			{
				var center = target.ToScreen(new Vector2(
					target.PaintLeft + target.Width * 0.5f,
					target.PaintTop + target.Height * 0.5f));
				return new MouseEventArgs
				{
					Type = "click",
					Detail = 0,
					ClientX = center.X,
					ClientY = center.Y,
					OffsetX = target.Width * 0.5f,
					OffsetY = target.Height * 0.5f
				};
			},
			bubble: true);
	}

	/// <summary>The focused element, or null after dropping focus from one that is gone or no longer shown.</summary>
	private UiNode? FocusedNode()
	{
		if (Focused is not { } focused || surface.Root is not { } root)
		{
			return null;
		}

		_path.Clear();
		if (FindPath(root, focused, _path) == false || IsShown(_path) == false || _path[^1].Disabled)
		{
			Focused = null;
			_repeat = null;
			surface.RefreshInteraction();
			return null;
		}

		return _path[^1];
	}

	private UiNode? Find(long identity)
	{
		return UiPointerController.Find(surface.Root, identity);
	}

	private static bool IsShown(List<UiNode> path)
	{
		foreach (var node in path)
		{
			if (node.Style.Display == false || node.PaintHidden)
			{
				return false;
			}
		}

		return true;
	}

	internal static bool FindPath(UiNode node, long identity, List<UiNode> path)
	{
		path.Add(node);
		if (node.Identity == identity && node.IsText == false)
		{
			return true;
		}

		foreach (var child in node.Children)
		{
			if (FindPath(child, identity, path))
			{
				return true;
			}
		}

		path.RemoveAt(path.Count - 1);
		return false;
	}

	private static void CollectTabOrder(UiNode node, List<UiNode> nodes)
	{
		if (node.Style.Display == false || node.PaintHidden)
		{
			return;
		}

		if (IsFocusable(node, tabOrder: true))
		{
			nodes.Add(node);
		}

		foreach (var child in node.Children)
		{
			CollectTabOrder(child, nodes);
		}
	}

	private void CollectAutofocus(UiNode node)
	{
		if (node.Attributes.TryGetValue("autofocus", out var value) &&
		    value is not false &&
		    IsFocusable(node, tabOrder: false))
		{
			_autofocusLive.Add(node.Identity);
		}

		foreach (var child in node.Children)
		{
			CollectAutofocus(child);
		}
	}

	/// <summary>
	/// The candidate nearest <paramref name="from"/> in a direction: its centre must lie that way, and distance across
	/// the direction counts double, so a row of buttons is walked along the row.
	/// </summary>
	private UiNode? Nearest(UiNode from, UiFocusMove move)
	{
		var origin = Center(from);
		var direction = move switch
		{
			UiFocusMove.Up => new Vector2(0, -1),
			UiFocusMove.Down => new Vector2(0, 1),
			UiFocusMove.Left => new Vector2(-1, 0),
			_ => new Vector2(1, 0)
		};
		UiNode? best = null;
		var bestScore = float.PositiveInfinity;

		foreach (var candidate in _candidates)
		{
			if (ReferenceEquals(candidate, from))
			{
				continue;
			}

			var delta = Center(candidate) - origin;
			var along = Vector2.Dot(delta, direction);
			if (along <= 0.5f)
			{
				continue;
			}

			var across = MathF.Abs(direction.X != 0 ? delta.Y : delta.X);
			var score = along + across * 2.0f;
			if (score < bestScore)
			{
				bestScore = score;
				best = candidate;
			}
		}

		return best;
	}

	private static Vector2 Center(UiNode node)
	{
		return node.ToScreen(new Vector2(node.PaintLeft + node.Width * 0.5f, node.PaintTop + node.Height * 0.5f));
	}

	private static int? TabIndex(UiNode node)
	{
		if (node.Attributes.TryGetValue("tabindex", out var value) == false || value is null)
		{
			return null;
		}

		if (value is int number)
		{
			return number;
		}

		return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
			? parsed
			: null;
	}
}

/// <summary>DOM <c>key</c> and <c>code</c> values for the engine's key bindings.</summary>
internal static class UiKeys
{
	public static (string Key, string Code) Describe(InputActionBinding binding, bool shift)
	{
		if (binding >= InputActionBinding.KeyA && binding <= InputActionBinding.KeyZ)
		{
			var letter = (char)('a' + (binding - InputActionBinding.KeyA));
			var key = shift ? char.ToUpperInvariant(letter) : letter;
			return (key.ToString(), "Key" + char.ToUpperInvariant(letter));
		}

		if (binding >= InputActionBinding.Key0 && binding <= InputActionBinding.Key9)
		{
			var digit = (char)('0' + (binding - InputActionBinding.Key0));
			return (digit.ToString(), "Digit" + digit);
		}

		if (binding >= InputActionBinding.KeyNumpad0 && binding <= InputActionBinding.KeyNumpad9)
		{
			var digit = (char)('0' + (binding - InputActionBinding.KeyNumpad0));
			return (digit.ToString(), "Numpad" + digit);
		}

		return binding switch
		{
			InputActionBinding.KeySpace => (" ", "Space"),
			InputActionBinding.KeyEnter => ("Enter", "Enter"),
			InputActionBinding.KeyNumpadEnter => ("Enter", "NumpadEnter"),
			InputActionBinding.KeyEscape => ("Escape", "Escape"),
			InputActionBinding.KeyTab => ("Tab", "Tab"),
			InputActionBinding.KeyBackspace => ("Backspace", "Backspace"),
			InputActionBinding.KeyDelete => ("Delete", "Delete"),
			InputActionBinding.KeyInsert => ("Insert", "Insert"),
			InputActionBinding.KeyHome => ("Home", "Home"),
			InputActionBinding.KeyEnd => ("End", "End"),
			InputActionBinding.KeyPageUp => ("PageUp", "PageUp"),
			InputActionBinding.KeyPageDown => ("PageDown", "PageDown"),
			InputActionBinding.KeyArrowUp => ("ArrowUp", "ArrowUp"),
			InputActionBinding.KeyArrowDown => ("ArrowDown", "ArrowDown"),
			InputActionBinding.KeyArrowLeft => ("ArrowLeft", "ArrowLeft"),
			InputActionBinding.KeyArrowRight => ("ArrowRight", "ArrowRight"),
			InputActionBinding.KeyMinus => (shift ? "_" : "-", "Minus"),
			InputActionBinding.KeyEquals => (shift ? "+" : "=", "Equal"),
			InputActionBinding.KeyLeftBracket => (shift ? "{" : "[", "BracketLeft"),
			InputActionBinding.KeyRightBracket => (shift ? "}" : "]", "BracketRight"),
			InputActionBinding.KeyBackslash => (shift ? "|" : "\\", "Backslash"),
			InputActionBinding.KeySemicolon => (shift ? ":" : ";", "Semicolon"),
			InputActionBinding.KeyApostrophe => (shift ? "\"" : "'", "Quote"),
			InputActionBinding.KeyGrave => (shift ? "~" : "`", "Backquote"),
			InputActionBinding.KeyComma => (shift ? "<" : ",", "Comma"),
			InputActionBinding.KeyPeriod => (shift ? ">" : ".", "Period"),
			InputActionBinding.KeySlash => (shift ? "?" : "/", "Slash"),
			InputActionBinding.KeyCapsLock => ("CapsLock", "CapsLock"),
			InputActionBinding.KeyMenu => ("ContextMenu", "ContextMenu"),
			InputActionBinding.KeyNumpadDivide => ("/", "NumpadDivide"),
			InputActionBinding.KeyNumpadMultiply => ("*", "NumpadMultiply"),
			InputActionBinding.KeyNumpadSubtract => ("-", "NumpadSubtract"),
			InputActionBinding.KeyNumpadAdd => ("+", "NumpadAdd"),
			InputActionBinding.KeyNumpadDecimal => (".", "NumpadDecimal"),
			_ => Named(binding)
		};
	}

	/// <summary>Keys the UI acts on whenever something has focus, so gameplay never sees them then.</summary>
	public static bool IsNavigation(InputActionBinding binding)
	{
		return binding is InputActionBinding.KeyTab or
			InputActionBinding.KeyEnter or
			InputActionBinding.KeyNumpadEnter or
			InputActionBinding.KeySpace or
			InputActionBinding.KeyEscape or
			InputActionBinding.KeyArrowUp or
			InputActionBinding.KeyArrowDown or
			InputActionBinding.KeyArrowLeft or
			InputActionBinding.KeyArrowRight;
	}

	/// <summary>Keys that repeat while held, on the UI's own timer so every platform behaves the same.</summary>
	public static bool Repeats(InputActionBinding binding)
	{
		return binding is InputActionBinding.KeyBackspace or
			InputActionBinding.KeyDelete or
			InputActionBinding.KeyTab or
			InputActionBinding.KeyArrowUp or
			InputActionBinding.KeyArrowDown or
			InputActionBinding.KeyArrowLeft or
			InputActionBinding.KeyArrowRight;
	}

	private static (string Key, string Code) Named(InputActionBinding binding)
	{
		var name = binding.ToString();
		if (name.StartsWith("Key", StringComparison.Ordinal))
		{
			name = name[3..];
		}

		return (name, name);
	}
}
