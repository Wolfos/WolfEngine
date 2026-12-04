using System.Numerics;

namespace WolfEngine.UI;

/// <summary>How a nine-slice edge or centre fills its part of the box, from <c>border-image-repeat</c>.</summary>
internal enum UiBorderImageRepeat
{
	/// <summary>One copy, scaled to the part's length.</summary>
	Stretch,

	/// <summary>Tiles at the edge's scale, centred, with partial tiles cut at both ends.</summary>
	Repeat,

	/// <summary>Whole tiles, scaled so a whole number of them fills the part exactly.</summary>
	Round
}

/// <summary>
/// A nine-slice image: <c>border-image</c> without borders. The texture is cut into corners, edges and a centre by
/// <see cref="Slice"/>, and drawn over the element's box with corners of <see cref="Width"/>.
/// </summary>
/// <param name="Source">The reference inside <c>url(…)</c>, or null for <c>none</c>.</param>
/// <param name="Slice">How far in from each side of the texture to cut: unitless texture pixels, or percentages.</param>
/// <param name="Fill">Whether the centre is drawn. CSS leaves it out unless <c>fill</c> is given.</param>
/// <param name="Width">How wide each side is drawn on the box. <c>auto</c> is the slice, in CSS pixels.</param>
internal sealed record UiBorderImage(
	string? Source,
	UiEdges Slice,
	bool Fill,
	UiEdges Width,
	UiBorderImageRepeat RepeatX,
	UiBorderImageRepeat RepeatY)
{
	public static UiBorderImage None { get; } = new(
		null,
		new UiEdges(Percent(100), Percent(100), Percent(100), Percent(100)),
		false,
		new UiEdges(UiLength.Auto, UiLength.Auto, UiLength.Auto, UiLength.Auto),
		UiBorderImageRepeat.Stretch,
		UiBorderImageRepeat.Stretch);

	private static UiLength Percent(float value) => new(value, UiLengthUnit.Percent);
}

/// <summary>Parses <c>border-image</c> and its longhands, and lays a nine-slice image out over a box.</summary>
internal static class UiBorderImages
{
	/// <summary>Past this many tiles on one axis of one part, the part is stretched instead.</summary>
	private const int MaxTilesPerAxis = 256;

	public static bool TryParseSource(string value, out string? source)
	{
		return UiBackgrounds.TryParseImage(value, out source);
	}

	/// <summary>One to four unitless numbers or percentages, and optionally <c>fill</c> anywhere among them.</summary>
	public static bool TryParseSlice(string value, out UiEdges slice, out bool fill)
	{
		slice = UiBorderImage.None.Slice;
		fill = false;
		var values = new List<UiLength>(4);

		foreach (var part in Split(value))
		{
			if (part == "fill")
			{
				if (fill)
				{
					return false;
				}

				fill = true;
				continue;
			}

			if (UiCssValues.TryLength(part, out var length) == false ||
			    length.Unit is not (UiLengthUnit.Pixels or UiLengthUnit.Percent) ||
			    part.EndsWith("px", StringComparison.OrdinalIgnoreCase) ||
			    length.Value < 0)
			{
				return false;
			}

			values.Add(length);
		}

		if (values.Count is < 1 or > 4)
		{
			return false;
		}

		slice = Edges(values);
		return true;
	}

	/// <summary>One to four lengths or <c>auto</c>. A unitless number is pixels, as elsewhere in gameplay CSS.</summary>
	public static bool TryParseWidth(string value, out UiEdges width)
	{
		width = UiBorderImage.None.Width;
		var values = new List<UiLength>(4);

		foreach (var part in Split(value))
		{
			if (UiCssValues.TryLength(part, out var length) == false ||
			    length.Unit != UiLengthUnit.Auto && length.Value < 0)
			{
				return false;
			}

			values.Add(length);
		}

		if (values.Count is < 1 or > 4)
		{
			return false;
		}

		width = Edges(values);
		return true;
	}

	/// <summary>One keyword for both axes, or two: horizontal edges first, then vertical.</summary>
	public static bool TryParseRepeat(string value, out UiBorderImageRepeat horizontal, out UiBorderImageRepeat vertical)
	{
		horizontal = UiBorderImageRepeat.Stretch;
		vertical = UiBorderImageRepeat.Stretch;
		var parts = Split(value);

		if (parts.Length is < 1 or > 2)
		{
			return false;
		}

		if (TryParseRepeatKeyword(parts[0], out horizontal) == false)
		{
			return false;
		}

		vertical = horizontal;
		if (parts.Length == 2 && TryParseRepeatKeyword(parts[1], out vertical) == false)
		{
			return false;
		}

		return true;
	}

