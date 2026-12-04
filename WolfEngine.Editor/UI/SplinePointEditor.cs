using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

/// <summary>Projects world positions into the scene view for the spline tool and its extensions to draw with.</summary>
internal readonly struct SplineToolView
{
	public SplineToolView(in SceneViewportUiState viewport, Matrix4x4 worldToClip, ImDrawListPtr drawList)
	{
		ImageMin = viewport.ImageMin;
		ImageMax = viewport.ImageMax;
		WorldToClip = worldToClip;
		DrawList = drawList;
	}

	public Vector2 ImageMin { get; }

	public Vector2 ImageMax { get; }

	public Matrix4x4 WorldToClip { get; }

	public ImDrawListPtr DrawList { get; }

	public bool TryProject(Vector3 worldPosition, out Vector2 screen)
	{
		return TransformGizmo.TryProjectToScreen(worldPosition, WorldToClip, ImageMin, ImageMax, out screen);
	}

	/// <summary>Draws a world-space polyline, leaving out pieces with an end behind the camera.</summary>
	public void DrawPolyline(ReadOnlySpan<Vector3> worldPoints, uint color, float thickness)
	{
		var hasPrevious = false;
		var previous = Vector2.Zero;
		for (var i = 0; i < worldPoints.Length; i++)
		{
			var visible = TryProject(worldPoints[i], out var screen);
			if (visible && hasPrevious)
			{
				DrawList.AddLine(previous, screen, color, thickness);
			}

			hasPrevious = visible;
			previous = screen;
		}
	}
}

/// <summary>
/// The scene-view spline tool, for the selected entity's <see cref="Spline"/>. It draws the sampled curve, its points
/// and what each component reading the spline adds, such as a river's width, and a panel for the selected point.
/// <list type="bullet">
/// <item>A click on a point selects it for the transform gizmo; Escape lets go of it, so the gizmo moves the entity.</item>
/// <item>Shift-click on the curve inserts a point there, with every channel interpolated.</item>
/// <item>Delete or Backspace deletes the selected point.</item>
/// <item>The panel edits the selected point's channels, and snaps it, or every point, to the terrain.</item>
/// </list>
/// Every change is one undo step, through <see cref="SplineEditing"/>.
/// </summary>
internal sealed class SplinePointEditor
{
	public const float PickRadiusPixels = 8.0f;

	/// <summary>How close to the curve a shift-click must be to insert a point, in pixels.</summary>
	public const float InsertRadiusPixels = 10.0f;

	private const float PointRadius = 4.0f;
	private const float SelectedPointRadius = 6.0f;
	private const float LineThickness = 2.0f;
	private const float PanelWidth = 260.0f;
	private const float PanelMargin = 16.0f;

	private static readonly ColorRGBA PathColor = new(0.35f, 0.8f, 1.0f, 0.9f);
	private static readonly ColorRGBA SelectedColor = new(1.0f, 0.78f, 0.25f, 1.0f);

	private Entity _entity;
	private Vector2[] _screen = [];
	private bool[] _visible = [];
	private Vector3[] _sampledWorld = [];
	private float[] _sampledParameters = [];
	private int _sampledSignature;
	private ISceneComponentEdit? _channelEdit;

	/// <summary>The selected point of the spline, or -1 when none is.</summary>
	public int SelectedPoint { get; private set; } = -1;

