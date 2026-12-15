using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using WolfEngine.Rendering;

namespace WolfEngine.UI;

internal enum UiLengthUnit { Auto, Pixels, Percent, ViewWidth, ViewHeight, Em, Rem }
internal enum UiTextAlign { Left, Center, Right }

internal readonly record struct UiLength(float Value, UiLengthUnit Unit)
{
	public static UiLength Auto => new(0, UiLengthUnit.Auto);
	public static UiLength Pixels(float value) => new(value, UiLengthUnit.Pixels);
}

internal sealed record ComputedStyle
{
	public static ComputedStyle Default { get; } = new();
	public bool Display { get; init; } = true;
	public bool Row { get; init; }
	public bool Wrap { get; init; }
	public bool Absolute { get; init; }
	public UiLength Width { get; init; } = UiLength.Auto;
	public UiLength Height { get; init; } = UiLength.Auto;
	public UiLength MinWidth { get; init; } = UiLength.Auto;
	public UiLength MinHeight { get; init; } = UiLength.Auto;
	public UiLength MaxWidth { get; init; } = UiLength.Auto;
	public UiLength MaxHeight { get; init; } = UiLength.Auto;
	public UiLength Left { get; init; } = UiLength.Auto;
	public UiLength Top { get; init; } = UiLength.Auto;
	public UiLength Right { get; init; } = UiLength.Auto;
	public UiLength Bottom { get; init; } = UiLength.Auto;
	public bool ClipOverflow { get; init; }

	/// <summary><c>overflow-x: auto | scroll</c>: the content scrolls horizontally, by wheel, drag or keyboard focus.</summary>
	public bool ScrollX { get; init; }

	/// <summary><c>overflow-y: auto | scroll</c>: the content scrolls vertically.</summary>
	public bool ScrollY { get; init; }
	public UiScrollbarWidth ScrollbarWidth { get; init; } = UiScrollbarWidth.Auto;
	public ColorRGBA ScrollbarThumb { get; init; } = new(1, 1, 1, 0.45f);
	public ColorRGBA ScrollbarTrack { get; init; } = new(0, 0, 0, 0);

	/// <summary><c>caret-color</c> of a text field; null is <c>auto</c>, the text colour.</summary>
	public ColorRGBA? CaretColor { get; init; }
	public bool PointerEvents { get; init; } = true;
	public float FlexGrow { get; init; }
	public float FlexShrink { get; init; } = 1;
	public float Gap { get; init; }
	public UiEdges Padding { get; init; } = UiEdges.Zero;
	public UiEdges Margin { get; init; } = UiEdges.Zero;
	public string JustifyContent { get; init; } = "flex-start";
	public string AlignItems { get; init; } = "stretch";
	public ColorRGBA Background { get; init; } = new(0, 0, 0, 0);

	/// <summary>
	/// <c>-wolf-image-tint</c>: multiplies the element's background image, border image and <c>&lt;img&gt;</c>, so one
	/// white texture can be drawn in any colour, as a Unity UI image's colour does. Not inherited; white leaves images as
	/// they are.
	/// </summary>
	public ColorRGBA ImageTint { get; init; } = ColorRGBA.White;
	public ColorRGBA Color { get; init; } = ColorRGBA.White;
	public float Opacity { get; init; } = 1;
	public float FontSize { get; init; } = 16;
	public float RootFontSize { get; init; } = 16;
	public string FontFamily { get; init; } = "";
	public float LineHeight { get; init; }
	public bool LineHeightPixels { get; init; }
	public bool NoWrap { get; init; }
	public UiTextAlign TextAlign { get; init; }

	/// <summary>
	/// <c>font-weight</c>, from 1 to 1000; <c>normal</c> is 400 and <c>bold</c> 700. Inherited. Fonts have one face, so
	/// 600 and above is synthesized by thickening the glyphs, as browsers do for a family without a bold face.
	/// </summary>
	public int FontWeight { get; init; } = 400;

	/// <summary>
	/// The horizontal shear of synthesized italic or oblique text, as the tangent of its angle, from <c>font-style</c>.
	/// Zero is upright. Inherited.
	/// </summary>
	public float FontSlant { get; init; }

	/// <summary><c>letter-spacing</c> in pixels, added after every character. Inherited as a computed length.</summary>
	public float LetterSpacing { get; init; }

	/// <summary>
	/// <c>-wolf-visible-characters</c>: how many characters of the element's text are drawn, from its start, as TextMesh
	/// Pro's <c>maxVisibleCharacters</c>. The text is laid out whole, so a typewriter effect never rewraps its lines.
	/// <see cref="int.MaxValue"/> draws it all. Inherited, so it reaches the element's text, which counts on its own in
	/// each text node. It changes nothing but what is drawn.
	/// </summary>
	public int VisibleCharacters { get; init; } = int.MaxValue;

	/// <summary><c>text-decoration: underline</c>: a line under each line of text, as wide as its characters. Inherited.</summary>
	public bool Underline { get; init; }

	/// <summary>
	/// <c>text-underline-offset</c>, in pixels: how far below the baseline the underline's top is. Null for 0.1 em.
	/// Inherited as a computed length.
	/// </summary>
	public float? UnderlineOffset { get; init; }

	/// <summary><c>text-decoration-thickness</c>, in pixels. Null for 0.05 em, at least a pixel. Inherited as a computed length.</summary>
	public float? UnderlineThickness { get; init; }
	public float BorderRadius { get; init; }

