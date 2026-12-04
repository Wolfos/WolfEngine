using System.Globalization;
using System.Numerics;
using System.Text;

namespace WolfEngine.UI;

/// <summary>
/// The live value of one <c>&lt;input&gt;</c>, kept by element identity. Like a browser's DOM value it is edited
/// directly and only replaced when the component renders a different <c>value</c> attribute.
/// </summary>
internal sealed class UiTextEditState
{
	public string Text = string.Empty;

	/// <summary>Where typing goes, as a UTF-16 index.</summary>
	public int Caret;

	/// <summary>The other end of the selection; equal to <see cref="Caret"/> when nothing is selected.</summary>
	public int Anchor;

	/// <summary>The <c>value</c> attribute last rendered, so a re-render of the same value keeps the caret.</summary>
	public string? RenderedValue;

	/// <summary>The value when focus arrived or <c>onchange</c> last fired; <c>onchange</c> fires when it differs.</summary>
	public string CommittedText = string.Empty;

	/// <summary>Horizontal scroll of the text inside the field, to keep the caret in view.</summary>
	public float ScrollX;

	/// <summary>Real time of the last edit or caret move; the caret blinks from there.</summary>
	public double LastActivity;

	/// <summary>Whether the caret is drawn this frame: the field has focus and the blink is in its visible half.</summary>
	public bool CaretVisible;

	public bool Password;
	public int MaxLength = int.MaxValue;
	public bool ReadOnly;

	public float[] Stops = [0.0f];
	public string? StopsText;
	public ComputedStyle? StopsStyle;

	public int Generation;

	public int SelectionStart => Math.Min(Caret, Anchor);
	public int SelectionEnd => Math.Max(Caret, Anchor);
	public bool HasSelection => Caret != Anchor;

	/// <summary>What the field draws: the value, or bullets for a password.</summary>
	public string DisplayText => Password ? new string('*', Text.Length) : Text;
}

/// <summary>The editing operations of a single-line text field. Caret moves step over whole text elements.</summary>
internal static class UiTextEditing
{
	/// <summary>Replaces the selection with <paramref name="input"/>, dropping control characters and line breaks.</summary>
	public static bool Insert(UiTextEditState state, string input)
	{
		var filtered = Filter(input);
		if (filtered.Length == 0 && state.HasSelection == false)
		{
			return false;
		}

		var start = state.SelectionStart;
		var end = state.SelectionEnd;
		var available = state.MaxLength - (state.Text.Length - (end - start));
		if (available <= 0 && state.HasSelection == false)
		{
			return false;
		}

		if (filtered.Length > available)
		{
			var length = Math.Max(0, available);
			// Never keep half of a surrogate pair.
			if (length > 0 && char.IsHighSurrogate(filtered[length - 1]))
			{
				length--;
			}

			filtered = filtered[..length];
		}

		state.Text = string.Concat(state.Text.AsSpan(0, start), filtered, state.Text.AsSpan(end));
		state.Caret = start + filtered.Length;
		state.Anchor = state.Caret;
		return true;
	}

	/// <summary>Backspace: deletes the selection, or the text element (or word) before the caret.</summary>
	public static bool DeleteBackward(UiTextEditState state, bool word)
	{
		if (state.HasSelection)
		{
			return DeleteSelection(state);
		}

		if (state.Caret == 0)
		{
			return false;
		}

		var start = word
			? PreviousWord(state.Text, state.Caret)
			: PreviousBoundary(state.Text, state.Caret);
		state.Text = state.Text.Remove(start, state.Caret - start);
		state.Caret = start;
		state.Anchor = start;
		return true;
	}

	/// <summary>Delete: deletes the selection, or the text element (or word) after the caret.</summary>
	public static bool DeleteForward(UiTextEditState state, bool word)
	{
		if (state.HasSelection)
		{
			return DeleteSelection(state);
		}

		if (state.Caret >= state.Text.Length)
		{
			return false;
		}

		var end = word
			? NextWord(state.Text, state.Caret)
			: NextBoundary(state.Text, state.Caret);
		state.Text = state.Text.Remove(state.Caret, end - state.Caret);
		state.Anchor = state.Caret;
		return true;
	}

	/// <summary>
	/// Moves the caret one text element or word left or right. Without <paramref name="extend"/> a selection
	/// collapses to its edge first, as in a browser.
	/// </summary>
	public static void Move(UiTextEditState state, bool forward, bool word, bool extend)
	{
		if (extend == false && state.HasSelection && word == false)
		{
			state.Caret = forward ? state.SelectionEnd : state.SelectionStart;
			state.Anchor = state.Caret;
			return;
		}

		var next = forward
			? word ? NextWord(state.Text, state.Caret) : NextBoundary(state.Text, state.Caret)
			: word ? PreviousWord(state.Text, state.Caret) : PreviousBoundary(state.Text, state.Caret);
		MoveTo(state, next, extend);
	}

