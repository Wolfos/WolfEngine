using System.Numerics;

namespace WolfEngine.UI;

internal sealed class UiNode
{
	public string Name { get; set; } = string.Empty;
	public string? Text { get; set; }
	public long Identity { get; set; }
	public object? Key { get; set; }
	public bool Hovered { get; set; }
	public bool Active { get; set; }

	/// <summary>Whether this element has keyboard focus, which the <c>:focus</c> pseudo-class matches.</summary>
	public bool Focused { get; set; }
	public Dictionary<string, ulong> Events { get; } = new(StringComparer.Ordinal);
	public bool Disabled => Name is "button" or "input" && Attributes.TryGetValue("disabled", out var value) && value is not false;
	public int InteractionState => (Hovered ? 1 : 0) | (Active ? 2 : 0) | (Disabled ? 4 : 0) | (Focused ? 8 : 0);
	public Dictionary<string, object?> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
	public List<UiNode> Children { get; } = [];
	public ComputedStyle Style { get; set; } = ComputedStyle.Default;
	public float Left { get; set; }
	public float Top { get; set; }
	public float Width { get; set; }
	public float Height { get; set; }
	public UiTextLayout? TextLayout { get; set; }

	/// <summary>The texture an <c>&lt;img&gt;</c> element shows, resolved from its <c>src</c>.</summary>
	public Texture? Image { get; set; }
	public UiInsets ResolvedPadding { get; set; }

	/// <summary>
	/// Where the element is drawn and hit relative to its layout position: the sum of its ancestors' scroll offsets,
	/// negated, and any world anchor. Layout positions never include it, so scrolling and anchors skip Yoga.
	/// </summary>
	public Vector2 Translation { get; set; }

	/// <summary>
	/// The element's and its ancestors' CSS <c>transform</c>s combined, from its painted position
	/// (<see cref="PaintLeft"/>, <see cref="PaintTop"/>) to the screen, in logical pixels. Identity unless something
	/// above or at it is transformed; see <see cref="HasPaintTransform"/>.
	/// </summary>
	public Matrix3x2 PaintTransform { get; set; } = Matrix3x2.Identity;

	/// <summary>The inverse of <see cref="PaintTransform"/>, which takes a screen point into the element's own space.</summary>
	public Matrix3x2 PaintTransformInverse { get; set; } = Matrix3x2.Identity;

	/// <summary>Whether <see cref="PaintTransform"/> is anything but identity, so untransformed trees keep the fast paths.</summary>
	public bool HasPaintTransform { get; set; }

	/// <summary>Where a point of the element's own painted space appears on screen.</summary>
	public Vector2 ToScreen(Vector2 point) => HasPaintTransform ? Vector2.Transform(point, PaintTransform) : point;

	/// <summary>Not drawn and not hit, because it or an ancestor is anchored to a point that has no place on screen.</summary>
	public bool PaintHidden { get; set; }

	/// <summary>The opacity drawn this frame: <see cref="ComputedStyle.Opacity"/>, or a transition towards it.</summary>
	public float PaintOpacity { get; set; } = 1.0f;

	/// <summary>How far a scroll container's content is scrolled, in logical pixels.</summary>
	public Vector2 ScrollOffset { get; set; }

	/// <summary>The largest <see cref="ScrollOffset"/> the content allows; zero on an axis that does not overflow.</summary>
	public Vector2 ScrollMax { get; set; }

	/// <summary>The edit state of an <c>&lt;input&gt;</c>, or of the text node that shows its value.</summary>
	public UiTextEditState? TextEdit { get; set; }

	/// <summary>The text node an <c>&lt;input&gt;</c> shows its placeholder with, drawn dimmed.</summary>
	public bool IsPlaceholder { get; set; }

	public float PaintLeft => Left + Translation.X;
	public float PaintTop => Top + Translation.Y;

	public string? Id => Attributes.TryGetValue("id", out var value) ? value?.ToString() : null;
	public string? Classes => Attributes.TryGetValue("class", out var value) ? value?.ToString() : null;
	public bool IsText => string.Equals(Name, "#text", StringComparison.Ordinal);
	public bool IsImage => string.Equals(Name, "img", StringComparison.Ordinal);

	public void Reset(string name)
	{
		Name = name;
		Identity = 0; Key = null; Hovered = Active = false; Events.Clear();
		Focused = false;
		Translation = Vector2.Zero;
		PaintTransform = Matrix3x2.Identity;
		PaintTransformInverse = Matrix3x2.Identity;
		HasPaintTransform = false;
		PaintHidden = false;
		PaintOpacity = 1.0f;
		ScrollOffset = Vector2.Zero;
		ScrollMax = Vector2.Zero;
		TextEdit = null;
		IsPlaceholder = false;
		Text = null;
		TextLayout = null;
		Image = null;
		Attributes.Clear();
		Children.Clear();
		Style = ComputedStyle.Default;
		Left = 0;
		Top = 0;
		Width = 0;
		Height = 0;
		ResolvedPadding = default;
	}