	/// <summary><see cref="BorderRadius"/> is a percentage of the box's smaller side, so 50% makes a circle.</summary>
	public bool BorderRadiusPercent { get; init; }

	/// <summary>A nine-slice image drawn over the box, from <c>border-image</c> and its longhands.</summary>
	public UiBorderImage BorderImage { get; init; } = UiBorderImage.None;

	/// <summary>How changes to <see cref="Opacity"/> animate, from <c>transition</c>.</summary>
	public UiOpacityTransition OpacityTransition { get; init; } = UiOpacityTransition.None;

	/// <summary>
	/// The reference inside <c>background-image: url(…)</c>, as authored: a project path or an
	/// <c>asset:</c> reference. Resolved to a texture when the frame is built.
	/// </summary>
	public string? BackgroundImage { get; init; }
	public UiBackgroundSize BackgroundSize { get; init; } = UiBackgroundSize.Auto;
	public UiBackgroundPosition BackgroundPosition { get; init; } = UiBackgroundPosition.TopLeft;
	public UiBackgroundRepeat BackgroundRepeat { get; init; } = UiBackgroundRepeat.Both;

	/// <summary>
	/// <c>transform</c>: moves, scales and rotates the element and its subtree where it is drawn and hit, after layout,
	/// so its siblings keep their places.
	/// </summary>
	public UiTransform Transform { get; init; } = UiTransform.None;

	/// <summary><c>transform-origin</c>, within the element's box. The CSS initial value is its centre.</summary>
	public UiBackgroundPosition TransformOrigin { get; init; } = UiTransforms.CenterOrigin;
}

internal sealed class CssStyleSheet
{
	private readonly record struct Declaration(string Name, string Value);
	private readonly record struct SimpleSelector(string? Tag, string? Id, string? Class, int States);
	// Only inherited values affect child declarations. Vector4 avoids ColorRGBA's
	// default boxed ValueType hash in the per-node, per-frame cache lookup.
	private readonly record struct InheritedStyleKey(float FontSize, float RootFontSize, string FontFamily,
		float LineHeight, bool LineHeightPixels, bool NoWrap, UiTextAlign TextAlign, bool PointerEvents, float Opacity, Vector4 Color,
		Vector4 CaretColor, int FontWeight, float FontSlant, float LetterSpacing, int VisibleCharacters, bool Underline,
		float? UnderlineOffset, float? UnderlineThickness);
	private readonly record struct StyleCacheKey(
		string Name,
		string? Id,
		string? Classes,
		string? InlineStyle,
		string? ParentName,
		string? ParentId,
		string? ParentClasses,
		bool ParentIsRoot,
		int State,
		int ParentState,
		InheritedStyleKey Inherited);
	private sealed record Rule(
		SimpleSelector Target,
		SimpleSelector? Parent,
		Declaration[] Declarations,
		int Specificity,
		int Order);

	private struct StyleAccumulator
	{
		public bool Display;
		public bool Row;
		public bool Wrap;
		public bool Absolute;
		public UiLength Width;
		public UiLength Height;
		public UiLength MinWidth;
		public UiLength MinHeight;
		public UiLength MaxWidth;
		public UiLength MaxHeight;
		public UiLength Left;
		public UiLength Top;
		public UiLength Right;
		public UiLength Bottom;
		public UiOverflow OverflowX;
		public UiOverflow OverflowY;
		public UiScrollbarWidth ScrollbarWidth;
		public ColorRGBA ScrollbarThumb;
		public ColorRGBA ScrollbarTrack;
		public ColorRGBA? CaretColor;
		public bool PointerEvents;
		public float FlexGrow;
		public float FlexShrink;
		public float Gap;
		public UiEdges Padding;
		public UiEdges Margin;
		public string JustifyContent;
		public string AlignItems;
		public ColorRGBA Background;
		public ColorRGBA ImageTint;
		public ColorRGBA Color;
		public float Opacity;
		public float FontSize;
		public float RootFontSize;
		public UiLength? FontSizeValue;
		public string FontFamily;
		public float LineHeight;
		public bool LineHeightPixels;
		public bool NoWrap;
		public UiTextAlign TextAlign;
		private readonly UiTextAlign _inheritedTextAlign;
		public int FontWeight;
		public float FontSlant;
		public float LetterSpacing;
		public UiLength? LetterSpacingValue;
		public int VisibleCharacters;
		public bool Underline;
		public float? UnderlineOffset;
		public UiLength? UnderlineOffsetValue;
		public float? UnderlineThickness;
		public UiLength? UnderlineThicknessValue;
		public float BorderRadius;
		public bool BorderRadiusPercent;
		public UiBorderImage BorderImage;
		public UiOpacityTransition OpacityTransition;
		public string? BackgroundImage;
		public UiBackgroundSize BackgroundSize;
		public UiBackgroundPosition BackgroundPosition;
		public UiBackgroundRepeat BackgroundRepeat;
		public UiTransform Transform;
		public UiBackgroundPosition TransformOrigin;

