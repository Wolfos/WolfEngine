using System.Numerics;
using ImGuiNET;
using WolfEngine.Animation;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

internal sealed partial class AnimationClipTimelineWindow
{
	private static readonly uint MarkerColor = Pack(new ColorRGBA(0.98f, 0.58f, 0.36f, 1));
	private static readonly uint CurveColor = Pack(new ColorRGBA(0.30f, 0.84f, 0.75f, 1));

	private int _curveIndex;
	private AnnotationDrag? _drag;
	private IDisposable? _dragEdit;
	private AnimationClipMetadataEditor Selection => _session.Annotations;
	private float X(float seconds) => _view.FrameToX(seconds * _session.FramesPerSecond);

	private float PointerTime(float x)
	{
		var frame = _view.XToFrame(x);
		return Selection.Time(ImGui.GetIO().KeyAlt ? frame : MathF.Round(frame));
	}

	private void DrawMarkers(List<AnimationMarker> markers, float left, float width, float height)
	{
		var top = ImGui.GetCursorScreenPos().Y;
		var ordered = markers.OrderBy(marker => marker.Time).ToArray();
		var gap = ImGui.GetStyle().ItemSpacing.X;
		ImGui.SetNextItemWidth(NameColumnWidth - height - gap * 2);
		if (ImGui.BeginCombo("##Markers", $"Markers ({markers.Count})"))
		{
			for (var i = 0; i < ordered.Length; i++)
			{
				var marker = ordered[i];
				if (ImGui.Selectable($"{marker.Time * _session.FramesPerSecond:0.##}   {marker.Name}##{i}", Selection.Marker == marker))
					Selection.Select(marker);
			}

			ImGui.EndCombo();
		}

		ImGui.SameLine();
		ImGui.BeginDisabled(!_session.CanEditMetadata);
		if (ImGui.Button("+##Marker", new Vector2(height))) Selection.AddMarker(Selection.Time(_session.PlayheadFrame));
		ImGui.EndDisabled();
		if (ImGui.IsItemHovered()) ImGui.SetTooltip("Add marker at playhead");

		ImGui.SameLine();
		var origin = new Vector2(left, top);
		var end = origin + new Vector2(width, height);
		ImGui.SetCursorScreenPos(origin);
		ImGui.InvisibleButton("##MarkerLane", end - origin);
		var hovered = ImGui.IsItemHovered();
		var mouse = ImGui.GetMousePos();
		var draw = ImGui.GetWindowDrawList();
		draw.PushClipRect(origin, end, true);
		draw.AddRectFilled(origin, end, RowStripeColor);
		DrawFrameGrid(draw, left, end.X, top, end.Y);
		DrawPlayheadLine(draw, top, end.Y);
		AnimationMarker? hit = null;
		var closest = float.MaxValue;
		var freeLeft = left;
		for (var i = 0; i < ordered.Length; i++)
		{
			var marker = ordered[i];
			var x = X(marker.Time);
			if (x < left - 6 || x > end.X + 6) continue;
			var next = i + 1 < ordered.Length ? Math.Min(end.X, X(ordered[i + 1].Time)) : end.X;
			var color = Selection.Marker == marker ? SelectedKeyColor : MarkerColor;
			var center = top + height * 0.5f;
			draw.AddRectFilled(new(x - 5, center - 7), new(x + 5, center + 2), color);
			draw.AddTriangleFilled(new(x - 5, center + 2), new(x + 5, center + 2), new(x, center + 8), color);
			var textWidth = ImGui.CalcTextSize(marker.Name).X;
			var textX = x + 8 + textWidth < next - 7 ? x + 8 : x - 8 - textWidth;
			var showName = textX >= freeLeft;
			if (showName)
				draw.AddText(new(textX, center - ImGui.GetTextLineHeight() / 2), color, marker.Name);
			freeLeft = showName && textX > x ? textX + textWidth + 6 : x + 8;

			var distance = MathF.Abs(mouse.X - x);
			if (distance < closest && (distance <= DiamondHitRadius || (showName && mouse.X >= textX && mouse.X <= textX + textWidth)))
			{
				hit = marker;
				closest = distance;
			}
		}

		draw.PopClipRect();
		if (hovered)
		{
			HandleZoomAndPan(left);
			if (hit is not null)
			{
				ImGui.SetTooltip($"{hit.Name}   {TimeLabel(hit.Time)}");
				if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
				{
					Selection.Select(hit);
					_drag = new AnnotationDrag(mouse, hit.Time, 0, default);
				}
			}
			else if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
			{
				Selection.AddMarker(PointerTime(mouse.X));
			}
			else if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
			{
				Selection.ClearSelection();
				_session.SetPlayhead(_view.XToNearestFrame(mouse.X));
			}
		}

		if (ImGui.IsItemActive() && Selection.Marker is not null) UpdateDrag(mouse);
	}

