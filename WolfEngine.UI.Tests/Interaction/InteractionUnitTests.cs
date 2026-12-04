using System.Numerics;

namespace WolfEngine.UI.Tests;

/// <summary>The pure parts of the interaction features: editing, nine-slice layout, clipping and transitions.</summary>
public sealed class InteractionUnitTests
{
	[Test]
	public void EditingStepsOverSurrogatePairsAndWords()
	{
		var state = new UiTextEditState
		{
			Text = "go 🐺 now"
		};
		UiTextEditing.MoveTo(state, state.Text.Length, extend: false);

		UiTextEditing.Move(state, forward: false, word: true, extend: false);
		Assert.That(state.Caret, Is.EqualTo(6));

		UiTextEditing.Move(state, forward: false, word: false, extend: false);
		UiTextEditing.Move(state, forward: false, word: false, extend: false);
		Assert.That(state.Caret, Is.EqualTo(3), "the wolf is one text element of two UTF-16 units");

		UiTextEditing.MoveTo(state, 5, extend: false);
		Assert.That(UiTextEditing.DeleteBackward(state, word: false), Is.True);
		Assert.That(state.Text, Is.EqualTo("go  now"));

		UiTextEditing.MoveTo(state, 0, extend: false);
		UiTextEditing.MoveTo(state, 2, extend: true);
		UiTextEditing.Insert(state, "to\u0007");
		Assert.That(state.Text, Is.EqualTo("to  now"), "control characters are dropped");
		Assert.That(state.Caret, Is.EqualTo(2));
	}

	[Test]
	public void MaxLengthNeverSplitsASurrogatePair()
	{
		var state = new UiTextEditState
		{
			Text = "ab",
			Caret = 2,
			Anchor = 2,
			MaxLength = 3
		};

		UiTextEditing.Insert(state, "🐺");
		Assert.That(state.Text, Is.EqualTo("ab"));

		UiTextEditing.Insert(state, "c🐺");
		Assert.That(state.Text, Is.EqualTo("abc"));
	}

	[Test]
	public void CaretStopsAdvanceMonotonically()
	{
		var text = new UiTextService();
		var stops = new float[6];
		text.CaretStops("ab cd", ComputedStyle.Default, stops);

		for (var i = 1; i < stops.Length; i++)
		{
			Assert.That(stops[i], Is.GreaterThan(stops[i - 1]));
		}

		Assert.That(stops[0], Is.Zero);
	}

	[Test]
	public void NineSliceStretchKeepsCornersAndSkipsCentreWithoutFill()
	{
		Assert.That(UiBorderImages.TryParseShorthand("url(\"/Assets/UI/Frame.png\") 16 / 8px", out var image), Is.True);
		Assert.That(image.Source, Is.EqualTo("/Assets/UI/Frame.png"));
		Assert.That(image.Fill, Is.False);

		var tiles = new List<UiBackgroundTile>();
		UiBorderImages.Layout(Vector2.Zero, new Vector2(100, 60), 64, 64, image, 1280, 720, 16, 16, tiles);

		Assert.That(tiles, Has.Count.EqualTo(8));
		var topLeft = tiles[0];
		Assert.That(topLeft.Max, Is.EqualTo(new Vector2(8, 8)));
		Assert.That(topLeft.UvMax, Is.EqualTo(new Vector2(0.25f, 0.25f)));

		Assert.That(UiBorderImages.TryParseSlice("16 fill", out var slice, out var fill), Is.True);
		tiles.Clear();
		UiBorderImages.Layout(Vector2.Zero, new Vector2(100, 60), 64, 64, image with { Slice = slice, Fill = fill }, 1280, 720, 16, 16, tiles);
		Assert.That(tiles, Has.Count.EqualTo(9));
		Assert.That(tiles[^1].Min, Is.EqualTo(new Vector2(8, 8)));
		Assert.That(tiles[^1].Max, Is.EqualTo(new Vector2(92, 52)));
	}