		public StyleAccumulator(ComputedStyle inherited)
		{
			Display = true;
			Row = false;
			Wrap = false;
			Absolute = false;
			Width = UiLength.Auto;
			Height = UiLength.Auto;
			MinWidth = UiLength.Auto;
			MinHeight = UiLength.Auto;
			MaxWidth = UiLength.Auto;
			MaxHeight = UiLength.Auto;
			Left = UiLength.Auto;
			Top = UiLength.Auto;
			Right = UiLength.Auto;
			Bottom = UiLength.Auto;
			OverflowX = UiOverflow.Visible;
			OverflowY = UiOverflow.Visible;
			ScrollbarWidth = UiScrollbarWidth.Auto;
			ScrollbarThumb = ComputedStyle.Default.ScrollbarThumb;
			ScrollbarTrack = ComputedStyle.Default.ScrollbarTrack;
			CaretColor = inherited.CaretColor;
			PointerEvents = inherited.PointerEvents;
			FlexGrow = 0;
			FlexShrink = 1;
			Gap = 0;
			Padding = UiEdges.Zero;
			Margin = UiEdges.Zero;
			JustifyContent = "flex-start";
			AlignItems = "stretch";
			Background = new ColorRGBA(0, 0, 0, 0);
			ImageTint = ColorRGBA.White;
			Color = inherited.Color;
			// Opacity is not inherited. The frame builder multiplies each element's opacity into its subtree, which is
			// what makes it a group alpha; inheriting it as well would apply a parent's opacity twice.
			Opacity = 1;
			FontSize = inherited.FontSize;
			RootFontSize = inherited.RootFontSize;
			FontSizeValue = null;
			FontFamily = inherited.FontFamily;
			LineHeight = inherited.LineHeight;
			LineHeightPixels = inherited.LineHeightPixels;
			NoWrap = inherited.NoWrap;
			TextAlign = _inheritedTextAlign = inherited.TextAlign;
			FontWeight = inherited.FontWeight;
			FontSlant = inherited.FontSlant;
			LetterSpacing = inherited.LetterSpacing;
			LetterSpacingValue = null;
			VisibleCharacters = inherited.VisibleCharacters;
			Underline = inherited.Underline;
			UnderlineOffset = inherited.UnderlineOffset;
			UnderlineOffsetValue = null;
			UnderlineThickness = inherited.UnderlineThickness;
			UnderlineThicknessValue = null;
			BorderRadius = 0;
			BorderRadiusPercent = false;
			BorderImage = UiBorderImage.None;
			OpacityTransition = UiOpacityTransition.None;
			BackgroundImage = null;
			BackgroundSize = UiBackgroundSize.Auto;
			BackgroundPosition = UiBackgroundPosition.TopLeft;
			BackgroundRepeat = UiBackgroundRepeat.Both;
			Transform = UiTransform.None;
			TransformOrigin = UiTransforms.CenterOrigin;
		}

		public void Apply(in Declaration declaration) => Apply(declaration.Name, declaration.Value);

