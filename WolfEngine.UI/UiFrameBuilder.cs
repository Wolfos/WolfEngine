using System.Buffers;
using System.Numerics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.UI;

internal sealed class UiFrameBuilder
{
	private static readonly UiTextureAtlas WhiteAtlas = new()
	{
		Width = 1,
		Height = 1,
		PixelsRgba = [255, 255, 255, 255]
	};
	private readonly UiGeometryBuilder _geometry = new();
	private readonly UiTextService _text;
	private readonly UiImageSources _images;
	private readonly List<UiBackgroundTile> _backgroundTiles = [];
	private readonly HashSet<string> _tileLimitWarnings = new(StringComparer.Ordinal);
	private float _viewportWidth;
	private float _viewportHeight;

	public UiFrameBuilder(UiTextService? text = null, UiImageSources? images = null)
	{
		_text = text ?? new UiTextService();
		_images = images ?? new UiImageSources();
	}

	/// <summary>
	/// Turns a laid-out tree into geometry.
	/// </summary>
	/// <param name="root">Tree laid out in logical pixels.</param>
	/// <param name="outputWidth">Render target width in physical pixels.</param>
	/// <param name="outputHeight">Render target height in physical pixels.</param>
	/// <param name="scale">
	/// Physical pixels per logical pixel. Layout runs at logical size and every coordinate, radius and glyph is
	/// multiplied here, which is what keeps authored sizes looking the same on a HiDPI display as on a standard
	/// one without every layout having to know about the display.
	/// </param>
	public UiFrameData Build(UiNode root, int outputWidth, int outputHeight, float scale = 1.0f)
	{
		_geometry.Prepare();
		_viewportWidth = root.Width;
		_viewportHeight = root.Height;
		try
		{
			Append(_geometry, root, 1, scale, new Vector4(0, 0, outputWidth, outputHeight));
			return _geometry.BuildFrame(outputWidth, outputHeight, WhiteAtlas);
		}
		catch
		{
			_geometry.Dispose();
			throw;
		}
	}

	private void Append(UiGeometryBuilder geometry, UiNode node, float inheritedOpacity, float scale, Vector4 clip)
	{
		if (node.Style.Display == false || node.PaintHidden || clip.Z <= clip.X || clip.W <= clip.Y)
		{
			return;
		}

		var opacity = inheritedOpacity * node.PaintOpacity;
		if (opacity <= 0.001f)
		{
			return;
		}

		geometry.SetClip(clip);
		var geometryTransform = GeometryTransform(node, scale);
		geometry.SetTransform(geometryTransform);
		var min = new Vector2(node.PaintLeft, node.PaintTop);
		var max = min + new Vector2(node.Width, node.Height);
		var radius = node.IsText ? 0.0f : ResolveRadius(node);
		var hasBox = node.IsText == false && node.Width > 0 && node.Height > 0;

		if (hasBox && node.Style.Background.A * opacity > 0.001f)
		{
			geometry.AddFilledRect(
				min * scale,
				max * scale,
				Pack(WithOpacity(node.Style.Background, opacity)),
				radius * scale);
		}

		// Images inside a rounded box are cut to its corners, as CSS clips backgrounds and replaced content.
		var roundImages = radius >= 0.5f && (node.Style.BackgroundImage is not null || node.Image is not null);
		if (roundImages)
		{
			geometry.PushRoundClip(min * scale, max * scale, radius * scale);
		}

		if (node.Style.BackgroundImage is { } backgroundReference && hasBox)
		{
			AppendBackgroundImage(geometry, node, backgroundReference, opacity, scale);
		}

		if (node.Image is { } image && hasBox)
		{
			// The texture is stretched over the border box, which is CSS's default object-fit: fill. With
			// intrinsic sizing that is the texture's own aspect ratio unless CSS sets both sides.
			geometry.AddImage(
				min * scale,
				max * scale,
				Vector2.Zero,
				Vector2.One,
				Pack(WithOpacity(node.Style.ImageTint, opacity)),
				image);
		}

		if (roundImages)
		{
			geometry.PopRoundClip();
		}

		if (node.Style.BorderImage.Source is { } borderReference && hasBox)
		{
			AppendBorderImage(geometry, node, borderReference, opacity, scale);
		}

		if (node.IsText && !string.IsNullOrEmpty(node.Text))
		{
			AppendText(geometry, node, opacity, scale);
		}

		var childClip = clip;
		var roundChildren = false;
		if (node.Style.ClipOverflow &&
		    node.HasPaintTransform)
		{
			// A transformed box need not line up with the screen, so it clips its children as a polygon rather than
			// by narrowing the scissor rectangle.
			geometry.PushRoundClip(min * scale, max * scale, radius * scale);
			roundChildren = true;
		}
		else if (node.Style.ClipOverflow)
		{
			childClip = new Vector4(
				MathF.Max(clip.X, min.X * scale),
				MathF.Max(clip.Y, min.Y * scale),
				MathF.Min(clip.Z, max.X * scale),
				MathF.Min(clip.W, max.Y * scale));

			if (radius >= 0.5f)
			{
				geometry.PushRoundClip(min * scale, max * scale, radius * scale);
				roundChildren = true;
			}
		}

		var field = node.Focused && node.TextEdit is not null && node.IsText == false ? node.TextEdit : null;
		if (field is not null && field.HasSelection)
		{
			geometry.SetClip(childClip);
			AppendSelection(geometry, node, field, opacity, scale);
		}

		for (var i = 0; i < node.Children.Count; i++)
		{
			Append(geometry, node.Children[i], opacity, scale, childClip);
		}

		geometry.SetTransform(geometryTransform);

		if (field is not null && field.CaretVisible)
		{
			geometry.SetClip(childClip);
			AppendCaret(geometry, node, field, opacity, scale);
		}

		if (roundChildren)
		{
			geometry.PopRoundClip();
		}

		if (UiScrollController.IsScrollContainer(node) && node.TextEdit is null)
		{
			geometry.SetClip(clip);
			AppendScrollbar(geometry, node, vertical: true, opacity, scale);
			AppendScrollbar(geometry, node, vertical: false, opacity, scale);
		}
	}