	[Test]
	public void NineSliceRepeatAndRoundTileTheEdges()
	{
		var image = UiBorderImage.None with
		{
			Source = "/Assets/UI/Frame.png",
			Slice = new UiEdges(UiLength.Pixels(10), UiLength.Pixels(10), UiLength.Pixels(10), UiLength.Pixels(10)),
			RepeatX = UiBorderImageRepeat.Round
		};
		var tiles = new List<UiBackgroundTile>();

		// The texture's centre is 20 pixels wide; the top edge spans 85, so round fits 4 tiles of 21.25.
		UiBorderImages.Layout(Vector2.Zero, new Vector2(105, 40), 40, 40, image, 1280, 720, 16, 16, tiles);
		var top = tiles.Where(tile => tile.Min.Y == 0 && tile.Min.X >= 10 && tile.Max.X <= 95).ToList();
		Assert.That(top, Has.Count.EqualTo(4));
		Assert.That(top[0].Max.X - top[0].Min.X, Is.EqualTo(21.25f).Within(0.001f));

		tiles.Clear();
		UiBorderImages.Layout(Vector2.Zero, new Vector2(105, 40), 40, 40, image with { RepeatX = UiBorderImageRepeat.Repeat }, 1280, 720, 16, 16, tiles);
		top = tiles.Where(tile => tile.Min.Y == 0 && tile.Min.X >= 10 && tile.Max.X <= 95).ToList();
		Assert.That(top, Has.Count.EqualTo(5), "an odd count, centred, with the ends cut");
		Assert.That(top[2].Min.X + top[2].Max.X, Is.EqualTo(105).Within(0.001f));
		Assert.That(top[0].UvMin.X, Is.GreaterThan(0.25f), "the first tile is cut");
	}

	[Test]
	public void NineSliceSidesShrinkTogetherInASmallBox()
	{
		var image = UiBorderImage.None with
		{
			Source = "/Assets/UI/Frame.png",
			Slice = new UiEdges(UiLength.Pixels(20), UiLength.Pixels(20), UiLength.Pixels(20), UiLength.Pixels(20))
		};
		var tiles = new List<UiBackgroundTile>();

		UiBorderImages.Layout(Vector2.Zero, new Vector2(20, 100), 64, 64, image, 1280, 720, 16, 16, tiles);

		Assert.That(tiles[0].Max, Is.EqualTo(new Vector2(10, 10)));
	}

	[Test]
	public void RoundedClipKeepsTextureCoordinatesAffine()
	{
		var outline = new Vector2[UiClipping.MaxOutlinePoints];
		var count = UiClipping.RoundedRectOutline(Vector2.Zero, new Vector2(100, 100), 50, outline);
		var polygon = new UiClipVertex[UiClipping.MaxPolygonVertices];
		var scratch = new UiClipVertex[UiClipping.MaxPolygonVertices];
		polygon[0] = new UiClipVertex(new Vector2(0, 0), new Vector2(0, 0));
		polygon[1] = new UiClipVertex(new Vector2(100, 0), new Vector2(1, 0));
		polygon[2] = new UiClipVertex(new Vector2(100, 100), new Vector2(1, 1));
		polygon[3] = new UiClipVertex(new Vector2(0, 100), new Vector2(0, 1));

		var clipped = UiClipping.Clip(polygon, 4, outline.AsSpan(0, count), scratch);

		Assert.That(clipped, Is.GreaterThanOrEqualTo(8));
		for (var i = 0; i < clipped; i++)
		{
			var vertex = polygon[i];
			Assert.That(Vector2.Distance(vertex.Position, new Vector2(50, 50)), Is.LessThanOrEqualTo(50.01f));
			Assert.That(vertex.Uv.X, Is.EqualTo(vertex.Position.X / 100).Within(1e-4f));
			Assert.That(vertex.Uv.Y, Is.EqualTo(vertex.Position.Y / 100).Within(1e-4f));
		}

		Assert.That(UiClipping.InsideRoundedRect(new Vector2(2, 2), Vector2.Zero, new Vector2(100, 100), 50), Is.False);
		Assert.That(UiClipping.InsideRoundedRect(new Vector2(50, 2), Vector2.Zero, new Vector2(100, 100), 50), Is.True);
	}