		public void Apply(string name, string value)
		{
			switch (name)
			{
				case "display": Display = !value.Equals("none", StringComparison.OrdinalIgnoreCase); break;
				case "flex-direction": Row = value.StartsWith("row", StringComparison.OrdinalIgnoreCase); break;
				case "flex-wrap": Wrap = value.StartsWith("wrap", StringComparison.OrdinalIgnoreCase); break;
				case "position": Absolute = value.Equals("absolute", StringComparison.OrdinalIgnoreCase); break;
				case "width": Width = Length(value); break;
				case "height": Height = Length(value); break;
				case "min-width": MinWidth = Length(value); break;
				case "min-height": MinHeight = Length(value); break;
				case "max-width": MaxWidth = Length(value); break;
				case "max-height": MaxHeight = Length(value); break;
				case "left": Left = Length(value); break;
				case "top": Top = Length(value); break;
				case "right": Right = Length(value); break;
				case "bottom": Bottom = Length(value); break;
				case "inset": var inset = UiEdges.Parse(value); Top = inset.Top; Right = inset.Right; Bottom = inset.Bottom; Left = inset.Left; break;
				case "overflow":
				{
					var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
					OverflowX = ParseOverflow(parts[0]);
					OverflowY = ParseOverflow(parts[^1]);
					break;
				}

				case "overflow-x":
					OverflowX = ParseOverflow(value);
					break;

				case "overflow-y":
					OverflowY = ParseOverflow(value);
					break;

				case "scrollbar-width":
					ScrollbarWidth = value switch
					{
						"none" => UiScrollbarWidth.None,
						"thin" => UiScrollbarWidth.Thin,
						_ => UiScrollbarWidth.Auto
					};
					break;

				case "scrollbar-color":
				{
					if (value == "auto")
					{
						ScrollbarThumb = ComputedStyle.Default.ScrollbarThumb;
						ScrollbarTrack = ComputedStyle.Default.ScrollbarTrack;
						break;
					}

					var colors = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
					ScrollbarThumb = ParseColor(colors[0], ScrollbarThumb);
					ScrollbarTrack = ParseColor(colors[1], ScrollbarTrack);
					break;
				}

				case "caret-color":
					CaretColor = value == "auto"
						? null
						: ParseColor(value, Color);
					break;

				case "border-image":
					UiBorderImages.TryParseShorthand(value, out BorderImage);
					break;

				case "border-image-source":
				{
					UiBorderImages.TryParseSource(value, out var source);
					BorderImage = BorderImage with { Source = source };
					break;
				}

				case "border-image-slice":
				{
					UiBorderImages.TryParseSlice(value, out var slice, out var fill);
					BorderImage = BorderImage with { Slice = slice, Fill = fill };
					break;
				}

				case "border-image-width":
				{
					UiBorderImages.TryParseWidth(value, out var width);
					BorderImage = BorderImage with { Width = width };
					break;
				}

				case "border-image-repeat":
				{
					UiBorderImages.TryParseRepeat(value, out var horizontal, out var vertical);
					BorderImage = BorderImage with { RepeatX = horizontal, RepeatY = vertical };
					break;
				}

				case "transition":
					UiOpacityTransitions.TryParse(value, out OpacityTransition);
					break;
				case "flex-grow": FlexGrow = Number(value, FlexGrow); break;
				case "flex-shrink": FlexShrink = Number(value, FlexShrink); break;
				case "gap": Gap = Number(value, Gap); break;
				case "padding": Padding = UiEdges.Parse(value); break;
				case "padding-top": Padding = Padding with { Top = Length(value) }; break;
				case "padding-right": Padding = Padding with { Right = Length(value) }; break;
				case "padding-bottom": Padding = Padding with { Bottom = Length(value) }; break;
				case "padding-left": Padding = Padding with { Left = Length(value) }; break;
				case "margin": Margin = UiEdges.Parse(value); break;
				case "margin-top": Margin = Margin with { Top = Length(value) }; break;
				case "margin-right": Margin = Margin with { Right = Length(value) }; break;
				case "margin-bottom": Margin = Margin with { Bottom = Length(value) }; break;
				case "margin-left": Margin = Margin with { Left = Length(value) }; break;
				case "justify-content": JustifyContent = value; break;
				case "align-items": AlignItems = value; break;
				case "background-color": Background = ParseColor(value, Background); break;
				case "-wolf-image-tint":
					ImageTint = ParseColor(value, ImageTint);
					break;

				case "color": Color = value.Equals("inherit", StringComparison.OrdinalIgnoreCase)
					? Color
					: ParseColor(value, Color); break;
				case "opacity": Opacity = Math.Clamp(Number(value, Opacity), 0, 1); break;
				case "font-size": FontSizeValue = value == "inherit" ? null : Length(value); break;
				case "font-weight":
					FontWeight = ParseFontWeight(value, FontWeight);
					break;

				case "font-style":
					FontSlant = ParseFontSlant(value, FontSlant);
					break;

				case "letter-spacing":
					LetterSpacingValue = value switch
					{
						"inherit" => null,
						"normal" => UiLength.Pixels(0),
						_ => Length(value)
					};
					break;

				case "-wolf-visible-characters":
					VisibleCharacters = ParseVisibleCharacters(value, VisibleCharacters);
					break;

				case "text-decoration":
				case "text-decoration-line":
					Underline = value == "underline";
					break;

				case "text-underline-offset":
					if (value == "auto")
					{
						UnderlineOffset = null;
					}
					else
					{
						UnderlineOffsetValue = Length(value);
					}

					break;

				case "text-decoration-thickness":
					if (value == "auto")
					{
						UnderlineThickness = null;
					}
					else
					{
						UnderlineThicknessValue = Length(value);
					}

					break;

				case "font-family": if (!value.Equals("inherit", StringComparison.OrdinalIgnoreCase)) FontFamily = value; break;
				case "line-height":
					LineHeight = value == "normal" ? 0 : Math.Max(0, Number(value, LineHeight));
					LineHeightPixels = value.EndsWith("px", StringComparison.OrdinalIgnoreCase); break;
				case "white-space": NoWrap = value is "nowrap" or "pre"; break;
				case "pointer-events": PointerEvents = value == "auto"; break;
				case "text-align": TextAlign = value switch
				{
					"center" => UiTextAlign.Center,
					"right" => UiTextAlign.Right,
					"inherit" => _inheritedTextAlign,
					_ => UiTextAlign.Left
				}; break;
				case "border-radius":
					BorderRadius = Number(value, BorderRadius);
					BorderRadiusPercent = value.EndsWith('%');
					break;

				case "background-image":
					UiBackgrounds.TryParseImage(value, out BackgroundImage);
					break;

				case "background-size":
					UiBackgrounds.TryParseSize(value, out BackgroundSize);
					break;

				case "background-position":
					UiBackgrounds.TryParsePosition(value, out BackgroundPosition);
					break;

				case "background-repeat":
					UiBackgrounds.TryParseRepeat(value, out BackgroundRepeat);
					break;

				case "transform":
					UiTransform.TryParse(value, out Transform);
					break;

				case "transform-origin":
					UiBackgrounds.TryParsePosition(value, out TransformOrigin);
					break;
			}
		}