	/// <summary>
	/// The node's <see cref="UiNode.PaintTransform"/> for geometry that is already scaled to physical pixels: scale
	/// back to logical pixels, transform, scale out again.
	/// </summary>
	private static Matrix3x2 GeometryTransform(UiNode node, float scale)
	{
		if (node.HasPaintTransform == false)
		{
			return Matrix3x2.Identity;
		}

		return Matrix3x2.CreateScale(1.0f / scale) *
		       node.PaintTransform *
		       Matrix3x2.CreateScale(scale);
	}

	/// <summary><c>border-radius</c> in logical pixels, with a percentage resolved against the box's smaller side.</summary>
	internal static float ResolveRadius(UiNode node)
	{
		var radius = node.Style.BorderRadius;
		if (node.Style.BorderRadiusPercent)
		{
			radius = MathF.Min(node.Width, node.Height) * radius / 100.0f;
		}

		return MathF.Max(0, MathF.Min(radius, MathF.Min(node.Width, node.Height) * 0.5f));
	}

	private void AppendText(UiGeometryBuilder geometry, UiNode node, float opacity, float scale)
	{
		var text = node.TextLayout ?? _text.Layout(node.Text!, node.Style, node.Width);
		if (text.Font is not { } font)
		{
			return;
		}

		var size = node.Style.FontSize;
		var textOpacity = node.IsPlaceholder
			? opacity * UiTextInputController.PlaceholderOpacity
			: opacity;
		var color = Pack(WithOpacity(node.Style.Color, textOpacity));
		var left = node.PaintLeft;
		var top = node.PaintTop;
		var slant = node.Style.FontSlant;
		var dilation = node.Style.FontWeight >= SynthesizedBoldWeight
			? SynthesizedBoldDilation * font.Data.Metrics.PixelsPerEm / font.Data.Metrics.DistanceRange
			: 0.0f;

		var visibleCharacters = node.Style.VisibleCharacters;
		foreach (var placement in text.Glyphs)
		{
			if (placement.Character >= visibleCharacters)
			{
				continue;
			}

			var glyph = placement.Glyph;
			var offset = text.LineOffset(
				placement.Line,
				node.Width - node.ResolvedPadding.Left - node.ResolvedPadding.Right,
				node.Style.TextAlign);
			var origin = new Vector2(left + offset, top) + placement.Origin;
			geometry.AddGlyph(
				(origin + new Vector2(glyph.Left, -glyph.Top) * size) * scale,
				(origin + new Vector2(glyph.Right, -glyph.Bottom) * size) * scale,
				new Vector2(glyph.AtlasX / (float)font.Atlas.Width, glyph.AtlasY / (float)font.Atlas.Height),
				new Vector2(
					(glyph.AtlasX + glyph.AtlasWidth) / (float)font.Atlas.Width,
					(glyph.AtlasY + glyph.AtlasHeight) / (float)font.Atlas.Height),
				color,
				font.Atlas,
				font.Data.Metrics.DistanceRange,
				slant,
				origin.Y * scale,
				dilation);
		}

		if (node.Style.Underline)
		{
			AppendUnderlines(geometry, node, text, color, scale);
		}
	}