	public static void MoveTo(UiTextEditState state, int index, bool extend)
	{
		state.Caret = Math.Clamp(index, 0, state.Text.Length);
		if (extend == false)
		{
			state.Anchor = state.Caret;
		}
	}

	public static void SelectAll(UiTextEditState state)
	{
		state.Anchor = 0;
		state.Caret = state.Text.Length;
	}

	/// <summary>The nearest caret index to <paramref name="x"/>, in logical pixels from the start of the text.</summary>
	public static int IndexAt(UiTextEditState state, float x)
	{
		var best = 0;
		var bestDistance = float.PositiveInfinity;
		var stops = state.Stops;
		var count = Math.Min(stops.Length, state.Text.Length + 1);

		for (var i = 0; i < count; i++)
		{
			var distance = MathF.Abs(stops[i] - x);
			if (distance < bestDistance)
			{
				bestDistance = distance;
				best = i;
			}
		}

		return SnapToBoundary(state.Text, best);
	}

	public static int PreviousBoundary(string text, int index)
	{
		var previous = 0;
		var position = 0;

		while (position < index && position < text.Length)
		{
			previous = position;
			position += Math.Max(1, StringInfo.GetNextTextElementLength(text, position));
		}

		return previous;
	}

	public static int NextBoundary(string text, int index)
	{
		if (index >= text.Length)
		{
			return text.Length;
		}

		var position = SnapToBoundary(text, index);
		if (position > index)
		{
			return position;
		}

		return Math.Min(text.Length, position + Math.Max(1, StringInfo.GetNextTextElementLength(text, position)));
	}

	/// <summary>The text-element boundary at or before <paramref name="index"/>.</summary>
	public static int SnapToBoundary(string text, int index)
	{
		if (index <= 0 || index >= text.Length)
		{
			return Math.Clamp(index, 0, text.Length);
		}

		var position = 0;
		while (position < text.Length)
		{
			var next = position + Math.Max(1, StringInfo.GetNextTextElementLength(text, position));
			if (next > index)
			{
				return position;
			}

			position = next;
		}

		return text.Length;
	}

	private static int PreviousWord(string text, int index)
	{
		var position = index;
		while (position > 0 && char.IsWhiteSpace(text[position - 1]))
		{
			position--;
		}

		while (position > 0 && char.IsWhiteSpace(text[position - 1]) == false)
		{
			position--;
		}

		return position;
	}

	private static int NextWord(string text, int index)
	{
		var position = index;
		while (position < text.Length && char.IsWhiteSpace(text[position]))
		{
			position++;
		}

		while (position < text.Length && char.IsWhiteSpace(text[position]) == false)
		{
			position++;
		}

		return position;
	}

	private static bool DeleteSelection(UiTextEditState state)
	{
		var start = state.SelectionStart;
		state.Text = state.Text.Remove(start, state.SelectionEnd - start);
		state.Caret = start;
		state.Anchor = start;
		return true;
	}

	private static string Filter(string input)
	{
		var clean = true;
		foreach (var character in input)
		{
			if (char.IsControl(character))
			{
				clean = false;
				break;
			}
		}

		if (clean)
		{
			return input;
		}

		var builder = new StringBuilder(input.Length);
		foreach (var character in input)
		{
			if (char.IsControl(character) == false)
			{
				builder.Append(character);
			}
		}

		return builder.ToString();
	}
}

/// <summary>
/// Gives each text <c>&lt;input&gt;</c> its edit state, shows the value (or placeholder) as a text child, and keeps
/// the caret scrolled into view.
/// </summary>
internal sealed class UiTextInputController
{
	private const float PlaceholderAlpha = 0.5f;

	private readonly Dictionary<long, UiTextEditState> _states = [];
	private readonly List<long> _stale = [];
	private int _generation;

	/// <summary>Whether <paramref name="node"/> is an <c>&lt;input&gt;</c> that edits text.</summary>
	public static bool IsTextInput(UiNode node)
	{
		if (node.Name != "input")
		{
			return false;
		}

		var type = node.Attributes.TryGetValue("type", out var value) ? value?.ToString() : null;

		return type is null or "" or "text" or "search" or "email" or "url" or "tel" or "password" or "number";
	}

	public static float PlaceholderOpacity => PlaceholderAlpha;

	public UiTextEditState? Get(long identity)
	{
		return _states.TryGetValue(identity, out var state) ? state : null;
	}

	/// <summary>
	/// Called on every freshly built tree, before CSS: syncs each field from its attributes and adds the text child
	/// that shows its value.
	/// </summary>
	public void Decorate(UiNode root, RazorTreeRenderer renderer, long? focused)
	{
		_generation++;
		DecorateNode(root, renderer, focused);

		_stale.Clear();
		foreach (var pair in _states)
		{
			if (pair.Value.Generation != _generation)
			{
				_stale.Add(pair.Key);
			}
		}

		foreach (var identity in _stale)
		{
			_states.Remove(identity);
		}
	}