		public ComputedStyle Build(float vw, float vh, bool isRoot)
		{
			if (FontSizeValue is { } length) FontSize = UiCssValues.Resolve(length, vw, vh, FontSize, isRoot ? 16 : RootFontSize, FontSize);
			if (isRoot) RootFontSize = FontSize;
			if (UnderlineOffsetValue is { } underlineOffset)
			{
				UnderlineOffset = UiCssValues.Resolve(underlineOffset, vw, vh, FontSize, RootFontSize, FontSize);
			}

			if (UnderlineThicknessValue is { } underlineThickness)
			{
				UnderlineThickness = UiCssValues.Resolve(underlineThickness, vw, vh, FontSize, RootFontSize, FontSize);
			}

			if (LetterSpacingValue is { } spacing)
			{
				LetterSpacing = UiCssValues.Resolve(spacing, vw, vh, FontSize, RootFontSize, FontSize);
			}

			return new()
		{
			Display = Display,
			Row = Row,
			Wrap = Wrap,
			Absolute = Absolute,
			Width = Width,
			Height = Height,
			MinWidth = MinWidth,
			MinHeight = MinHeight,
			MaxWidth = MaxWidth,
			MaxHeight = MaxHeight,
			Left = Left,
			Top = Top,
			Right = Right,
			Bottom = Bottom,
			ClipOverflow = OverflowX != UiOverflow.Visible || OverflowY != UiOverflow.Visible,
			ScrollX = OverflowX == UiOverflow.Scroll,
			ScrollY = OverflowY == UiOverflow.Scroll,
			ScrollbarWidth = ScrollbarWidth,
			ScrollbarThumb = ScrollbarThumb,
			ScrollbarTrack = ScrollbarTrack,
			CaretColor = CaretColor,
			PointerEvents = PointerEvents,
			FlexGrow = FlexGrow,
			FlexShrink = FlexShrink,
			Gap = Gap,
			Padding = Padding,
			Margin = Margin,
			JustifyContent = JustifyContent,
			AlignItems = AlignItems,
			Background = Background,
			ImageTint = ImageTint,
			Color = Color,
			Opacity = Opacity,
			FontSize = FontSize,
			RootFontSize = RootFontSize,
			FontFamily = FontFamily,
			LineHeight = LineHeight,
			LineHeightPixels = LineHeightPixels,
			NoWrap = NoWrap,
			TextAlign = TextAlign,
			FontWeight = FontWeight,
			FontSlant = FontSlant,
			LetterSpacing = LetterSpacing,
			VisibleCharacters = VisibleCharacters,
			Underline = Underline,
			UnderlineOffset = UnderlineOffset,
			UnderlineThickness = UnderlineThickness,
			BorderRadius = BorderRadius,
			BorderRadiusPercent = BorderRadiusPercent,
			BorderImage = BorderImage,
			OpacityTransition = OpacityTransition,
			BackgroundImage = BackgroundImage,
			BackgroundSize = BackgroundSize,
			BackgroundPosition = BackgroundPosition,
			BackgroundRepeat = BackgroundRepeat,
			Transform = Transform,
			TransformOrigin = TransformOrigin
		};
		}
	}

	private readonly Rule[] _rules;
	public IReadOnlyDictionary<string, string> FontSources { get; private init; } = new Dictionary<string, string>();
	private readonly Dictionary<StyleCacheKey, ComputedStyle> _styleCache = [];
	private readonly HashSet<(string Name, string Value)> _warned = [];
	private readonly List<string> _diagnostics = [];
	public IReadOnlyList<string> Diagnostics => _diagnostics;
	private float _viewportWidth = -1, _viewportHeight = -1;
	private ComputedStyle? _defaultStyle;

	private CssStyleSheet(List<Rule> rules)
	{
		rules.Sort(static (left, right) => left.Specificity != right.Specificity
			? left.Specificity.CompareTo(right.Specificity)
			: left.Order.CompareTo(right.Order));
		_rules = rules.ToArray();
	}

	public static CssStyleSheet Empty => new([]);

	/// <summary>
	/// Rules every stylesheet starts with, the way a browser's user-agent stylesheet does. Authored rules for the same
	/// selectors come later, so they win.
	/// </summary>
	private const string UserAgentCss = """
		input {
			width: 12em;
			min-height: 1.4em;
			flex-direction: row;
			align-items: center;
			overflow: hidden;
			white-space: pre;
		}
		""";