	public int CountNodes()
	{
		var count = 1;
		for (var i = 0; i < Children.Count; i++) count += Children[i].CountNodes();
		return count;
	}
}

internal readonly record struct UiTreeChanges(
	bool CanRetain,
	bool LayoutChanged,
	bool IntrinsicSizeChanged,
	bool VisualChanged)
{
	public static UiTreeChanges Unchanged => new(true, false, false, false);
	public static UiTreeChanges Rebuild => new(false, true, true, true);
}

internal static class UiTreeReconciler
{
	public static UiTreeChanges Reconcile(UiNode retained, UiNode updated)
	{
		if (!string.Equals(retained.Name, updated.Name, StringComparison.Ordinal) ||
			retained.Children.Count != updated.Children.Count)
		{
			return UiTreeChanges.Rebuild;
		}

		var textChanged = !string.Equals(retained.Text, updated.Text, StringComparison.Ordinal);
		var imageChanged = ReferenceEquals(retained.Image, updated.Image) == false;
		var intrinsicSizeChanged = textChanged || ImageSizeChanged(retained.Image, updated.Image);
		var layoutChanged = !LayoutStyleEquals(retained.Style, updated.Style);
		var visualChanged = textChanged ||
			imageChanged ||
			retained.IsPlaceholder != updated.IsPlaceholder ||
			!Equals(retained.Style, updated.Style);
		retained.Text = updated.Text;
		retained.Image = updated.Image;
		retained.Identity = updated.Identity; retained.Key = updated.Key;
		retained.Hovered = updated.Hovered; retained.Active = updated.Active;
		retained.Focused = updated.Focused;
		retained.TextEdit = updated.TextEdit;
		retained.IsPlaceholder = updated.IsPlaceholder;
		retained.Events.Clear(); foreach (var pair in updated.Events) retained.Events[pair.Key] = pair.Value;
		retained.Style = updated.Style;
		retained.Attributes.Clear();
		foreach (var pair in updated.Attributes) retained.Attributes[pair.Key] = pair.Value;
		for (var i = 0; i < retained.Children.Count; i++)
		{
			var childChanges = Reconcile(retained.Children[i], updated.Children[i]);
			if (!childChanges.CanRetain) return UiTreeChanges.Rebuild;
			layoutChanged |= childChanges.LayoutChanged;
			intrinsicSizeChanged |= childChanges.IntrinsicSizeChanged;
			visualChanged |= childChanges.VisualChanged;
		}
		return new UiTreeChanges(true, layoutChanged, intrinsicSizeChanged, visualChanged);
	}

	/// <summary>An image only affects layout through its size, so swapping icons of one size skips Yoga.</summary>
	private static bool ImageSizeChanged(Texture? previous, Texture? next)
	{
		if (ReferenceEquals(previous, next))
		{
			return false;
		}

		if (previous is null || next is null)
		{
			return true;
		}

		return previous.Width != next.Width ||
		       previous.Height != next.Height;
	}

	internal static bool LayoutStyleEquals(ComputedStyle left, ComputedStyle right) =>
		left.Display == right.Display && left.Row == right.Row && left.Wrap == right.Wrap &&
		left.Absolute == right.Absolute && left.Width == right.Width && left.Height == right.Height &&
		left.MinWidth == right.MinWidth && left.MinHeight == right.MinHeight &&
		left.MaxWidth == right.MaxWidth && left.MaxHeight == right.MaxHeight &&
		left.Left == right.Left && left.Top == right.Top && left.Right == right.Right && left.Bottom == right.Bottom && left.FlexGrow == right.FlexGrow &&
		left.FlexShrink == right.FlexShrink && left.Gap == right.Gap && left.Padding == right.Padding &&
		left.Margin == right.Margin && left.JustifyContent == right.JustifyContent &&
		left.AlignItems == right.AlignItems && left.FontSize == right.FontSize && left.RootFontSize == right.RootFontSize && left.FontFamily == right.FontFamily &&
		left.LineHeight == right.LineHeight && left.LineHeightPixels == right.LineHeightPixels && left.NoWrap == right.NoWrap &&
		left.LetterSpacing == right.LetterSpacing &&
		left.ScrollX == right.ScrollX &&
		left.ScrollY == right.ScrollY;
}
