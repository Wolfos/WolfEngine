using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine.UI.Tests;

public sealed class UiTransformTests
{
	[TestCase("translate(10px, -4px)")]
	[TestCase("translateX(5%)")]
	[TestCase("translateY(2em)")]
	[TestCase("scale(2)")]
	[TestCase("scale(150%, 0.5)")]
	[TestCase("scaleX(-1)")]
	[TestCase("rotate(45deg)")]
	[TestCase("rotate(0.25turn) translate(-50%, -50%)")]
	[TestCase("rotate(0)")]
	[TestCase("none")]
	public void ValidTransformsParse(string value)
	{
		Assert.That(UiTransform.TryParse(value.ToLowerInvariant(), out _), Is.True);
	}

	[TestCase("")]
	[TestCase("translate()")]
	[TestCase("translate(auto)")]
	[TestCase("rotate(45)")]
	[TestCase("skew(10deg)")]
	[TestCase("scale(1, 2, 3)")]
	[TestCase("translate(10px")]
	public void InvalidTransformsAreRejected(string value)
	{
		Assert.That(UiTransform.TryParse(value, out _), Is.False);
	}

	[Test]
	public void PercentageTranslationIsOfTheElementsOwnBox()
	{
		Assert.That(UiTransform.TryParse("translate(-50%, -50%)", out var transform), Is.True);

		var matrix = transform.Resolve(new Vector2(100, 50), new Vector2(200, 40), 1280, 720, 16, 16);

		Assert.That(Vector2.Transform(Vector2.Zero, matrix), Is.EqualTo(new Vector2(-100, -20)));
	}

	[Test]
	public void FunctionsApplyRightToLeftAboutTheOrigin()
	{
		// As in CSS, the rightmost function moves the element first: shifted 10px right, then turned a quarter
		// clockwise (Y down) about the origin.
		Assert.That(UiTransform.TryParse("rotate(90deg) translatex(10px)", out var transform), Is.True);

		var origin = new Vector2(50, 50);
		var matrix = transform.Resolve(origin, new Vector2(100, 100), 1280, 720, 16, 16);
		var moved = Vector2.Transform(origin, matrix);

		Assert.That(moved.X, Is.EqualTo(50).Within(1e-4f));
		Assert.That(moved.Y, Is.EqualTo(60).Within(1e-4f));
	}

	[Test]
	public void StylesheetCascadesTransformAndOrigin()
	{
		var sheet = CssStyleSheet.Parse(".box { transform: translate(-50%, 0) scale(2); transform-origin: left top; }");
		var node = new UiNode { Name = "div" };
		node.Attributes["class"] = "box";

		sheet.Apply(node, 800, 600);

		Assert.That(node.Style.Transform.Operations, Has.Count.EqualTo(2));
		Assert.That(node.Style.TransformOrigin.X, Is.EqualTo(new UiLength(0, UiLengthUnit.Percent)));
		Assert.That(node.Style.TransformOrigin.Y, Is.EqualTo(new UiLength(0, UiLengthUnit.Percent)));
		Assert.That(sheet.Diagnostics, Is.Empty);
	}

	[Test]
	public void UnsupportedTransformWarnsAndKeepsTheCascade()
	{
		var sheet = CssStyleSheet.Parse(".box { transform: scale(2); } .box { transform: skew(10deg); }");
		var node = new UiNode { Name = "div" };
		node.Attributes["class"] = "box";

		sheet.Apply(node, 800, 600);

		Assert.That(node.Style.Transform.Source, Is.EqualTo("scale(2)"));
		Assert.That(sheet.Diagnostics, Has.Count.EqualTo(1));
	}

	[Test]
	public void TransformedBoxIsDrawnTurnedAndScaledToPhysicalPixels()
	{
		var root = new UiNode { Name = "root", Width = 200, Height = 100 };
		var box = new UiNode
		{
			Name = "div",
			Left = 50,
			Top = 25,
			Width = 100,
			Height = 50,
			Style = ComputedStyle.Default with { Background = ColorRGBA.White }
		};
		root.Children.Add(box);
		box.PaintTransform = Matrix3x2.CreateRotation(MathF.PI * 0.5f, new Vector2(100, 50));
		box.HasPaintTransform = true;

		var frame = new UiFrameBuilder().Build(root, 400, 200, 2);
		try
		{
			var min = new Vector2(float.MaxValue);
			var max = new Vector2(float.MinValue);
			for (var i = 0; i < frame.VertexCount; i++)
			{
				min = Vector2.Min(min, frame.Vertices[i].Position);
				max = Vector2.Max(max, frame.Vertices[i].Position);
			}

			// 100 by 50 turned about its centre (100, 50) is 50 by 100, at 2× scale.
			Assert.That(min.X, Is.EqualTo(150).Within(1e-3f));
			Assert.That(min.Y, Is.EqualTo(0).Within(1e-3f));
			Assert.That(max.X, Is.EqualTo(250).Within(1e-3f));
			Assert.That(max.Y, Is.EqualTo(200).Within(1e-3f));
		}
		finally
		{
			frame.Release();
		}
	}

	[Test]
	public void TransformedClipCutsChildrenToTheTurnedBox()
	{
		var root = new UiNode { Name = "root", Width = 200, Height = 200 };
		var clip = new UiNode
		{
			Name = "div",
			Left = 50,
			Top = 50,
			Width = 100,
			Height = 100,
			Style = ComputedStyle.Default with { ClipOverflow = true }
		};
		var child = new UiNode
		{
			Name = "div",
			Left = 0,
			Top = 0,
			Width = 200,
			Height = 200,
			Style = ComputedStyle.Default with { Background = ColorRGBA.White }
		};
		clip.Children.Add(child);
		root.Children.Add(clip);
		var turn = Matrix3x2.CreateRotation(MathF.PI * 0.25f, new Vector2(100, 100));
		clip.PaintTransform = turn;
		clip.HasPaintTransform = true;
		child.PaintTransform = turn;
		child.HasPaintTransform = true;

		var frame = new UiFrameBuilder().Build(root, 200, 200);
		try
		{
			// The child fills the clip's turned square: a diamond reaching 50·√2 from the centre on each axis.
			var reach = 50 * MathF.Sqrt(2);
			for (var i = 0; i < frame.VertexCount; i++)
			{
				var offset = frame.Vertices[i].Position - new Vector2(100, 100);
				Assert.That(MathF.Abs(offset.X) + MathF.Abs(offset.Y), Is.LessThanOrEqualTo(reach + 1e-2f));
			}

			Assert.That(frame.VertexCount, Is.GreaterThanOrEqualTo(3));
		}
		finally
		{
			frame.Release();
		}
	}
}