	public static CssStyleSheet Parse(string css)
	{
		css = UserAgentCss + "\n" + (css ?? string.Empty);
		css = Regex.Replace(css, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
		var rules = new List<Rule>();
		var order = 0;
		var fonts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var rejected = new List<Declaration>();
		foreach (Match match in Regex.Matches(css, @"(?<selector>[^{}]+)\{(?<body>[^{}]*)\}"))
		{
			var declarationList = new List<Declaration>();
			foreach (var source in match.Groups["body"].Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
			{
				var separator = source.IndexOf(':');
				if (separator <= 0) continue;
				var name = source[..separator].Trim().ToLowerInvariant();
				var value = source[(separator + 1)..].Trim();
				declarationList.Add(new Declaration(name, KeepsCase(name) ? value : value.ToLowerInvariant()));
			}

			var declarations = declarationList.ToArray();
			if (match.Groups["selector"].Value.Trim().Equals("@font-face", StringComparison.OrdinalIgnoreCase))
			{
				var family = declarations.FirstOrDefault(d => d.Name == "font-family").Value?.Trim('\'', '"');
				var source = AssetPipeline.FontSourceReferences.Find("@font-face {" + match.Groups["body"].Value + "}").FirstOrDefault();
				if (string.IsNullOrWhiteSpace(family) || source is null) throw new FormatException("@font-face requires font-family and a project asset URL.");
				fonts[family] = source;
				foreach (var declaration in declarations) if (declaration.Name is not ("font-family" or "src")) rejected.Add(declaration);
				continue;
			}
			declarations = declarations.Where(d => { if (Valid(d.Name, d.Value)) return true; rejected.Add(d); return false; }).ToArray();
			foreach (var selectorSource in match.Groups["selector"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
			{
				var selector = selectorSource.Trim();
				var parts = selector.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
				if (parts.Length == 0) continue;
				var target = ParseSimpleSelector(parts[^1]);
				SimpleSelector? parent = parts.Length > 1 ? ParseSimpleSelector(parts[^2]) : null;
				rules.Add(new Rule(target, parent, declarations, Specificity(selector), order++));
			}
		}
		var sheet = new CssStyleSheet(rules) { FontSources = fonts };
		foreach (var declaration in rejected) sheet.Warn(declaration.Name, declaration.Value);
		return sheet;
	}

	public void Apply(UiNode root, float viewportWidth, float viewportHeight)
	{
		if (_viewportWidth != viewportWidth || _viewportHeight != viewportHeight)
		{
			_styleCache.Clear(); _viewportWidth = viewportWidth; _viewportHeight = viewportHeight;
		}
		_defaultStyle ??= ComputedStyle.Default with { FontFamily = FontSources.Keys.FirstOrDefault() ?? "" };
		ApplyNode(root, null, false, viewportWidth, viewportHeight);
	}

	private void ApplyNode(UiNode node, UiNode? parent, bool parentIsRoot, float vw, float vh)
	{
		var inherited = parent?.Style ?? _defaultStyle!;
		var inlineStyle = node.Attributes.TryGetValue("style", out var inlineValue) && inlineValue is not null
			? inlineValue.ToString()
			: null;
		var cacheKey = new StyleCacheKey(
			node.Name,
			node.Id,
			node.Classes,
			inlineStyle,
			parent?.Name,
			parent?.Id,
			parent?.Classes,
			parentIsRoot,
			node.InteractionState,
			parent?.InteractionState ?? 0,
			new InheritedStyleKey(inherited.FontSize, inherited.RootFontSize, inherited.FontFamily,
				inherited.LineHeight, inherited.LineHeightPixels, inherited.NoWrap, inherited.TextAlign, inherited.PointerEvents, inherited.Opacity,
				new Vector4(inherited.Color.R, inherited.Color.G, inherited.Color.B, inherited.Color.A),
				inherited.CaretColor is { } caret
					? new Vector4(caret.R, caret.G, caret.B, caret.A)
					: new Vector4(-1),
				inherited.FontWeight,
				inherited.FontSlant,
				inherited.LetterSpacing,
				inherited.VisibleCharacters,
				inherited.Underline,
				inherited.UnderlineOffset,
				inherited.UnderlineThickness));
		var cacheable = inlineStyle is null;
		if (!cacheable || !_styleCache.TryGetValue(cacheKey, out var style))
		{
			var accumulator = new StyleAccumulator(inherited);
			for (var ruleIndex = 0; ruleIndex < _rules.Length; ruleIndex++)
			{
				var rule = _rules[ruleIndex];
				if (!Matches(node, parent, parentIsRoot, rule)) continue;
				for (var declarationIndex = 0; declarationIndex < rule.Declarations.Length; declarationIndex++)
					accumulator.Apply(rule.Declarations[declarationIndex]);
			}

			if (inlineStyle is not null) ApplyInline(inlineStyle, ref accumulator);
			style = accumulator.Build(vw, vh, parent is null);
			if (cacheable) _styleCache.Add(cacheKey, style);
		}

		node.Style = style;
		for (var i = 0; i < node.Children.Count; i++) ApplyNode(node.Children[i], node, parent is null, vw, vh);
	}

	private void ApplyInline(string inlineStyle, ref StyleAccumulator accumulator)
	{
		foreach (var source in inlineStyle.Split(';', StringSplitOptions.RemoveEmptyEntries))
		{
			var separator = source.IndexOf(':');
			if (separator <= 0) continue;
			var name = source[..separator].Trim().ToLowerInvariant();
			var value = source[(separator + 1)..].Trim();
			if (KeepsCase(name) == false) value = value.ToLowerInvariant();
			if (Valid(name, value)) accumulator.Apply(name, value);
			else Warn(name, value);
		}
	}

	private void Warn(string name, string value)
	{
		if (!_warned.Add((name, value))) return;
		var message = $"[Gameplay UI CSS] Unsupported property or value '{name}: {value}'; declaration ignored.";
		_diagnostics.Add(message);
		Console.Error.WriteLine(message);
	}

	/// <summary>Values that name something case-sensitive, such as a font family or an asset path.</summary>
	private static bool KeepsCase(string name)
	{
		return name is "font-family" or "src" or "background-image" or "border-image" or "border-image-source";
	}

	private static bool Valid(string name, string value)
	{
		bool LengthValue(bool auto, bool negative) => UiCssValues.TryLength(value, out var length) &&
			(length.Unit == UiLengthUnit.Auto ? auto : negative || length.Value >= 0);
		bool Edges(bool auto, bool negative)
		{
			var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
			return parts.Length is >= 1 and <= 4 && parts.All(p => UiCssValues.TryLength(p, out var length) &&
				(length.Unit == UiLengthUnit.Auto ? auto : negative || length.Value >= 0));
		}
		bool Scalar() => float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && float.IsFinite(number) && number >= 0;
		switch (name)
		{
			case "display": return value is "flex" or "none";
			case "flex-direction": return value is "row" or "column";
			case "flex-wrap": return value is "wrap" or "nowrap";
			case "position": return value is "relative" or "absolute";
			case "overflow":
			{
				var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
				return parts.Length is 1 or 2 && parts.All(ValidOverflow);
			}

			case "overflow-x":
			case "overflow-y":
				return ValidOverflow(value);

			case "scrollbar-width":
				return value is "auto" or "thin" or "none";

			case "scrollbar-color":
			{
				if (value == "auto")
				{
					return true;
				}

				var colors = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
				return colors.Length == 2 && colors.All(ValidColor);
			}

			case "caret-color":
				return value == "auto" || ValidColor(value);

			case "border-image":
				return UiBorderImages.TryParseShorthand(value, out _);

			case "border-image-source":
				return UiBorderImages.TryParseSource(value, out _);

			case "border-image-slice":
				return UiBorderImages.TryParseSlice(value, out _, out _);

			case "border-image-width":
				return UiBorderImages.TryParseWidth(value, out _);

			case "border-image-repeat":
				return UiBorderImages.TryParseRepeat(value, out _, out _);

			case "transition":
				return UiOpacityTransitions.TryParse(value, out _);

			case "border-radius":
			{
				if (UiCssValues.TryLength(value, out var radius) == false || radius.Value < 0)
				{
					return false;
				}

				return radius.Unit is UiLengthUnit.Pixels or UiLengthUnit.Percent;
			}

			case "justify-content": return value is "flex-start" or "center" or "flex-end" or "space-between" or "space-around" or "space-evenly";
			case "align-items": return value is "stretch" or "flex-start" or "center" or "flex-end";
			case "width": case "height": case "min-width": case "min-height": case "max-width": case "max-height": return LengthValue(true, false);
			case "left": case "top": case "right": case "bottom": return LengthValue(true, true);
			case "inset": return Edges(true, true);
			case "padding": return Edges(false, false);
			case "margin": return Edges(true, true);
			case "padding-top": case "padding-right": case "padding-bottom": case "padding-left": return LengthValue(false, false);
			case "margin-top": case "margin-right": case "margin-bottom": case "margin-left": return LengthValue(true, true);
			case "font-size": return value == "inherit" || LengthValue(false, false);
			case "font-family": return value.Length > 0;
			case "font-weight":
				return value is "normal" or "bold" or "inherit" ||
				       int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var weight) &&
				       weight is >= 1 and <= 1000;

			case "font-style":
				return TryParseFontSlant(value, out _);

			case "letter-spacing":
				return value is "normal" or "inherit" || LengthValue(false, true);

			case "text-decoration":
			case "text-decoration-line":
				return value is "underline" or "none";

			case "text-underline-offset":
			case "text-decoration-thickness":
				return value == "auto" || LengthValue(false, true);

			case "-wolf-visible-characters":
				return value == "all" ||
				       int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);

			case "flex-grow": case "flex-shrink": case "opacity": return Scalar();
			case "gap": return LengthValue(false, false) && Length(value).Unit == UiLengthUnit.Pixels;
			case "line-height": return value == "normal" || Scalar() || value.EndsWith("px", StringComparison.Ordinal) && LengthValue(false, false);
			case "white-space": return value is "normal" or "nowrap" or "pre";
			case "pointer-events": return value is "auto" or "none";
			case "text-align": return value is "left" or "center" or "right" or "inherit";
			case "background-image": return UiBackgrounds.TryParseImage(value, out _);
			case "background-size": return UiBackgrounds.TryParseSize(value, out _);
			case "background-position": return UiBackgrounds.TryParsePosition(value, out _);
			case "background-repeat": return UiBackgrounds.TryParseRepeat(value, out _);
			case "transform": return UiTransform.TryParse(value, out _);
			case "transform-origin": return UiBackgrounds.TryParsePosition(value, out _);
			case "color": case "background-color": case "-wolf-image-tint":
				return ValidColor(value) || name == "color" && value == "inherit";
			default: return false;
		}
	}

	/// <summary><c>all</c> or a count of characters, as <see cref="ComputedStyle.VisibleCharacters"/>.</summary>
	private static int ParseVisibleCharacters(string value, int fallback)
	{
		if (value == "all")
		{
			return int.MaxValue;
		}

		return int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count)
			? count
			: fallback;
	}

	private static UiOverflow ParseOverflow(string value) => value switch
	{
		"hidden" or "clip" => UiOverflow.Hidden,
		"auto" or "scroll" => UiOverflow.Scroll,
		_ => UiOverflow.Visible
	};

	private static bool ValidOverflow(string value)
	{
		return value is "visible" or "hidden" or "clip" or "auto" or "scroll";
	}

	private static bool ValidColor(string value)
	{
		return value is "white" or "black" or "transparent" ||
			value.Length is 7 or 9 &&
			value[0] == '#' &&
			uint.TryParse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);
	}