	private string TimeLabel(float time) => $"Frame {time * _session.FramesPerSecond:0.##}  ({time:0.000}s)";

	private void DrawCurves(List<AnimationCurve> curves, float left, float width)
	{
		var height = ImGui.GetContentRegionAvail().Y;
		var origin = new Vector2(left, ImGui.GetCursorScreenPos().Y);
		_curveIndex = Math.Clamp(_curveIndex, 0, Math.Max(0, curves.Count - 1));
		var sidebarWidth = NameColumnWidth - ImGui.GetStyle().ItemSpacing.X;
		if (ImGui.BeginChild("##CurveTracks", new Vector2(sidebarWidth, height)))
		{
			ImGui.BeginDisabled(!_session.CanEditMetadata);
			if (ImGui.Button("+ Curve"))
			{
				Selection.AddCurve();
				_curveIndex = curves.Count - 1;
			}

			ImGui.SameLine();
			ImGui.BeginDisabled(curves.Count == 0);
			if (ImGui.Button("+ Key"))
				Selection.AddKey(curves[_curveIndex], Selection.Time(_session.PlayheadFrame));
			if (ImGui.IsItemHovered()) ImGui.SetTooltip("Add key at playhead");
			ImGui.EndDisabled();
			ImGui.EndDisabled();

			ImGui.PushStyleColor(ImGuiCol.Header, RowHighlightColor);
			ImGui.PushStyleVar(ImGuiStyleVar.SelectableTextAlign, new Vector2(0, 0.5f));
			for (var i = 0; i < curves.Count; i++)
			{
				var curve = curves[i];
				ImGui.Indent(6);
				if (ImGui.Selectable($"{curve.Name}##{i}", i == _curveIndex, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetTextLineHeight() + 6)))
				{
					_curveIndex = i;
					Selection.Select(curve);
				}

				if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{curve.Name}   {curve.Times.Length} keys");
				ImGui.Unindent(6);
			}
			ImGui.PopStyleVar();
			ImGui.PopStyleColor();
		}

		ImGui.EndChild();
		ImGui.SameLine();
		ImGui.SetCursorScreenPos(origin);
		var end = origin + new Vector2(width, height);
		ImGui.InvisibleButton("##CurveGraph", end - origin);
		var draw = ImGui.GetWindowDrawList();
		draw.PushClipRect(origin, end, true);
		draw.AddRectFilled(origin, end, ImGui.GetColorU32(ImGuiCol.ChildBg));
		DrawFrameGrid(draw, left, end.X, origin.Y, end.Y);
		DrawPlayheadLine(draw, origin.Y, end.Y);
		draw.PopClipRect();
		if (curves.Count > 0 && height >= 40)
		{
			var curve = curves[_curveIndex];
			var scale = _drag is { Scale.PixelsPerUnit: > 0 } drag ? drag.Scale : GraphScale.Fit(curve, origin.Y, end.Y);
			DrawValueLabels(draw, origin, end, scale);
			draw.PushClipRect(origin, end, true);
			DrawGraph(draw, curve, origin, end, scale);
			draw.PopClipRect();
		}
		else if (curves.Count == 0)
		{
			draw.AddText(origin + new Vector2(12), ImGui.GetColorU32(ImGuiCol.TextDisabled), "Add a curve to start placing keys.");
		}