	/// <summary>
	/// <c>border-image: &lt;source&gt; &lt;slice&gt; [fill] [/ &lt;width&gt;] [&lt;repeat&gt;]</c>, or <c>none</c>.
	/// An outset other than 0 is not supported.
	/// </summary>
	public static bool TryParseShorthand(string value, out UiBorderImage image)
	{
		image = UiBorderImage.None;
		var text = value.Trim();

		if (text == "none")
		{
			return true;
		}

		string? source = null;
		var urlStart = text.IndexOf("url(", StringComparison.OrdinalIgnoreCase);
		if (urlStart >= 0)
		{
			var urlEnd = text.IndexOf(')', urlStart);
			if (urlEnd < 0 || TryParseSource(text[urlStart..(urlEnd + 1)], out source) == false)
			{
				return false;
			}

			text = text[..urlStart] + " " + text[(urlEnd + 1)..];
		}

		var sections = text.Split('/');
		if (sections.Length > 3)
		{
			return false;
		}

		var repeatX = UiBorderImageRepeat.Stretch;
		var repeatY = UiBorderImageRepeat.Stretch;
		var repeats = new List<UiBorderImageRepeat>(2);
		var sliceParts = new List<string>();

		foreach (var part in Split(sections[0]))
		{
			if (TryParseRepeatKeyword(part, out var repeat))
			{
				repeats.Add(repeat);
				continue;
			}

			sliceParts.Add(part);
		}

		var slice = UiBorderImage.None.Slice;
		var fill = false;
		if (sliceParts.Count > 0 && TryParseSlice(string.Join(' ', sliceParts), out slice, out fill) == false)
		{
			return false;
		}

		var width = UiBorderImage.None.Width;
		if (sections.Length > 1)
		{
			var widthParts = new List<string>();
			foreach (var part in Split(sections[1]))
			{
				if (TryParseRepeatKeyword(part, out var repeat))
				{
					repeats.Add(repeat);
					continue;
				}

				widthParts.Add(part);
			}

			if (widthParts.Count > 0 && TryParseWidth(string.Join(' ', widthParts), out width) == false)
			{
				return false;
			}
		}

		if (sections.Length > 2)
		{
			foreach (var part in Split(sections[2]))
			{
				if (TryParseRepeatKeyword(part, out var repeat))
				{
					repeats.Add(repeat);
					continue;
				}

				if (UiCssValues.TryLength(part, out var outset) == false || outset.Value != 0)
				{
					return false;
				}
			}
		}

		if (repeats.Count > 2)
		{
			return false;
		}

		if (repeats.Count > 0)
		{
			repeatX = repeats[0];
			repeatY = repeats[^1];
		}

		image = new UiBorderImage(source, slice, fill, width, repeatX, repeatY);
		return true;
	}

