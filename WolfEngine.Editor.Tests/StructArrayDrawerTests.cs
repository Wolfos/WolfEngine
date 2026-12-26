using System.Numerics;
using ImGuiNET;
using NSubstitute;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;

namespace WolfEngine.Editor.Tests;

[NonParallelizable]
internal sealed class StructArrayDrawerTests
{
	private nint _context;
	private PropertyDrawerRegistry _drawers = null!;

	[SetUp]
	public void SetUp()
	{
		_context = ImGui.CreateContext();
		var io = ImGui.GetIO();
		io.DisplaySize = new Vector2(800.0f, 800.0f);
		io.DeltaTime = 1.0f / 60.0f;
		io.Fonts.GetTexDataAsRGBA32(out nint pixels, out var width, out var height);
		_drawers = new PropertyDrawerRegistry(
			Substitute.For<IEditorProjectService>(),
			Substitute.For<IProjectTypeResolver>());
	}

	[TearDown]
	public void TearDown()
	{
		ImGui.DestroyContext(_context);
	}

	[Test]
	public void TheGroupStaysOpenWhenAnElementIsAddedAndRemoved()
	{
		var empty = Array.Empty<Key>();

		// An open empty group draws the header and the Add button, which is then the last item.
		var opened = DrawFrame(empty, forceOpen: true);
		var openEmptyHeight = opened.Height;

		var added = Click(opened.LastItemCenter, empty);
		var oneElement = (Key[])added.Value!;
		Assert.That(oneElement, Has.Length.EqualTo(1));

		// With one closed element, its Remove button is the last item.
		var afterAdd = DrawFrame(oneElement, forceOpen: false);
		Assert.That(afterAdd.Height, Is.GreaterThan(openEmptyHeight), "The group collapsed after adding an element.");

		var removed = Click(afterAdd.LastItemCenter, oneElement);
		var noElements = (Key[])removed.Value!;
		Assert.That(noElements, Is.Empty);

		var afterRemove = DrawFrame(noElements, forceOpen: false);
		Assert.That(afterRemove.Height, Is.EqualTo(openEmptyHeight), "The group collapsed after removing an element.");
	}

	private PropertyDrawerResult Click(Vector2 position, Key[] value)
	{
		var io = ImGui.GetIO();
		io.AddMousePosEvent(position.X, position.Y);
		io.AddMouseButtonEvent(0, true);
		DrawFrame(value, forceOpen: false);
		io.AddMouseButtonEvent(0, false);

		return DrawFrame(value, forceOpen: false).Result;
	}

	private (PropertyDrawerResult Result, float Height, Vector2 LastItemCenter) DrawFrame(Key[] value, bool forceOpen)
	{
		ImGui.NewFrame();
		ImGui.SetNextWindowPos(Vector2.Zero);
		ImGui.SetNextWindowSize(new Vector2(800.0f, 800.0f));
		ImGui.Begin("Struct array tests", ImGuiWindowFlags.NoSavedSettings);
		if (forceOpen)
		{
			ImGui.SetNextItemOpen(true, ImGuiCond.Always);
		}

		var top = ImGui.GetCursorPosY();
		var result = _drawers.Draw(new PropertyDrawerContext("Keys", typeof(Key[]), value));
		var height = ImGui.GetCursorPosY() - top;
		var lastItemCenter = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;
		ImGui.End();
		ImGui.Render();

		return (result, height, lastItemCenter);
	}

	private struct Key
	{
		public float Distance;
		public float Volume;
	}
}