		if (ImGui.IsItemHovered()) HandleZoomAndPan(left);
	}

	private static void DrawValueLabels(ImDrawListPtr draw, Vector2 origin, Vector2 end, GraphScale scale)
	{
		var divisions = Math.Clamp((int)((end.Y - origin.Y - 20) / 28), 1, 4);
		for (var i = 0; i <= divisions; i++)
		{
			var y = float.Lerp(origin.Y + 10, end.Y - 10, (float)i / divisions);
			draw.AddLine(new(origin.X, y), new(end.X, y), GridColor);
			var value = scale.Value(y);
			var label = MathF.Abs(value) < 0.001f / scale.PixelsPerUnit ? "0" : value.ToString("G4");
			draw.AddText(new(end.X + 5, y - ImGui.GetTextLineHeight() / 2), ImGui.GetColorU32(ImGuiCol.TextDisabled), label);
		}
	}

	private void DrawGraph(ImDrawListPtr draw, AnimationCurve curve, Vector2 origin, Vector2 end, GraphScale scale)
	{
		var mouse = ImGui.GetMousePos();
		var hovered = ImGui.IsItemHovered();
		var selected = Selection.Curve == curve ? Selection.Key : -1;
		var hit = -1;
		var handle = 0;
		var closest = DiamondHitRadius;
		var count = curve.Times.Length;

		var zero = scale.Y(0);
		draw.AddLine(new(origin.X, zero), new(end.X, zero), ClipEndColor);
		if (count > 0)
		{
			var first = Point(0);
			draw.AddLine(new(X(0), first.Y), first, CurveColor, 2);
			for (var i = 1; i < count; i++)
			{
				var a = Point(i - 1);
				var b = Point(i);
				if (b.X < origin.X || a.X > end.X) continue;
				switch (curve.Interpolation)
				{
					case CurveInterpolation.Constant:
						var corner = new Vector2(b.X, a.Y);
						draw.AddLine(a, corner, CurveColor, 2);
						draw.AddLine(corner, b, CurveColor, 2);
						break;
					case CurveInterpolation.CubicHermite:
						draw.AddBezierCubic(a, Control(i - 1, 1), Control(i, -1), b, CurveColor, 2);
						break;
					default:
						draw.AddLine(a, b, CurveColor, 2);
						break;
				}
			}

			var last = Point(count - 1);
			draw.AddLine(last, new(X(_session.DurationSeconds), last.Y), CurveColor, 2);
		}

		if (selected >= 0 && curve.Interpolation == CurveInterpolation.CubicHermite)
		{
			if (selected > 0) DrawHandle(-1);
			if (selected + 1 < count) DrawHandle(1);
		}

		for (var i = 0; i < count; i++)
		{
			var point = Point(i);
			if (point.X < origin.X - 6 || point.X > end.X + 6) continue;
			var distance = Vector2.Distance(point, mouse);
			if (distance <= closest)
			{
				closest = distance;
				hit = i;
				handle = 0;
			}

			DrawDiamond(draw, point, i == selected ? SelectedKeyColor : KeyColor);
		}

		if (hovered && _drag is null)
		{
			if (hit >= 0)
			{
				ImGui.SetTooltip(handle == 0
					? $"{TimeLabel(curve.Times[hit])}   Value {curve.Values[hit]:G5}"
					: handle < 0 ? "Drag incoming tangent" : "Drag outgoing tangent");
				if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
				{
					Selection.Select(curve, hit);
					_drag = new AnnotationDrag(mouse, curve.Times[hit], curve.Values[hit], scale, handle);
				}
			}
			else if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
			{
				Selection.AddKey(curve, PointerTime(mouse.X), scale.Value(mouse.Y));
			}
			else if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
			{
				Selection.Select(curve);
			}
		}

		if (ImGui.IsItemActive())
		{
			if (_drag is null) _session.SetPlayhead(_view.XToNearestFrame(mouse.X));
			else if (selected >= 0) UpdateDrag(mouse);
		}

		Vector2 Point(int index) => new(X(curve.Times[index]), scale.Y(curve.Values[index]));

		Vector2 Control(int index, int direction)
		{
			var dt = (curve.Times[index + direction] - curve.Times[index]) / 3;
			var slope = direction < 0 ? curve.InTangents![index] : curve.OutTangents![index];
			return new Vector2(X(curve.Times[index] + dt), scale.Y(curve.Values[index] + slope * dt));
		}

		void DrawHandle(int direction)
		{
			var point = Control(selected, direction);
			draw.AddLine(Point(selected), point, SelectedKeyColor);
			draw.AddCircleFilled(point, 4, SelectedKeyColor);
			var distance = Vector2.Distance(mouse, point);
			if (distance < closest)
			{
				closest = distance;
				hit = selected;
				handle = direction;
			}
		}
	}

	private void UpdateDrag(Vector2 mouse)
	{
		if (_drag is not { } drag || !_session.CanEditMetadata || !ImGui.IsMouseDragging(ImGuiMouseButton.Left, DragThresholdPixels)) return;
		_dragEdit ??= _session.BeginEdit("Drag Clip Annotation");
		var delta = mouse - drag.Start;
		if (drag.Handle != 0 && Selection.Curve is { } curve && Selection.Key >= 0)
		{
			var key = Selection.Key;
			var dt = (curve.Times[key + drag.Handle] - drag.Time) / 3;
			var slope = (drag.Scale.Value(mouse.Y) - drag.Value) / dt;
			if (!float.IsFinite(slope)) return;
			using var edit = _document!.BeginMetadataEdit("Edit Tangent");
			var tangents = drag.Handle < 0 ? curve.InTangents! : curve.OutTangents!;
			tangents[key] = slope;
			ImGui.SetTooltip($"Tangent {slope:G5}");
			return;
		}

		// Constrain to one axis with Shift. Ignore small cross-axis movements so a vertical
		// drag preserves subframe timing and retiming a step doesn't change its value.
		if (ImGui.GetIO().KeyShift)
		{
			if (MathF.Abs(delta.X) > MathF.Abs(delta.Y)) delta.Y = 0;
			else delta.X = 0;
		}
		var time = MathF.Abs(delta.X) < DragThresholdPixels ? drag.Time : PointerTime(X(drag.Time) + delta.X);
		if (Selection.Marker is not null)
		{
			Selection.MoveSelected(time);
			ImGui.SetTooltip(TimeLabel(time));
		}
		else if (Selection.Curve is { } selected && Selection.Key >= 0)
		{
			var value = MathF.Abs(delta.Y) < DragThresholdPixels ? drag.Value : drag.Value - delta.Y / drag.Scale.PixelsPerUnit;
			Selection.MoveSelected(time, value);
			ImGui.SetTooltip($"{TimeLabel(selected.Times[Selection.Key])}   Value {value:G5}");
		}
	}

	private void EndAnnotationDrag()
	{
		_drag = null;
		_dragEdit?.Dispose();
		_dragEdit = null;
	}

	private readonly record struct AnnotationDrag(Vector2 Start, float Time, float Value, GraphScale Scale, int Handle = 0);

	private readonly record struct GraphScale(float Minimum, float Bottom, float PixelsPerUnit)
	{
		public float Y(float value) => Bottom - (value - Minimum) * PixelsPerUnit;
		public float Value(float y) => Minimum + (Bottom - y) / PixelsPerUnit;

		public static GraphScale Fit(AnimationCurve curve, float top, float bottom)
		{
			var min = curve.Values.Length == 0 ? 0 : curve.Values.Min();
			var max = curve.Values.Length == 0 ? 1 : curve.Values.Max();
			// A Hermite segment's equivalent Bezier handles lie one third of the interval
			// from each endpoint. Include them so overshoot and tangent handles stay visible.
			if (curve.Interpolation == CurveInterpolation.CubicHermite)
			{
				for (var i = 1; i < curve.Times.Length; i++)
				{
					var dt = (curve.Times[i] - curve.Times[i - 1]) / 3;
					var a = curve.Values[i - 1] + curve.OutTangents![i - 1] * dt;
					var b = curve.Values[i] - curve.InTangents![i] * dt;
					min = Math.Min(min, Math.Min(a, b));
					max = Math.Max(max, Math.Max(a, b));
				}
			}

			if (min == max)
			{
				min -= 1;
				max += 1;
			}

			return new GraphScale(min, bottom - 10, (bottom - top - 20) / (max - min));
		}
	}
}