	private static float Number(string value, float fallback) =>
		float.TryParse(TrimUnit(value.AsSpan()), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
			? parsed
			: fallback;

	private static UiLength Length(string value) => UiCssValues.Length(value);

	/// <summary>The slant browsers give synthesized italic: an oblique of 14 degrees.</summary>
	private static readonly float SynthesizedItalicSlant = MathF.Tan(14.0f * MathF.PI / 180.0f);

	private static int ParseFontWeight(string value, int inherited)
	{
		return value switch
		{
			"normal" => 400,
			"bold" => 700,
			"inherit" => inherited,
			_ => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var weight)
				? Math.Clamp(weight, 1, 1000)
				: inherited
		};
	}

	private static float ParseFontSlant(string value, float inherited)
	{
		if (value == "inherit") return inherited;

		return TryParseFontSlant(value, out var slant)
			? slant
			: inherited;
	}

	/// <summary>
	/// <c>normal</c>, <c>italic</c>, or <c>oblique</c> with an optional angle between -90 and 90 degrees, as the
	/// tangent of the angle.
	/// </summary>
	private static bool TryParseFontSlant(string value, out float slant)
	{
		slant = 0;
		var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length == 1 && parts[0] is "normal" or "inherit") return true;

		if (parts.Length == 1 && parts[0] is "italic" or "oblique")
		{
			slant = SynthesizedItalicSlant;

			return true;
		}