	/// <summary>
	/// Draws the tool for <paramref name="entity"/> when it has a spline, and forgets the selected point when the
	/// selection moved to another entity. Returns false for anything without a spline.
	/// </summary>
	public bool Draw(World world, Entity entity, in SceneViewportUiState viewport, Matrix4x4 worldToClip, ImDrawListPtr drawList)
	{
		if (world.IsAlive(entity) == false ||
		    world.HasComponent<Spline>(entity) == false ||
		    world.HasComponent<WorldTransform>(entity) == false)
		{
			Reset();
			return false;
		}

		if (entity != _entity)
		{
			Reset();
			_entity = entity;
		}

		var spline = world.GetComponent<Spline>(entity);
		var points = spline.Points ?? [];
		if (SelectedPoint >= points.Length)
		{
			SelectedPoint = -1;
		}

		if (ImGui.IsKeyPressed(ImGuiKey.Escape) && viewport.Hovered)
		{
			SelectedPoint = -1;
		}

		var localToWorld = world.GetComponent<WorldTransform>(entity).LocalToWorld;
		var view = new SplineToolView(viewport, worldToClip, drawList);
		Project(world, entity, spline, localToWorld, view);

		view.DrawPolyline(_sampledWorld, ImGui.ColorConvertFloat4ToU32(PathColor), LineThickness);
		for (var i = 0; i < SplineEditing.Extensions.Count; i++)
		{
			if (SplineEditing.Extensions[i].AppliesTo(world, entity))
			{
				SplineEditing.Extensions[i].Draw(world, entity, spline, view);
			}
		}

		var pathColor = ImGui.ColorConvertFloat4ToU32(PathColor);
		var selectedColor = ImGui.ColorConvertFloat4ToU32(SelectedColor);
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

	/// <summary>
	/// The panel for the selected point: its channels, delete, insert beside it, and snapping to the terrain. Draw after
	/// <see cref="Draw"/>, in the scene window.
	/// </summary>
	public void DrawPanel(EditorScene scene, ISceneAuthoringService authoring, in SceneViewportUiState viewport)
	{
		var world = scene.World;
		if (world.IsAlive(_entity) == false || world.HasComponent<Spline>(_entity) == false)
		{
			EndChannelEdit();
			return;
		}

		var spline = world.GetComponent<Spline>(_entity);
		var channelCount = spline.Channels?.Length ?? 0;
		// A title, then either a hint and a button, or a row per channel and two rows of buttons.
		var rows = SelectedPoint >= 0 ? 3 + channelCount : 4;
		var height = (ImGui.GetFrameHeightWithSpacing() * rows) + (ImGui.GetStyle().WindowPadding.Y * 2.0f);
		var position = new Vector2(viewport.ImageMax.X - PanelWidth - PanelMargin, viewport.ImageMin.Y + PanelMargin);
		if (position.X < viewport.ImageMin.X)
		{
			return;
		}

		ImGui.SetCursorScreenPos(position);
		ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 8.0f);
		ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.07f, 0.07f, 0.09f, 0.7f));
		if (ImGui.BeginChild(
			    "SplinePointPanel",
			    new Vector2(PanelWidth, height),
			    ImGuiChildFlags.Borders,
			    ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
		{
			DrawPanelContents(scene, authoring, spline);
		}

		ImGui.EndChild();
		ImGui.PopStyleColor();
		ImGui.PopStyleVar();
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

	/// <summary>
	/// The stretch of the curve under the pointer, as the point it starts at and how far along it towards the next, or
	/// false when the curve is not within <see cref="InsertRadiusPixels"/>.
	/// </summary>
	public bool TryPickCurve(Vector2 pointer, in SplineToolView view, out int segment, out float t)
	{
		segment = -1;
		t = 0.0f;
		var bestDistanceSquared = InsertRadiusPixels * InsertRadiusPixels;
		for (var i = 0; i + 1 < _sampledWorld.Length; i++)
		{
			if (view.TryProject(_sampledWorld[i], out var a) == false ||
			    view.TryProject(_sampledWorld[i + 1], out var b) == false)
			{
				continue;
			}

			var piece = b - a;
			var lengthSquared = piece.LengthSquared();
			var along = lengthSquared > 1e-6f ? Math.Clamp(Vector2.Dot(pointer - a, piece) / lengthSquared, 0.0f, 1.0f) : 0.0f;
			var distanceSquared = Vector2.DistanceSquared(pointer, a + (piece * along));
			if (distanceSquared > bestDistanceSquared)
			{
				continue;
			}

			bestDistanceSquared = distanceSquared;
			var parameter = _sampledParameters[i] + ((_sampledParameters[i + 1] - _sampledParameters[i]) * along);
			segment = (int)MathF.Floor(parameter);
			t = parameter - segment;
		}

		return segment >= 0;
	}

	/// <summary>
	/// Handles the tool's own input for the selected entity: shift-click inserts a point on the curve and Delete removes
	/// the selected one. Returns true when it used the input, so nothing else does.
	/// </summary>
	public bool HandleEditInput(
		EditorScene scene,
		ISceneAuthoringService authoring,
		in SceneViewportUiState viewport,
		in SplineToolView view)
	{
		var io = ImGui.GetIO();
		if (viewport.PointerAvailable &&
		    io.KeyShift &&
		    ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
		    TryPickCurve(io.MousePos, view, out var segment, out var t))
		{
			var inserted = SplineEditing.InsertPoint(authoring, scene, _entity, segment, t);
			if (inserted >= 0)
			{
				SelectedPoint = inserted;
			}

			return true;
		}

		if (SelectedPoint >= 0 &&
		    viewport.Hovered &&
		    io.WantTextInput == false &&
		    (ImGui.IsKeyPressed(ImGuiKey.Delete) || ImGui.IsKeyPressed(ImGuiKey.Backspace)))
		{
			if (SplineEditing.RemovePoint(authoring, scene, _entity, SelectedPoint))
			{
				SelectedPoint = -1;
			}

			return true;
		}

		return false;
	}

	public void Reset()
	{
		EndChannelEdit();
		_entity = default;
		SelectedPoint = -1;
		_sampledWorld = [];
		_sampledParameters = [];
	}

	private void DrawPanelContents(EditorScene scene, ISceneAuthoringService authoring, in Spline spline)
	{
		var world = scene.World;
		var count = spline.PointCount;
		ImGui.TextUnformatted(SelectedPoint >= 0 ? $"Spline point {SelectedPoint + 1} of {count}" : $"Spline, {count} points");
		if (SelectedPoint < 0)
		{
			ImGui.TextDisabled("Click a point to select it.");
			ImGui.TextDisabled("Shift-click the curve to add one.");
			if (ImGui.Button("Snap all to terrain"))
			{
				SplineEditing.SnapToTerrain(authoring, scene, _entity, null);
			}

			EndChannelEdit();
			return;
		}

		var channels = spline.Channels ?? [];
		for (var channel = 0; channel < channels.Length; channel++)
		{
			var value = channels[channel].GetValue(SelectedPoint);
			ImGui.SetNextItemWidth(PanelWidth * 0.5f);
			if (ImGui.DragFloat(channels[channel].Name, ref value, 0.05f))
			{
				_channelEdit ??= authoring.BeginComponentEdit(scene, [_entity], typeof(Spline), "Edit Spline Channel");
				var channelIndex = channel;
				var point = SelectedPoint;
				_channelEdit.Apply(target => world.GetComponent<Spline>(target).SetChannelValue(channelIndex, point, value));
			}

			if (ImGui.IsItemDeactivated())
			{
				EndChannelEdit();
			}
		}

		var segmentCount = spline.Closed ? count : count - 1;
		if (ImGui.Button("Insert after") && SelectedPoint < segmentCount)
		{
			SelectedPoint = SplineEditing.InsertPoint(authoring, scene, _entity, SelectedPoint, 0.5f);
		}

		ImGui.SameLine();
		ImGui.BeginDisabled(SplineEditing.CanRemovePoint(world, _entity, SelectedPoint) == false);
		if (ImGui.Button("Delete"))
		{
			SplineEditing.RemovePoint(authoring, scene, _entity, SelectedPoint);
			SelectedPoint = -1;
		}

		ImGui.EndDisabled();
		if (ImGui.Button("Snap to terrain") && SelectedPoint >= 0)
		{
			SplineEditing.SnapToTerrain(authoring, scene, _entity, SelectedPoint);
		}

		ImGui.SameLine();
		if (ImGui.Button("Snap all"))
		{
			SplineEditing.SnapToTerrain(authoring, scene, _entity, null);
		}
	}

	private void EndChannelEdit()
	{
		var edit = _channelEdit;
		_channelEdit = null;
		edit?.Commit();
	}

	private void Project(World world, Entity entity, in Spline spline, Matrix4x4 localToWorld, in SplineToolView view)
	{
		var points = spline.Points ?? [];
		if (_screen.Length != points.Length)
		{
			_screen = new Vector2[points.Length];
			_visible = new bool[points.Length];
		}

		for (var i = 0; i < points.Length; i++)
		{
			var shown = SplineEditing.ConstrainPoint(world, entity, points[i]);
			_visible[i] = view.TryProject(Vector3.Transform(shown, localToWorld), out _screen[i]);
		}

		// The curve as it is drawn by the extensions' constraints, such as a lake's outline flat at its surface.
		var shownPoints = new Vector3[points.Length];
		var hash = new HashCode();
		hash.Add(spline.Closed);
		hash.Add(spline.Interpolation);
		hash.Add(localToWorld);
		for (var i = 0; i < points.Length; i++)
		{
			shownPoints[i] = SplineEditing.ConstrainPoint(world, entity, points[i]);
			hash.Add(shownPoints[i]);
		}

		// Sampled again only when the curve or the transform changed, not every frame.
		var signature = hash.ToHashCode();
		if (signature == _sampledSignature && _sampledWorld.Length > 0)
		{
			return;
		}

		_sampledSignature = signature;
		var samples = SplineMath.Sample(shownPoints, spline.Closed, spline.Interpolation, []);
		_sampledWorld = new Vector3[samples.Count];
		_sampledParameters = samples.Parameters.ToArray();
		for (var i = 0; i < samples.Count; i++)
		{
			_sampledWorld[i] = Vector3.Transform(samples.Positions[i], localToWorld);
		}
	}
}