	/// <summary>A line under each line of text, as wide as the line's characters, for <c>text-decoration: underline</c>.</summary>
	private static void AppendUnderlines(UiGeometryBuilder geometry, UiNode node, UiTextLayout text, uint color, float scale)
	{
		var size = node.Style.FontSize;
		var offset = node.Style.UnderlineOffset ?? size * 0.1f;
		var thickness = node.Style.UnderlineThickness ?? MathF.Max(1.0f, size * 0.05f);
		var contentWidth = node.Width - node.ResolvedPadding.Left - node.ResolvedPadding.Right;
		for (var line = 0; line < text.LineWidths.Length; line++)
		{
			var width = text.LineWidths[line];
			if (width <= 0.0f)
			{
				continue;
			}

			var left = node.PaintLeft + text.LineOffset(line, contentWidth, node.Style.TextAlign);
			var top = node.PaintTop + text.Baseline + (line * text.LineHeight) + offset;
			geometry.AddFilledRect(
				new Vector2(left, top) * scale,
				new Vector2(left + width, top + thickness) * scale,
				color);
		}
	}

	/// <summary>The weight from which a font's single face is drawn bolder, as browsers synthesize bold.</summary>
	private const int SynthesizedBoldWeight = 600;

	/// <summary>
	/// How far synthesized bold moves each glyph edge outward, in ems. It matches TextMesh Pro's default bold, which
	/// roughly doubles the stems of a book weight at UI sizes.
	/// </summary>
	private const float SynthesizedBoldDilation = 0.022f;

	private static void AppendSelection(UiGeometryBuilder geometry, UiNode input, UiTextEditState field, float opacity, float scale)
	{
		var stops = field.Stops;
		var last = stops.Length - 1;
		var origin = UiTextInputController.TextOriginX(input);
		var startX = origin + stops[Math.Min(field.SelectionStart, last)];
		var endX = origin + stops[Math.Min(field.SelectionEnd, last)];
		var (top, bottom) = UiTextInputController.LineExtent(input);
		var color = CaretColor(input);

		geometry.AddFilledRect(
			new Vector2(startX, top) * scale,
			new Vector2(endX, bottom) * scale,
			Pack(WithOpacity(color, opacity * 0.35f)));
	}

	private static void AppendCaret(UiGeometryBuilder geometry, UiNode input, UiTextEditState field, float opacity, float scale)
	{
		var stops = field.Stops;
		var x = UiTextInputController.TextOriginX(input) + stops[Math.Min(field.Caret, stops.Length - 1)];
		var (top, bottom) = UiTextInputController.LineExtent(input);
		var width = MathF.Max(1.0f / scale, 1.5f);

		geometry.AddFilledRect(
			new Vector2(x, top) * scale,
			new Vector2(x + width, bottom) * scale,
			Pack(WithOpacity(CaretColor(input), opacity)));
	}

	private static ColorRGBA CaretColor(UiNode input)
	{
		var style = input.Children.Count > 0 ? input.Children[0].Style : input.Style;
		return style.CaretColor ?? style.Color;
	}

	private static void AppendScrollbar(UiGeometryBuilder geometry, UiNode node, bool vertical, float opacity, float scale)
	{
		if (UiScrollController.TryGetScrollbar(node, vertical, out var scrollbar) == false)
		{
			return;
		}

		var style = node.Style;
		var thickness = vertical
			? scrollbar.TrackMax.X - scrollbar.TrackMin.X
			: scrollbar.TrackMax.Y - scrollbar.TrackMin.Y;

		if (style.ScrollbarTrack.A * opacity > 0.001f)
		{
			geometry.AddFilledRect(
				scrollbar.TrackMin * scale,
				scrollbar.TrackMax * scale,
				Pack(WithOpacity(style.ScrollbarTrack, opacity)),
				thickness * 0.5f * scale);
		}

		if (style.ScrollbarThumb.A * opacity > 0.001f)
		{
			geometry.AddFilledRect(
				scrollbar.ThumbMin * scale,
				scrollbar.ThumbMax * scale,
				Pack(WithOpacity(style.ScrollbarThumb, opacity)),
				thickness * 0.5f * scale);
		}
	}