		if (parts.Length != 2 || parts[0] != "oblique" || parts[1].EndsWith("deg", StringComparison.Ordinal) == false) return false;

		if (float.TryParse(parts[1][..^3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var degrees) == false ||
		    degrees is < -90 or > 90)
		{
			return false;
		}

		slant = MathF.Tan(degrees * MathF.PI / 180.0f);

		return true;
	}

	private static ReadOnlySpan<char> TrimUnit(ReadOnlySpan<char> value)
	{
		value = value.Trim();
		var end = value.Length;
		while (end > 0 && value[end - 1] is 'p' or 'P' or 'x' or 'X' or '%' or 'v' or 'V' or 'w' or 'W' or
		       'h' or 'H' or 'e' or 'E' or 'm' or 'M' or 'r' or 'R') end--;
		return value[..end];
	}

	private static ColorRGBA ParseColor(string value, ColorRGBA fallback)
	{
		var span = value.AsSpan().Trim();
		if (span.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return new ColorRGBA(0, 0, 0, 0);
		if (span.Equals("white", StringComparison.OrdinalIgnoreCase)) return ColorRGBA.White;
		if (span.Equals("black", StringComparison.OrdinalIgnoreCase)) return new ColorRGBA(0, 0, 0, 1);
		if (span.Length is 7 or 9 && span[0] == '#' &&
		    uint.TryParse(span[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgba))
		{
			if (span.Length == 7) rgba = (rgba << 8) | 0xff;
			return new ColorRGBA(((rgba >> 24) & 255) / 255f, ((rgba >> 16) & 255) / 255f,
				((rgba >> 8) & 255) / 255f, (rgba & 255) / 255f);
		}
		return fallback;
	}

	private static int Specificity(string selector)
	{
		var specificity = 1;
		for (var i = 0; i < selector.Length; i++)
			specificity += selector[i] == '#' ? 100 : selector[i] is '.' or ':' ? 10 : 0;
		return specificity;
	}

	private static bool Matches(UiNode node, UiNode? parent, bool parentIsRoot, Rule rule) =>
		(rule.Target.Tag != ":root" || parent is null) &&
		MatchesSimple(node, rule.Target) &&
		(rule.Parent is not { } parentSelector || parent is not null &&
			(parentSelector.Tag != ":root" || parentIsRoot) && MatchesSimple(parent, parentSelector));

	private static bool MatchesSimple(UiNode node, SimpleSelector selector)
	{
		if ((node.InteractionState & selector.States) != selector.States) return false;
		if (selector.Tag is { Length: > 0 } tag && tag is not ("*" or ":root") &&
		    !string.Equals(tag, node.Name, StringComparison.OrdinalIgnoreCase)) return false;
		if (selector.Id is not null && !string.Equals(selector.Id, node.Id, StringComparison.Ordinal)) return false;
		return selector.Class is null || ContainsClass(node.Classes, selector.Class);
	}

	private static SimpleSelector ParseSimpleSelector(string selector)
	{
		var states = 0;
		foreach (var (pseudo, bit) in new[] { (":hover", 1), (":active", 2), (":disabled", 4), (":focus", 8) })
		{
			if (selector.Contains(pseudo, StringComparison.Ordinal)) { states |= bit; selector = selector.Replace(pseudo, "", StringComparison.Ordinal); }
		}
		var idIndex = selector.IndexOf('#');
		var classIndex = selector.IndexOf('.');
		var tagEnd = selector.Length;
		if (idIndex >= 0) tagEnd = idIndex;
		if (classIndex >= 0 && classIndex < tagEnd) tagEnd = classIndex;
		var tag = tagEnd == 0 ? null : selector[..tagEnd];
		string? id = null;
		if (idIndex >= 0)
		{
			var end = classIndex > idIndex ? classIndex : selector.Length;
			id = selector[(idIndex + 1)..end];
		}
		var className = classIndex >= 0 ? selector[(classIndex + 1)..] : null;
		return new SimpleSelector(tag, id, className, states);
	}

	private static bool ContainsClass(string? classes, string required)
	{
		if (string.IsNullOrEmpty(classes)) return false;
		var span = classes.AsSpan();
		var position = 0;
		while (position < span.Length)
		{
			while (position < span.Length && char.IsWhiteSpace(span[position])) position++;
			var start = position;
			while (position < span.Length && !char.IsWhiteSpace(span[position])) position++;
			if (span[start..position].Equals(required, StringComparison.Ordinal)) return true;
		}
		return false;
	}
}