	/// <summary>
	/// Lays a <paramref name="textureWidth"/> by <paramref name="textureHeight"/> texture out as a nine-slice over the
	/// box from <paramref name="boxMin"/> to <paramref name="boxMax"/>, adding every quad to <paramref name="tiles"/>.
	/// Positions are logical pixels.
	/// </summary>
	public static void Layout(
		Vector2 boxMin,
		Vector2 boxMax,
		float textureWidth,
		float textureHeight,
		UiBorderImage image,
		float viewportWidth,
		float viewportHeight,
		float fontSize,
		float rootFontSize,
		List<UiBackgroundTile> tiles)
	{
		var box = boxMax - boxMin;
		if (box.X <= 0 || box.Y <= 0 || textureWidth <= 0 || textureHeight <= 0)
		{
			return;
		}

		// The slices, in texture pixels, kept inside the texture.
		var sliceTop = MathF.Min(ResolveSlice(image.Slice.Top, textureHeight), textureHeight);
		var sliceBottom = MathF.Min(ResolveSlice(image.Slice.Bottom, textureHeight), textureHeight - sliceTop);
		var sliceLeft = MathF.Min(ResolveSlice(image.Slice.Left, textureWidth), textureWidth);
		var sliceRight = MathF.Min(ResolveSlice(image.Slice.Right, textureWidth), textureWidth - sliceLeft);

		var widthTop = ResolveWidth(image.Width.Top, sliceTop, box.Y, viewportWidth, viewportHeight, fontSize, rootFontSize);
		var widthBottom = ResolveWidth(image.Width.Bottom, sliceBottom, box.Y, viewportWidth, viewportHeight, fontSize, rootFontSize);
		var widthLeft = ResolveWidth(image.Width.Left, sliceLeft, box.X, viewportWidth, viewportHeight, fontSize, rootFontSize);
		var widthRight = ResolveWidth(image.Width.Right, sliceRight, box.X, viewportWidth, viewportHeight, fontSize, rootFontSize);

		// As in CSS, sides that would overlap are all scaled down by the same factor.
		var scale = 1.0f;
		if (widthLeft + widthRight > box.X)
		{
			scale = MathF.Min(scale, box.X / (widthLeft + widthRight));
		}

		if (widthTop + widthBottom > box.Y)
		{
			scale = MathF.Min(scale, box.Y / (widthTop + widthBottom));
		}

		widthTop *= scale;
		widthBottom *= scale;
		widthLeft *= scale;
		widthRight *= scale;

		var x0 = boxMin.X;
		var x1 = boxMin.X + widthLeft;
		var x2 = boxMax.X - widthRight;
		var x3 = boxMax.X;
		var y0 = boxMin.Y;
		var y1 = boxMin.Y + widthTop;
		var y2 = boxMax.Y - widthBottom;
		var y3 = boxMax.Y;

		var u1 = sliceLeft / textureWidth;
		var u2 = 1.0f - sliceRight / textureWidth;
		var v1 = sliceTop / textureHeight;
		var v2 = 1.0f - sliceBottom / textureHeight;

		var centerWidth = textureWidth - sliceLeft - sliceRight;
		var centerHeight = textureHeight - sliceTop - sliceBottom;

		// An edge keeps the scale that fits its slice to its width: that sets how long one of its tiles is.
		var topScale = Ratio(widthTop, sliceTop);
		var bottomScale = Ratio(widthBottom, sliceBottom);
		var leftScale = Ratio(widthLeft, sliceLeft);
		var rightScale = Ratio(widthRight, sliceRight);

		AddPart(tiles, x0, x1, y0, y1, 0, u1, 0, v1, 0, UiBorderImageRepeat.Stretch, 0, UiBorderImageRepeat.Stretch);
		AddPart(tiles, x2, x3, y0, y1, u2, 1, 0, v1, 0, UiBorderImageRepeat.Stretch, 0, UiBorderImageRepeat.Stretch);
		AddPart(tiles, x0, x1, y2, y3, 0, u1, v2, 1, 0, UiBorderImageRepeat.Stretch, 0, UiBorderImageRepeat.Stretch);
		AddPart(tiles, x2, x3, y2, y3, u2, 1, v2, 1, 0, UiBorderImageRepeat.Stretch, 0, UiBorderImageRepeat.Stretch);

		AddPart(tiles, x1, x2, y0, y1, u1, u2, 0, v1, centerWidth * topScale, image.RepeatX, 0, UiBorderImageRepeat.Stretch);
		AddPart(tiles, x1, x2, y2, y3, u1, u2, v2, 1, centerWidth * bottomScale, image.RepeatX, 0, UiBorderImageRepeat.Stretch);
		AddPart(tiles, x0, x1, y1, y2, 0, u1, v1, v2, 0, UiBorderImageRepeat.Stretch, centerHeight * leftScale, image.RepeatY);
		AddPart(tiles, x2, x3, y1, y2, u2, 1, v1, v2, 0, UiBorderImageRepeat.Stretch, centerHeight * rightScale, image.RepeatY);

		if (image.Fill)
		{
			AddPart(
				tiles,
				x1,
				x2,
				y1,
				y2,
				u1,
				u2,
				v1,
				v2,
				centerWidth * topScale,
				image.RepeatX,
				centerHeight * leftScale,
				image.RepeatY);
		}
	}

