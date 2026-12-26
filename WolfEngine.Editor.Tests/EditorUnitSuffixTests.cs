using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Editor.UI;

namespace WolfEngine.Editor.Tests;

[NonParallelizable]
internal sealed class EditorUnitSuffixTests
{
	private const int VerticesPerGlyph = 4;

	private nint _context;

	[SetUp]
	public void SetUp()
	{
		_context = ImGui.CreateContext();
		var io = ImGui.GetIO();
		io.DisplaySize = new Vector2(800.0f, 600.0f);
		io.DeltaTime = 1.0f / 60.0f;
		io.Fonts.GetTexDataAsRGBA32(out nint pixels, out var width, out var height);
	}

	[TearDown]
	public void TearDown()
	{
		ImGui.DestroyContext(_context);
	}

	[TestCase(200.0f, "m", 1)]
	[TestCase(200.0f, "m/s", 3)]
	[TestCase(200.0f, null, 0)]
	[TestCase(45.0f, "m/s", 0)]
	public void TheWholeUnitIsDrawnOnlyWhenItFits(float inputWidth, string? unit, int expectedGlyphs)
	{
		var drawnVertices = 0;
		void DrawField()
		{
			var value = 500.0f;
			ImGui.SetNextItemWidth(inputWidth);
			ImGui.InputFloat("##value", ref value);
			var before = ImGui.GetWindowDrawList().VtxBuffer.Size;
			EditorUnitSuffix.Draw(unit, "500.000");
			drawnVertices = ImGui.GetWindowDrawList().VtxBuffer.Size - before;
		}

		DrawFrame(DrawField);
		DrawFrame(DrawField);

		Assert.That(drawnVertices, Is.EqualTo(expectedGlyphs * VerticesPerGlyph));
	}

	[Test]
	public void EditingHidesTheUnitAndStoresTheTypedValue()
	{
		var value = 500.0f;
		var position = Vector2.Zero;
		var active = false;
		var drawnWhileEditing = -1;
		void DrawField()
		{
			EditorUIUtility.InputFloat("Max distance", ref value, "m");
			position = new Vector2(ImGui.GetItemRectMin().X + 30.0f, ImGui.GetItemRectMax().Y - 12.0f);
			active = ImGui.IsItemActive();
		}

		void DrawInput()
		{
			var copy = value;
			ImGui.InputFloat("##probe", ref copy);
			if (ImGui.IsItemActive())
			{
				var before = ImGui.GetWindowDrawList().VtxBuffer.Size;
				EditorUnitSuffix.Draw("m", "500.000");
				drawnWhileEditing = ImGui.GetWindowDrawList().VtxBuffer.Size - before;
			}
		}

		DrawFrame(DrawField);
		DrawFrame(DrawField);
		Press(position, DrawField);
		ImGui.GetIO().AddInputCharactersUTF8("42");
		DrawFrame(DrawField);

		Assert.Multiple(() =>
		{
			Assert.That(active, Is.True);
			Assert.That(value, Is.EqualTo(42.0f));
		});

		var probe = Vector2.Zero;
		void DrawProbe()
		{
			DrawInput();
			probe = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;
		}

		DrawFrame(DrawProbe);
		DrawFrame(DrawProbe);
		Press(probe, DrawProbe);
		DrawFrame(DrawProbe);

		Assert.That(drawnWhileEditing, Is.Zero);
	}

	[Test]
	public void MembersReportTheirDeclaredUnit()
	{
		Assert.Multiple(() =>
		{
			Assert.That(InspectorLayout.GetUnit(typeof(UnitFields).GetField(nameof(UnitFields.Distance))), Is.EqualTo("m"));
			Assert.That(InspectorLayout.GetUnit(typeof(UnitFields).GetProperty(nameof(UnitFields.Duration))), Is.EqualTo("s"));
			Assert.That(InspectorLayout.GetUnit(typeof(UnitFields).GetField(nameof(UnitFields.Scale))), Is.Null);
			Assert.That(InspectorLayout.GetUnit(null), Is.Null);
		});
	}

	[TestCase("")]
	[TestCase("  ")]
	public void ABlankUnitIsRejected(string suffix)
	{
		Assert.That(() => new UnitAttribute(suffix), Throws.ArgumentException);
	}

	private static void DrawFrame(Action draw)
	{
		ImGui.NewFrame();
		ImGui.SetNextWindowPos(Vector2.Zero);
		ImGui.SetNextWindowSize(new Vector2(400.0f, 400.0f));
		ImGui.Begin("Test", ImGuiWindowFlags.NoSavedSettings);
		draw();
		ImGui.End();
		ImGui.Render();
	}

	private static void Press(Vector2 position, Action draw)
	{
		var io = ImGui.GetIO();
		io.MousePos = position;
		DrawFrame(draw);
		io.MouseDown[0] = true;
		DrawFrame(draw);
		io.MouseDown[0] = false;
		DrawFrame(draw);
	}

	private sealed class UnitFields
	{
		[Unit("m")]
		public float Distance = 0.0f;

		public float Scale = 1.0f;

		[Unit("s")]
		public float Duration { get; set; }
	}
}