	/// <summary>Draws a <c>border-image</c> nine-slice over the element's box, above its background.</summary>
	private void AppendBorderImage(UiGeometryBuilder geometry, UiNode node, string reference, float opacity, float scale)
	{
		var texture = _images.Resolve(reference);
		if (texture is null)
		{
			return;
		}

		var min = new Vector2(node.PaintLeft, node.PaintTop);
		var max = min + new Vector2(node.Width, node.Height);
		_backgroundTiles.Clear();
		UiBorderImages.Layout(
			min,
			max,
			texture.Width,
			texture.Height,
			node.Style.BorderImage,
			_viewportWidth,
			_viewportHeight,
			node.Style.FontSize,
			node.Style.RootFontSize,
			_backgroundTiles);

		var color = Pack(WithOpacity(node.Style.ImageTint, opacity));
		foreach (var tile in _backgroundTiles)
		{
			geometry.AddImage(tile.Min * scale, tile.Max * scale, tile.UvMin, tile.UvMax, color, texture);
		}
	}

	/// <summary>Draws a CSS background image over the element's box, above its background colour.</summary>
	private void AppendBackgroundImage(UiGeometryBuilder geometry, UiNode node, string reference, float opacity, float scale)
	{
		var texture = _images.Resolve(reference);
		if (texture is null)
		{
			return;
		}

		var style = node.Style;
		var boxMin = new Vector2(node.PaintLeft, node.PaintTop);
		var boxMax = boxMin + new Vector2(node.Width, node.Height);
		_backgroundTiles.Clear();

		var laidOut = UiBackgrounds.Layout(
			boxMin,
			boxMax,
			texture.Width,
			texture.Height,
			style.BackgroundSize,
			style.BackgroundPosition,
			style.BackgroundRepeat,
			_viewportWidth,
			_viewportHeight,
			style.FontSize,
			style.RootFontSize,
			_backgroundTiles);

		if (laidOut == false)
		{
			if (_tileLimitWarnings.Add(reference))
			{
				Console.Error.WriteLine(
					$"[Gameplay UI] Background '{reference}' would repeat into more than {UiBackgrounds.MaxTiles} tiles and is not drawn. Make it larger with background-size or use no-repeat.");
			}

			return;
		}

		var color = Pack(WithOpacity(node.Style.ImageTint, opacity));
		foreach (var tile in _backgroundTiles)
		{
			geometry.AddImage(tile.Min * scale, tile.Max * scale, tile.UvMin, tile.UvMax, color, texture);
		}
	}

	private static uint Pack(ColorRGBA value)
	{
		var r = (uint)Math.Clamp((int)MathF.Round(value.R * 255), 0, 255);
		var g = (uint)Math.Clamp((int)MathF.Round(value.G * 255), 0, 255);
		var b = (uint)Math.Clamp((int)MathF.Round(value.B * 255), 0, 255);
		var a = (uint)Math.Clamp((int)MathF.Round(value.A * 255), 0, 255);
		return r | (g << 8) | (b << 16) | (a << 24);
	}

	private static ColorRGBA WithOpacity(ColorRGBA value, float opacity) =>
		new(value.R, value.G, value.B, value.A * opacity);
}

/// <summary>Builds backend-neutral UI geometry directly into pooled frame buffers.</summary>
internal sealed class UiGeometryBuilder : IDisposable
{
	private const int InitialVertexCapacity = 4096;
	private const int InitialIndexCapacity = 6144;
	// A negative UV marks solid vertices, allowing backgrounds and glyphs to share a font batch.
	private static readonly Vector2 WhiteUv = new(-1, -1);
	private UiVertex[] _vertices = ArrayPool<UiVertex>.Shared.Rent(InitialVertexCapacity);
	private uint[] _indices = ArrayPool<uint>.Shared.Rent(InitialIndexCapacity);
	private int _vertexCount;
	private int _indexCount;
	private bool _transferred;
	private readonly List<(Texture? Atlas, Texture? Image, float Range, float Dilation, Vector4? Clip, int Start)> _batches = [];
	private Vector4? _clip;
	private readonly List<Vector2> _roundClipPoints = [];
	private readonly List<int> _roundClipStarts = [];
	private readonly UiClipVertex[] _polygon = new UiClipVertex[UiClipping.MaxPolygonVertices];
	private readonly UiClipVertex[] _polygonScratch = new UiClipVertex[UiClipping.MaxPolygonVertices];
	private readonly Vector2[] _outline = new Vector2[UiClipping.MaxOutlinePoints];
	private Matrix3x2 _transform = Matrix3x2.Identity;
	private bool _transformed;
	public void SetClip(Vector4 clip) => _clip = clip;