	private static void AddPart(
		List<UiBackgroundTile> tiles,
		float xMin,
		float xMax,
		float yMin,
		float yMax,
		float uMin,
		float uMax,
		float vMin,
		float vMax,
		float tileWidth,
		UiBorderImageRepeat repeatX,
		float tileHeight,
		UiBorderImageRepeat repeatY)
	{
		if (xMax - xMin <= 0.0001f || yMax - yMin <= 0.0001f || uMax - uMin <= 0 || vMax - vMin <= 0)
		{
			return;
		}

		Span<Segment> columns = stackalloc Segment[MaxTilesPerAxis + 2];
		Span<Segment> rows = stackalloc Segment[MaxTilesPerAxis + 2];
		var columnCount = Segments(xMin, xMax, tileWidth, repeatX, columns);
		var rowCount = Segments(yMin, yMax, tileHeight, repeatY, rows);

		for (var row = 0; row < rowCount; row++)
		{
			for (var column = 0; column < columnCount; column++)
			{
				var x = columns[column];
				var y = rows[row];
				tiles.Add(new UiBackgroundTile(
					new Vector2(x.Min, y.Min),
					new Vector2(x.Max, y.Max),
					new Vector2(Lerp(uMin, uMax, x.FractionMin), Lerp(vMin, vMax, y.FractionMin)),
					new Vector2(Lerp(uMin, uMax, x.FractionMax), Lerp(vMin, vMax, y.FractionMax))));
			}
		}
	}

	/// <summary>One tile along an axis: where it is drawn and which fraction of the source part it shows.</summary>
	private readonly record struct Segment(float Min, float Max, float FractionMin, float FractionMax);

	private static int Segments(float min, float max, float tile, UiBorderImageRepeat repeat, Span<Segment> segments)
	{
		var length = max - min;
		if (repeat == UiBorderImageRepeat.Stretch || tile <= 0.0001f || length / tile > MaxTilesPerAxis)
		{
			segments[0] = new Segment(min, max, 0, 1);
			return 1;
		}

		if (repeat == UiBorderImageRepeat.Round)
		{
			var count = Math.Max(1, (int)MathF.Round(length / tile));
			var size = length / count;
			for (var i = 0; i < count; i++)
			{
				segments[i] = new Segment(min + i * size, min + (i + 1) * size, 0, 1);
			}

			return count;
		}

		// Repeat: an odd number of tiles, so one sits in the middle, with the ends cut.
		var tiles = 2 * (int)MathF.Ceiling((length / tile - 1) * 0.5f) + 1;
		tiles = Math.Max(1, tiles);
		var start = (min + max) * 0.5f - tiles * tile * 0.5f;
		var written = 0;
		for (var i = 0; i < tiles; i++)
		{
			var tileMin = start + i * tile;
			var tileMax = tileMin + tile;
			var clippedMin = MathF.Max(tileMin, min);
			var clippedMax = MathF.Min(tileMax, max);
			if (clippedMax - clippedMin <= 0.0001f)
			{
				continue;
			}

			segments[written] = new Segment(
				clippedMin,
				clippedMax,
				(clippedMin - tileMin) / tile,
				(clippedMax - tileMin) / tile);
			written++;
		}

		return written;
	}

	private static float ResolveSlice(UiLength slice, float textureSize)
	{
		if (slice.Unit == UiLengthUnit.Percent)
		{
			return textureSize * slice.Value / 100.0f;
		}

		return slice.Value;
	}

	private static float ResolveWidth(UiLength width, float slice, float boxSize, float vw, float vh, float em, float rem)
	{
		if (width.Unit == UiLengthUnit.Auto)
		{
			return slice;
		}

		if (width.Unit == UiLengthUnit.Percent)
		{
			return boxSize * width.Value / 100.0f;
		}

		return UiCssValues.Resolve(width, vw, vh, em, rem);
	}

	private static float Ratio(float width, float slice)
	{
		return slice > 0 ? width / slice : 1.0f;
	}

	private static float Lerp(float a, float b, float t)
	{
		return a + (b - a) * t;
	}

	private static bool TryParseRepeatKeyword(string value, out UiBorderImageRepeat repeat)
	{
		switch (value)
		{
			case "stretch":
				repeat = UiBorderImageRepeat.Stretch;
				return true;

			case "repeat":
				repeat = UiBorderImageRepeat.Repeat;
				return true;

			case "round":
				repeat = UiBorderImageRepeat.Round;
				return true;

			default:
				repeat = UiBorderImageRepeat.Stretch;
				return false;
		}
	}

	private static UiEdges Edges(List<UiLength> values)
	{
		var top = values[0];
		var right = values.Count > 1 ? values[1] : top;
		var bottom = values.Count > 2 ? values[2] : top;
		var left = values.Count > 3 ? values[3] : right;
		return new UiEdges(top, right, bottom, left);
	}

	private static string[] Split(string value)
	{
		return value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
	}
}