	private void DecorateNode(UiNode node, RazorTreeRenderer renderer, long? focused)
	{
		if (IsTextInput(node) && node.Identity != 0)
		{
			var state = Sync(node, focused == node.Identity);
			node.TextEdit = state;

			var display = state.Text.Length > 0
				? state.DisplayText
				: Attribute(node, "placeholder") ?? string.Empty;

			if (display.Length > 0)
			{
				var text = renderer.RentTextNode(display);
				text.TextEdit = state;
				text.IsPlaceholder = state.Text.Length == 0;
				node.Children.Add(text);
			}

			return;
		}

		for (var i = 0; i < node.Children.Count; i++)
		{
			DecorateNode(node.Children[i], renderer, focused);
		}
	}

	private UiTextEditState Sync(UiNode node, bool focused)
	{
		if (_states.TryGetValue(node.Identity, out var state) == false)
		{
			state = new UiTextEditState();
			_states.Add(node.Identity, state);
		}

		state.Generation = _generation;
		state.Password = Attribute(node, "type") == "password";
		state.ReadOnly = node.Attributes.TryGetValue("readonly", out var readOnly) && readOnly is not false;
		state.MaxLength = int.TryParse(Attribute(node, "maxlength"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLength) &&
			maxLength >= 0
				? maxLength
				: int.MaxValue;

		var value = Attribute(node, "value") ?? string.Empty;
		if (string.Equals(value, state.RenderedValue, StringComparison.Ordinal) == false)
		{
			state.RenderedValue = value;

			// A component echoing what was typed back (as @bind does) keeps the caret where it is.
			if (string.Equals(value, state.Text, StringComparison.Ordinal) == false)
			{
				state.Text = value;
				state.Caret = value.Length;
				state.Anchor = value.Length;
			}

			if (focused == false)
			{
				state.CommittedText = value;
			}
		}

		state.Caret = Math.Clamp(state.Caret, 0, state.Text.Length);
		state.Anchor = Math.Clamp(state.Anchor, 0, state.Text.Length);
		return state;
	}

	/// <summary>
	/// Measures the field's caret positions and scrolls its text so the caret stays inside the content box. Sets the
	/// input's <see cref="UiNode.ScrollOffset"/>, which moves its text child when drawn and hit.
	/// </summary>
	public void UpdateScroll(UiNode input, UiTextService text)
	{
		var state = input.TextEdit;
		if (state is null)
		{
			return;
		}

		var style = input.Children.Count > 0 ? input.Children[0].Style : input.Style;
		EnsureStops(state, style, text);

		var padding = input.ResolvedPadding;
		var contentWidth = MathF.Max(0, input.Width - padding.Left - padding.Right);
		var textWidth = state.Stops[Math.Min(state.Text.Length, state.Stops.Length - 1)];
		var caretX = state.Stops[Math.Min(state.Caret, state.Stops.Length - 1)];
		var caretWidth = 2.0f;

		if (caretX + caretWidth - state.ScrollX > contentWidth)
		{
			state.ScrollX = caretX + caretWidth - contentWidth;
		}

		if (caretX < state.ScrollX)
		{
			state.ScrollX = caretX;
		}

		var max = MathF.Max(0, textWidth + caretWidth - contentWidth);
		state.ScrollX = Math.Clamp(state.ScrollX, 0, max);
		input.ScrollOffset = new Vector2(state.ScrollX, 0);
		input.ScrollMax = new Vector2(max, 0);
	}

	/// <summary>
	/// The left edge of the field's text, in logical paint coordinates: where caret stop 0 is drawn.
	/// </summary>
	public static float TextOriginX(UiNode input)
	{
		if (input.Children.Count > 0 && input.Children[0].IsPlaceholder == false)
		{
			return input.Children[0].PaintLeft;
		}

		return input.PaintLeft + input.ResolvedPadding.Left;
	}

	/// <summary>The caret's vertical extent in logical paint coordinates: one line, centred in the content box.</summary>
	public static (float Top, float Bottom) LineExtent(UiNode input)
	{
		var padding = input.ResolvedPadding;
		var top = input.PaintTop + padding.Top;
		var bottom = input.PaintTop + input.Height - padding.Bottom;
		var center = (top + bottom) * 0.5f;
		var style = input.Children.Count > 0 ? input.Children[0].Style : input.Style;
		var half = style.FontSize * 0.6f;

		return (center - half, center + half);
	}

	private static void EnsureStops(UiTextEditState state, ComputedStyle style, UiTextService text)
	{
		var display = state.DisplayText;
		if (ReferenceEquals(state.StopsStyle, style) && string.Equals(state.StopsText, display, StringComparison.Ordinal))
		{
			return;
		}

		if (state.Stops.Length < display.Length + 1)
		{
			state.Stops = new float[Math.Max(display.Length + 1, state.Stops.Length * 2)];
		}

		text.CaretStops(display, style, state.Stops);
		state.StopsText = display;
		state.StopsStyle = style;
	}

	private static string? Attribute(UiNode node, string name)
	{
		return node.Attributes.TryGetValue(name, out var value) ? value?.ToString() : null;
	}
}