	/// <summary>
	/// Maps everything added from now on, and every round clip pushed, through <paramref name="transform"/> (physical
	/// pixels to physical pixels). A transformed shape is cut and drawn as a polygon, as round clips are.
	/// </summary>
	public void SetTransform(Matrix3x2 transform)
	{
		_transform = transform;
		_transformed = transform.IsIdentity == false;
	}

	/// <summary>
	/// Clips everything added until <see cref="PopRoundClip"/> to a rounded rectangle, in physical pixels, on top of
	/// the rectangular clip. Nested round clips intersect.
	/// </summary>
	public void PushRoundClip(Vector2 min, Vector2 max, float radius)
	{
		var count = UiClipping.RoundedRectOutline(min, max, radius, _outline);
		_roundClipStarts.Add(_roundClipPoints.Count);
		if (_transformed == false)
		{
			for (var i = 0; i < count; i++)
			{
				_roundClipPoints.Add(_outline[i]);
			}

			return;
		}

		// Clipping needs the outline clockwise on screen; a mirroring transform turns it, so it is walked backwards.
		var mirrored = _transform.GetDeterminant() < 0;
		for (var i = 0; i < count; i++)
		{
			var point = _outline[mirrored ? count - 1 - i : i];
			_roundClipPoints.Add(Vector2.Transform(point, _transform));
		}
	}

	public void PopRoundClip()
	{
		var start = _roundClipStarts[^1];
		_roundClipStarts.RemoveAt(_roundClipStarts.Count - 1);
		_roundClipPoints.RemoveRange(start, _roundClipPoints.Count - start);
	}

	private bool RoundClipped => _roundClipStarts.Count > 0;

	/// <summary>Cuts the polygon in <see cref="_polygon"/> by every round clip and adds what is left as a fan.</summary>
	private void EmitClippedPolygon(int count, uint color)
	{
		if (_transformed)
		{
			for (var i = 0; i < count; i++)
			{
				_polygon[i] = new UiClipVertex(Vector2.Transform(_polygon[i].Position, _transform), _polygon[i].Uv);
			}
		}

		var points = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_roundClipPoints);
		for (var clip = 0; clip < _roundClipStarts.Count && count >= 3; clip++)
		{
			var start = _roundClipStarts[clip];
			var end = clip + 1 < _roundClipStarts.Count ? _roundClipStarts[clip + 1] : points.Length;
			count = UiClipping.Clip(_polygon, count, points[start..end], _polygonScratch);
		}

		if (count < 3)
		{
			return;
		}

		EnsureVertices(count);
		EnsureIndices((count - 2) * 3);
		var first = (uint)_vertexCount;
		for (var i = 0; i < count; i++)
		{
			_vertices[_vertexCount++] = new UiVertex(_polygon[i].Position, _polygon[i].Uv, color);
		}