	[Test]
	public void GeometryInsideARoundClipStaysInsideIt()
	{
		var builder = new UiGeometryBuilder();
		builder.Prepare();
		builder.SetClip(new Vector4(0, 0, 200, 200));
		builder.PushRoundClip(new Vector2(0, 0), new Vector2(100, 100), 50);
		builder.AddFilledRect(new Vector2(-20, -20), new Vector2(120, 120), 0xffffffff);
		builder.PopRoundClip();
		builder.AddFilledRect(new Vector2(150, 150), new Vector2(160, 160), 0xffffffff);
		var frame = builder.BuildFrame(200, 200, new Rendering.UI.UiTextureAtlas { Width = 1, Height = 1, PixelsRgba = [255, 255, 255, 255] });

		try
		{
			var circle = frame.VertexCount - 4;
			for (var i = 0; i < circle; i++)
			{
				Assert.That(Vector2.Distance(frame.Vertices[i].Position, new Vector2(50, 50)), Is.LessThanOrEqualTo(50.01f));
			}

			Assert.That(frame.Vertices[circle].Position, Is.EqualTo(new Vector2(150, 150)), "popping the clip restores plain quads");
		}
		finally
		{
			frame.Release();
		}
	}

	[TestCase("opacity 0.3s", 0.3f, 0.0f, "Ease")]
	[TestCase("opacity 250ms ease-out 0.1s", 0.25f, 0.1f, "EaseOut")]
	[TestCase("all 1s linear", 1.0f, 0.0f, "Linear")]
	public void TransitionParses(string value, float duration, float delay, string easingName)
	{
		var easing = Enum.Parse<UiEasing>(easingName);
		Assert.That(UiOpacityTransitions.TryParse(value, out var transition), Is.True);
		Assert.That(transition.Duration, Is.EqualTo(duration).Within(1e-6f));
		Assert.That(transition.Delay, Is.EqualTo(delay).Within(1e-6f));
		Assert.That(transition.Easing, Is.EqualTo(easing));
	}

	[Test]
	public void TransitionOfAnotherPropertyIsRejected()
	{
		Assert.That(UiOpacityTransitions.TryParse("transform 0.3s", out _), Is.False);
		Assert.That(UiOpacityTransitions.TryParse("opacity 0.3s, transform 1s", out _), Is.False);
		Assert.That(UiOpacityTransitions.TryParse("none", out var none), Is.True);
		Assert.That(none.Active, Is.False);
	}

	[Test]
	public void EasingCurvesHitTheirEnds()
	{
		foreach (var easing in Enum.GetValues<UiEasing>())
		{
			Assert.That(UiOpacityTransitions.Ease(easing, 0), Is.EqualTo(0).Within(1e-4f));
			Assert.That(UiOpacityTransitions.Ease(easing, 1), Is.EqualTo(1).Within(1e-4f));
		}

		Assert.That(UiOpacityTransitions.Ease(UiEasing.EaseOut, 0.5f), Is.GreaterThan(0.5f));
		Assert.That(UiOpacityTransitions.Ease(UiEasing.EaseIn, 0.5f), Is.LessThan(0.5f));
	}

	[Test]
	public void NewCssPropertiesParse()
	{
		var sheet = CssStyleSheet.Parse(
			".panel { overflow: hidden auto; scrollbar-width: thin; scrollbar-color: #ff0000 #00000080; border-radius: 50%; " +
			"border-image: url('/Assets/UI/Frame.png') 12 fill / 6px round stretch; caret-color: #00ff00; }");
		var node = new UiNode { Name = "div" };
		node.Attributes["class"] = "panel";

		sheet.Apply(node, 100, 100);

		Assert.That(sheet.Diagnostics, Is.Empty);
		Assert.That(node.Style.ClipOverflow, Is.True);
		Assert.That(node.Style.ScrollX, Is.False);
		Assert.That(node.Style.ScrollY, Is.True);
		Assert.That(node.Style.ScrollbarWidth, Is.EqualTo(UiScrollbarWidth.Thin));
		Assert.That(node.Style.ScrollbarThumb.R, Is.EqualTo(1));
		Assert.That(node.Style.BorderRadiusPercent, Is.True);
		Assert.That(node.Style.BorderImage.Source, Is.EqualTo("/Assets/UI/Frame.png"));
		Assert.That(node.Style.BorderImage.Fill, Is.True);
		Assert.That(node.Style.BorderImage.Width.Top, Is.EqualTo(UiLength.Pixels(6)));
		Assert.That(node.Style.BorderImage.RepeatX, Is.EqualTo(UiBorderImageRepeat.Round));
		Assert.That(node.Style.BorderImage.RepeatY, Is.EqualTo(UiBorderImageRepeat.Stretch));
		Assert.That(node.Style.CaretColor!.Value.G, Is.EqualTo(1));
	}
}
