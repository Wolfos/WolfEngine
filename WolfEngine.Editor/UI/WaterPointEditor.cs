using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Scene-view handles for the selected <see cref="WaterBody"/>. They draw its points: a river's centreline with a line
/// across each point as wide as the river is there, or a lake's outline. A click on a point selects it for the transform
/// gizmo, and Escape lets go of it so the gizmo moves the whole body again.
/// </summary>
internal sealed class WaterPointEditor
{
	public const float PickRadiusPixels = 8.0f;

	private const float PointRadius = 4.0f;
	private const float SelectedPointRadius = 6.0f;
	private const float LineThickness = 2.0f;

	private static readonly ColorRGBA PathColor = new(0.35f, 0.8f, 1.0f, 0.9f);
	private static readonly ColorRGBA WidthColor = new(0.35f, 0.8f, 1.0f, 0.45f);
	private static readonly ColorRGBA SelectedColor = new(1.0f, 0.78f, 0.25f, 1.0f);

	private Entity _entity;
	private Vector2[] _screen = [];
	private bool[] _visible = [];

	/// <summary>The selected point of the body, or -1 when none is.</summary>
	public int SelectedPoint { get; private set; } = -1;

	/// <summary>
	/// Draws the handles of <paramref name="entity"/> when it is a water body, and forgets the selected point when the
	/// selection moved to another entity. Returns false for anything that is not a water body.
	/// </summary>
	public bool Draw(World world, Entity entity, in SceneViewportUiState viewport, Matrix4x4 worldToClip, ImDrawListPtr drawList)
	{
		if (world.IsAlive(entity) == false ||
		    world.HasComponent<WaterBody>(entity) == false ||
		    world.HasComponent<WorldTransform>(entity) == false)
		{
			Reset();
			return false;
		}

		if (entity != _entity)
		{
			_entity = entity;
			SelectedPoint = -1;
		}

		ref var body = ref world.GetComponent<WaterBody>(entity);
		var points = body.Points ?? [];
		if (SelectedPoint >= points.Length)
		{
			SelectedPoint = -1;
		}

		if (ImGui.IsKeyPressed(ImGuiKey.Escape) && viewport.Hovered)
		{
			SelectedPoint = -1;
		}

		var localToWorld = world.GetComponent<WorldTransform>(entity).LocalToWorld;
		Project(body, localToWorld, viewport, worldToClip);

		var pathColor = ImGui.ColorConvertFloat4ToU32(PathColor);
		var widthColor = ImGui.ColorConvertFloat4ToU32(WidthColor);
		var selectedColor = ImGui.ColorConvertFloat4ToU32(SelectedColor);
		var segmentCount = body.Kind == WaterBodyKind.Lake ? points.Length : points.Length - 1;
		for (var i = 0; i < segmentCount; i++)
		{
			var next = (i + 1) % points.Length;
			if (_visible[i] && _visible[next])
			{
				drawList.AddLine(_screen[i], _screen[next], pathColor, LineThickness);
			}
		}

		if (body.Kind == WaterBodyKind.River)
		{
			DrawWidths(body, localToWorld, viewport, worldToClip, drawList, widthColor);
		}

		for (var i = 0; i < points.Length; i++)
		{
			if (_visible[i] == false)
			{
				continue;
			}

			var selected = i == SelectedPoint;
			drawList.AddCircleFilled(
				_screen[i],
				selected ? SelectedPointRadius : PointRadius,
				selected ? selectedColor : pathColor);
		}

		return true;
	}

	/// <summary>Selects the point under the pointer, if one is within <see cref="PickRadiusPixels"/>.</summary>
	public bool TryPick(Vector2 pointer)
	{
		var best = -1;
		var bestDistanceSquared = PickRadiusPixels * PickRadiusPixels;
		for (var i = 0; i < _visible.Length; i++)
		{
			if (_visible[i] == false)
			{
				continue;
			}

			var distanceSquared = Vector2.DistanceSquared(pointer, _screen[i]);
			if (distanceSquared <= bestDistanceSquared)
			{
				best = i;
				bestDistanceSquared = distanceSquared;
			}
		}

		if (best < 0)
		{
			return false;
		}

		SelectedPoint = best;
		return true;
	}

	public void Reset()
	{
		_entity = default;
		SelectedPoint = -1;
	}

	private void Project(in WaterBody body, Matrix4x4 localToWorld, in SceneViewportUiState viewport, Matrix4x4 worldToClip)
	{
		var points = body.Points ?? [];
		if (_screen.Length != points.Length)
		{
			_screen = new Vector2[points.Length];
			_visible = new bool[points.Length];
		}

		for (var i = 0; i < points.Length; i++)
		{
			var world = Vector3.Transform(WaterPointGizmoTarget.GetLocalPosition(body, i), localToWorld);
			_visible[i] = TransformGizmo.TryProjectToScreen(world, worldToClip, viewport.ImageMin, viewport.ImageMax, out _screen[i]);
		}
	}

	/// <summary>A line across each river point, as wide as the river is there, level with the ground.</summary>
	private void DrawWidths(
		in WaterBody body,
		Matrix4x4 localToWorld,
		in SceneViewportUiState viewport,
		Matrix4x4 worldToClip,
		ImDrawListPtr drawList,
		uint color)
	{
		var points = body.Points;
		for (var i = 0; i < points.Length; i++)
		{
			if (_visible[i] == false)
			{
				continue;
			}

			var previous = points[Math.Max(0, i - 1)].Position;
			var next = points[Math.Min(points.Length - 1, i + 1)].Position;
			var along = new Vector3(next.X - previous.X, 0.0f, next.Z - previous.Z);
			if (along.LengthSquared() < 1e-8f)
			{
				continue;
			}

			var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, along)) * (points[i].Width * 0.5f);
			var left = Vector3.Transform(points[i].Position - right, localToWorld);
			var rightWorld = Vector3.Transform(points[i].Position + right, localToWorld);
			if (TransformGizmo.TryProjectToScreen(left, worldToClip, viewport.ImageMin, viewport.ImageMax, out var leftScreen) &&
			    TransformGizmo.TryProjectToScreen(rightWorld, worldToClip, viewport.ImageMin, viewport.ImageMax, out var rightScreen))
			{
				drawList.AddLine(leftScreen, rightScreen, color, 1.0f);
			}
		}
	}
}