		for (var i = 1; i < count - 1; i++)
		{
			_indices[_indexCount++] = first;
			_indices[_indexCount++] = first + (uint)i;
			_indices[_indexCount++] = first + (uint)(i + 1);
		}
	}

	private void EmitClippedQuad(Vector2 min, Vector2 max, Vector2 uvMin, Vector2 uvMax, uint color)
	{
		_polygon[0] = new UiClipVertex(min, uvMin);
		_polygon[1] = new UiClipVertex(new Vector2(max.X, min.Y), new Vector2(uvMax.X, uvMin.Y));
		_polygon[2] = new UiClipVertex(max, uvMax);
		_polygon[3] = new UiClipVertex(new Vector2(min.X, max.Y), new Vector2(uvMin.X, uvMax.Y));
		EmitClippedPolygon(4, color);
	}

	/// <summary>Starts another build after the previous buffers were transferred to a frame.</summary>
	public void Prepare()
	{
		if (!_transferred)
		{
			if (_vertexCount == 0 && _indexCount == 0) return;
			throw new InvalidOperationException("UI geometry build is already in progress.");
		}

		_vertices = ArrayPool<UiVertex>.Shared.Rent(InitialVertexCapacity);
		_indices = ArrayPool<uint>.Shared.Rent(InitialIndexCapacity);
		_vertexCount = 0;
		_indexCount = 0;
		_batches.Clear();
		_clip = null;
		_roundClipPoints.Clear();
		_roundClipStarts.Clear();
		SetTransform(Matrix3x2.Identity);
		_transferred = false;
	}

	public void AddFilledRect(Vector2 min, Vector2 max, uint color, float radius = 0)
	{
		if (max.X <= min.X || max.Y <= min.Y || OutsideClip(min, max)) return;
		BeginSolidBatch();
		if (RoundClipped || _transformed)
		{
			var outlineCount = UiClipping.RoundedRectOutline(min, max, radius, _outline);
			for (var i = 0; i < outlineCount; i++)
			{
				_polygon[i] = new UiClipVertex(_outline[i], WhiteUv);
			}

			EmitClippedPolygon(outlineCount, color);
			return;
		}

		var clampedRadius = MathF.Min(MathF.Max(radius, 0), MathF.Min(max.X - min.X, max.Y - min.Y) * 0.5f);
		if (clampedRadius < 0.5f)
		{
			AddQuad(min, max, color);
			return;
		}

		var segmentsPerCorner = Math.Clamp((int)MathF.Ceiling(clampedRadius * 0.25f), 2, 12);
		var perimeterCount = segmentsPerCorner * 4 + 4;
		EnsureVertices(perimeterCount + 1);
		EnsureIndices(perimeterCount * 3);

		var centerIndex = (uint)_vertexCount;
		_vertices[_vertexCount++] = new UiVertex((min + max) * 0.5f, WhiteUv, color);
		var firstPerimeterIndex = (uint)_vertexCount;
		AddCorner(new Vector2(max.X - clampedRadius, min.Y + clampedRadius), clampedRadius,
			-MathF.PI * 0.5f, 0, segmentsPerCorner, color);
		AddCorner(new Vector2(max.X - clampedRadius, max.Y - clampedRadius), clampedRadius,
			0, MathF.PI * 0.5f, segmentsPerCorner, color);
		AddCorner(new Vector2(min.X + clampedRadius, max.Y - clampedRadius), clampedRadius,
			MathF.PI * 0.5f, MathF.PI, segmentsPerCorner, color);
		AddCorner(new Vector2(min.X + clampedRadius, min.Y + clampedRadius), clampedRadius,
			MathF.PI, MathF.PI * 1.5f, segmentsPerCorner, color);

		for (var i = 0; i < perimeterCount; i++)
		{
			_indices[_indexCount++] = centerIndex;
			_indices[_indexCount++] = firstPerimeterIndex + (uint)i;
			_indices[_indexCount++] = firstPerimeterIndex + (uint)((i + 1) % perimeterCount);
		}
	}

	private void AddQuad(Vector2 min, Vector2 max, uint color)
	{
		EnsureVertices(4);
		EnsureIndices(6);
		var first = (uint)_vertexCount;
		_vertices[_vertexCount++] = new UiVertex(min, WhiteUv, color);
		_vertices[_vertexCount++] = new UiVertex(new Vector2(max.X, min.Y), WhiteUv, color);
		_vertices[_vertexCount++] = new UiVertex(max, WhiteUv, color);
		_vertices[_vertexCount++] = new UiVertex(new Vector2(min.X, max.Y), WhiteUv, color);
		_indices[_indexCount++] = first;
		_indices[_indexCount++] = first + 1;
		_indices[_indexCount++] = first + 2;
		_indices[_indexCount++] = first;
		_indices[_indexCount++] = first + 2;
		_indices[_indexCount++] = first + 3;
	}

	private void BeginBatch(Texture? atlas, Texture? image, float range, float dilation = 0.0f)
	{
		if (_batches.Count > 0 &&
		    ReferenceEquals(_batches[^1].Atlas, atlas) &&
		    ReferenceEquals(_batches[^1].Image, image) &&
		    _batches[^1].Range == range &&
		    _batches[^1].Dilation == dilation &&
		    _batches[^1].Clip == _clip)
		{
			return;
		}

		_batches.Add((atlas, image, range, dilation, _clip, _indexCount));
	}

	/// <summary>
	/// Solid geometry joins the previous font batch, because the shader draws a negative UV untextured whatever
	/// the batch samples. It never joins an image batch: an image batch is skipped until its texture is uploaded,
	/// and the solid shapes in it would vanish with it.
	/// </summary>
	private void BeginSolidBatch()
	{
		if (_batches.Count == 0 || _batches[^1].Image is not null)
		{
			BeginBatch(null, null, 0);
			return;
		}

		BeginBatch(_batches[^1].Atlas, null, _batches[^1].Range, _batches[^1].Dilation);
	}

	/// <summary>Adds a quad that samples <paramref name="image"/> from <paramref name="uvMin"/> to <paramref name="uvMax"/>.</summary>
	public void AddImage(Vector2 min, Vector2 max, Vector2 uvMin, Vector2 uvMax, uint color, Texture image)
	{
		ArgumentNullException.ThrowIfNull(image);

		if (max.X <= min.X || max.Y <= min.Y || OutsideClip(min, max))
		{
			return;
		}

		BeginBatch(null, image, 0);
		if (RoundClipped || _transformed)
		{
			EmitClippedQuad(min, max, uvMin, uvMax, color);
			return;
		}

		EnsureVertices(4);
		EnsureIndices(6);

		var first = (uint)_vertexCount;
		_vertices[_vertexCount++] = new UiVertex(min, uvMin, color);
		_vertices[_vertexCount++] = new UiVertex(new Vector2(max.X, min.Y), new Vector2(uvMax.X, uvMin.Y), color);
		_vertices[_vertexCount++] = new UiVertex(max, uvMax, color);
		_vertices[_vertexCount++] = new UiVertex(new Vector2(min.X, max.Y), new Vector2(uvMin.X, uvMax.Y), color);
		_indices[_indexCount++] = first;
		_indices[_indexCount++] = first + 1;
		_indices[_indexCount++] = first + 2;
		_indices[_indexCount++] = first;
		_indices[_indexCount++] = first + 2;
		_indices[_indexCount++] = first + 3;
	}

	/// <param name="slant">
	/// Shears the glyph for synthesized italic: each point moves right by this times its height above
	/// <paramref name="baseline"/>.
	/// </param>
	/// <param name="dilation">How far, in distance-field units, the glyph's edge moves outward, for synthesized bold.</param>
	public void AddGlyph(Vector2 min, Vector2 max, Vector2 uvMin, Vector2 uvMax, uint color, Texture atlas, float range,
		float slant = 0.0f, float baseline = 0.0f, float dilation = 0.0f)
	{
		var shearTop = slant * (baseline - min.Y);
		var shearBottom = slant * (baseline - max.Y);
		if (OutsideClip(
			    new Vector2(min.X + MathF.Min(shearTop, shearBottom), min.Y),
			    new Vector2(max.X + MathF.Max(shearTop, shearBottom), max.Y)))
		{
			return;
		}

		BeginBatch(atlas, null, range, dilation);
		if (slant != 0.0f)
		{
			_polygon[0] = new UiClipVertex(new Vector2(min.X + shearTop, min.Y), uvMin);
			_polygon[1] = new UiClipVertex(new Vector2(max.X + shearTop, min.Y), new Vector2(uvMax.X, uvMin.Y));
			_polygon[2] = new UiClipVertex(new Vector2(max.X + shearBottom, max.Y), uvMax);
			_polygon[3] = new UiClipVertex(new Vector2(min.X + shearBottom, max.Y), new Vector2(uvMin.X, uvMax.Y));
			EmitClippedPolygon(4, color);
			return;
		}

		if (RoundClipped || _transformed)
		{
			EmitClippedQuad(min, max, uvMin, uvMax, color);
			return;
		}

		EnsureVertices(4); EnsureIndices(6);
		var first = (uint)_vertexCount;
		_vertices[_vertexCount++] = new UiVertex(min, uvMin, color);
		_vertices[_vertexCount++] = new UiVertex(new Vector2(max.X, min.Y), new Vector2(uvMax.X, uvMin.Y), color);
		_vertices[_vertexCount++] = new UiVertex(max, uvMax, color);
		_vertices[_vertexCount++] = new UiVertex(new Vector2(min.X, max.Y), new Vector2(uvMin.X, uvMax.Y), color);
		_indices[_indexCount++] = first; _indices[_indexCount++] = first + 1; _indices[_indexCount++] = first + 2;
		_indices[_indexCount++] = first; _indices[_indexCount++] = first + 2; _indices[_indexCount++] = first + 3;
	}

	private bool OutsideClip(Vector2 min, Vector2 max)
	{
		if (_clip is not { } clip)
		{
			return false;
		}

		if (_transformed)
		{
			var a = Vector2.Transform(min, _transform);
			var b = Vector2.Transform(new Vector2(max.X, min.Y), _transform);
			var c = Vector2.Transform(max, _transform);
			var d = Vector2.Transform(new Vector2(min.X, max.Y), _transform);
			min = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
			max = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
		}

		return max.X <= clip.X ||
		       max.Y <= clip.Y ||
		       min.X >= clip.Z ||
		       min.Y >= clip.W;
	}

	private void AddCorner(Vector2 center, float radius, float startAngle, float endAngle, int segments, uint color)
	{
		for (var i = 0; i <= segments; i++)
		{
			var angle = startAngle + (endAngle - startAngle) * (i / (float)segments);
			var position = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
			_vertices[_vertexCount++] = new UiVertex(position, WhiteUv, color);
		}
	}

	public UiFrameData BuildFrame(int width, int height, UiTextureAtlas whiteAtlas)
	{
		ObjectDisposedException.ThrowIf(_transferred, this);
		var commandCount = _batches.Count;
		var commands = ArrayPool<UiDrawCommand>.Shared.Rent(Math.Max(1, commandCount));
		for (var i = 0; i < commandCount; i++)
		{
			var batch = _batches[i];
			commands[i] = new UiDrawCommand(
				(i + 1 < commandCount ? _batches[i + 1].Start : _indexCount) - batch.Start,
				batch.Start,
				0,
				batch.Clip ?? new Vector4(0, 0, width, height),
				UiTextureIds.FontAtlas,
				batch.Atlas,
				batch.Range,
				solid: batch.Atlas is null && batch.Image is null,
				image: batch.Image,
				textDilation: batch.Dilation);
		}

		_transferred = true;
		var frame = new UiFrameData
		{
			VertexCount = _vertexCount,
			IndexCount = _indexCount,
			CommandCount = commandCount,
			DisplayPos = Vector2.Zero,
			DisplaySize = new Vector2(width, height),
			FramebufferSize = new Vector2(width, height),
			DeltaTime = 1f / 60f,
			Vertices = _vertices,
			Indices = _indices,
			Commands = commands,
			HasFontAtlas = true,
			FontAtlas = whiteAtlas
		};
		frame.SetRelease(ReturnPooledFrame);
		return frame;
	}

	private void EnsureVertices(int additional)
	{
		if (_vertexCount <= _vertices.Length - additional) return;
		var replacement = ArrayPool<UiVertex>.Shared.Rent(Math.Max(_vertexCount + additional, _vertices.Length * 2));
		_vertices.AsSpan(0, _vertexCount).CopyTo(replacement);
		ArrayPool<UiVertex>.Shared.Return(_vertices, clearArray: false);
		_vertices = replacement;
	}

	private void EnsureIndices(int additional)
	{
		if (_indexCount <= _indices.Length - additional) return;
		var replacement = ArrayPool<uint>.Shared.Rent(Math.Max(_indexCount + additional, _indices.Length * 2));
		_indices.AsSpan(0, _indexCount).CopyTo(replacement);
		ArrayPool<uint>.Shared.Return(_indices, clearArray: false);
		_indices = replacement;
	}

	private static void ReturnPooledFrame(UiFrameData frame)
	{
		if (frame.Vertices.Length > 0) ArrayPool<UiVertex>.Shared.Return(frame.Vertices, clearArray: false);
		if (frame.Indices.Length > 0) ArrayPool<uint>.Shared.Return(frame.Indices, clearArray: false);
		if (frame.Commands.Length > 0) ArrayPool<UiDrawCommand>.Shared.Return(frame.Commands, clearArray: true);
	}

	public void Dispose()
	{
		if (_transferred) return;
		ArrayPool<UiVertex>.Shared.Return(_vertices, clearArray: false);
		ArrayPool<uint>.Shared.Return(_indices, clearArray: false);
		_transferred = true;
	}
}
