using System.Numerics;
using Microsoft.AspNetCore.Components.Web;
using WolfEngine.Input;

namespace WolfEngine.UI;

internal sealed class UiPointerController(GameplayUiSurface surface)
{
	/// <summary>How far, in logical pixels, a press on scrollable content moves before it becomes a drag.</summary>
	private const float DragThreshold = 6.0f;

	private readonly List<long> _hover = [];
	private readonly List<long> _hit = [];
	private readonly HashSet<long> _active = [];
	private readonly List<long> _statePath = [];
	private readonly long?[] _captures = new long?[5];
	private PointerInputEvent? _lastInput;
	private long _hitRevision = -1;
	private PointerInputContext _hitContext;
	private Vector2 _hitPosition;
	private Vector2 _position;
	private PointerInputContext _context;
	private bool _enabled;

	private long? _dragContainer;
	private Vector2 _dragStart;
	private Vector2 _dragStartOffset;
	private bool _dragging;
	private bool _dragThumb;
	private bool _dragThumbVertical;
	private float _dragThumbRatio;
	private long? _selecting;

	public void BeginFrame(PointerInputContext context)
	{
		var contextChanged = _context != context;
		_context = context;
		_enabled = context.Enabled && context.Focused && context.Size.X > 0 && context.Size.Y > 0;
		if (_enabled == false)
		{
			Cancel();
		}

		ValidateCaptures();
		if (_enabled && _lastInput is { } last && (contextChanged || _hitRevision != surface.Performance.Revision))
		{
			UpdateHover(last);
		}
	}

	public void ApplyState(UiNode node)
	{
		_active.Clear();
		foreach (var capture in _captures)
		{
			if (capture is { } id && FindPath(node, id, _statePath))
			{
				foreach (var ancestor in _statePath)
				{
					_active.Add(ancestor);
				}
			}
		}

		ApplyStateRecursive(node, surface.Keyboard.Focused);
	}

	private void ApplyStateRecursive(UiNode node, long? focused)
	{
		node.Hovered = node.IsText == false && _hover.Contains(node.Identity);
		node.Active = node.IsText == false && _active.Contains(node.Identity);
		node.Focused = node.IsText == false && focused == node.Identity;
		foreach (var child in node.Children)
		{
			ApplyStateRecursive(child, focused);
		}
	}

	public void Cancel()
	{
		var changed = _hover.Count > 0 || _captures.Any(c => c.HasValue);
		_hover.Clear();
		Array.Clear(_captures);
		EndDrag();
		_selecting = null;
		if (changed)
		{
			surface.RefreshInteraction();
		}
	}

	private void ValidateCaptures()
	{
		var changed = false;
		for (var i = 0; i < _captures.Length; i++)
		{
			if (_captures[i] is not { } id)
			{
				continue;
			}

			var invalid = FindPath(surface.Root, id, _statePath) == false;
			foreach (var ancestor in _statePath)
			{
				if (Find(surface.Root, ancestor) is not { } node || node.Disabled || node.Style.Display == false)
				{
					invalid = true;
					break;
				}
			}

			if (invalid)
			{
				_captures[i] = null;
				changed = true;
			}
		}

		if (changed)
		{
			surface.RefreshInteraction();
		}
	}

	public bool Route(PointerInputEvent input)
	{
		if (_enabled == false)
		{
			return false;
		}

		_lastInput = input;
		UpdateHover(input);

		if (input.Binding == InputActionBinding.MouseScroll)
		{
			return Wheel(input);
		}

		var target = DeepestHovered(IsPointerTarget);
		var button = PointerInputQueue.Button(input.Binding);
		if (button >= 0)
		{
			return input.Pressed
				? Press(button, target, input)
				: Release(button, target, input);
		}

		if (input.Binding == InputActionBinding.MousePosition)
		{
			if (Drag(input))
			{
				return true;
			}

			var capture = _captures.FirstOrDefault(c => c.HasValue);
			if (capture.HasValue || _hover.Count > 0)
			{
				Dispatch(capture ?? _hover[^1], "onmousemove", input, true);
			}
		}

		return target.HasValue || _captures.Any(c => c.HasValue);
	}

	private bool Press(int button, long? target, PointerInputEvent input)
	{
		var consumed = false;

		if (button == 0)
		{
			consumed = PressPrimary(input);

			// Focus events can render: find the press target again in the tree as it is now.
			target = DeepestHovered(IsPointerTarget);
		}

		if (target is not { } pressed)
		{
			return consumed;
		}

		if (IsDisabled(pressed))
		{
			return true;
		}

		if (_dragThumb)
		{
			return true;
		}

		_captures[button] = pressed;
		surface.RefreshInteraction();
		Dispatch(pressed, "onmousedown", input, true);
		ValidateCaptures();
		return true;
	}

	/// <summary>
	/// What a primary press does besides Razor's mouse events: moves keyboard focus, places a text field's caret,
	/// and starts a scroll drag. Returns whether the press landed on something that takes it.
	/// </summary>
	private bool PressPrimary(PointerInputEvent input)
	{
		EndDrag();
		_selecting = null;

		var focusTarget = DeepestHovered(UiFocusController.IsClickFocusable);
		surface.Keyboard.SetFocus(focusTarget, UiFocusReason.Pointer);

		var consumed = focusTarget.HasValue;
		var field = focusTarget is { } fieldId ? Find(surface.Root, fieldId) : null;
		if (field?.TextEdit is { } edit)
		{
			var index = UiTextEditing.IndexAt(edit, _position.X - UiTextInputController.TextOriginX(field));
			UiTextEditing.MoveTo(edit, index, input.ShiftKey);
			edit.LastActivity = surface.Now;
			_selecting = field.Identity;
			surface.RequestRepaint();
		}

		var containerId = DeepestHovered(node => UiScrollController.IsScrollContainer(node) &&
			(node.ScrollMax.X > 0 || node.ScrollMax.Y > 0));
		if (containerId is not { } id || Find(surface.Root, id) is not { } container)
		{
			return consumed;
		}

		_dragContainer = id;
		_dragStart = _position;
		_dragStartOffset = container.ScrollOffset;

		foreach (var vertical in new[] { true, false })
		{
			if (UiScrollController.TryGetScrollbar(container, vertical, out var scrollbar) && scrollbar.ThumbContains(_position))
			{
				_dragThumb = true;
				_dragThumbVertical = vertical;
				_dragThumbRatio = UiScrollController.ThumbRatio(container, scrollbar);
				return true;
			}
		}

		// Dragging in a text field selects text rather than scrolling its container.
		if (field?.TextEdit is not null)
		{
			_dragContainer = null;
		}

		return true;
	}

	private bool Release(int button, long? target, PointerInputEvent input)
	{
		var consumed = false;
		if (button == 0)
		{
			consumed = _dragContainer.HasValue || _selecting.HasValue;
			_selecting = null;
			EndDrag();
		}

		if (_captures[button] is not { } capture)
		{
			return consumed;
		}

		_captures[button] = null;
		if (IsDisabled(capture) == false)
		{
			Dispatch(capture, "onmouseup", input, true);
			if (button == 0 && target == capture && Find(surface.Root, capture) is not null && IsDisabled(capture) == false)
			{
				Dispatch(capture, "onclick", input, true);
			}
		}

		surface.RefreshInteraction();
		return true;
	}

	/// <summary>Extends a text selection or scrolls a dragged container while the primary button is held.</summary>
	private bool Drag(PointerInputEvent input)
	{
		if ((input.Buttons & 1) == 0)
		{
			return false;
		}

		if (_selecting is { } fieldId && _captures[0] == fieldId)
		{
			if (Find(surface.Root, fieldId) is { TextEdit: { } edit } field)
			{
				var index = UiTextEditing.IndexAt(edit, _position.X - UiTextInputController.TextOriginX(field));
				UiTextEditing.MoveTo(edit, index, extend: true);
				edit.LastActivity = surface.Now;
				surface.RequestRepaint();
			}

			return true;
		}

		if (_dragContainer is not { } id)
		{
			return false;
		}

		if (Find(surface.Root, id) is not { } container)
		{
			EndDrag();
			return false;
		}

		var delta = _position - _dragStart;
		Vector2 offset;

		if (_dragThumb)
		{
			offset = _dragThumbVertical
				? _dragStartOffset + new Vector2(0, delta.Y * _dragThumbRatio)
				: _dragStartOffset + new Vector2(delta.X * _dragThumbRatio, 0);
		}
		else
		{
			if (_dragging == false)
			{
				if (delta.Length() < DragThreshold)
				{
					return false;
				}

				// Once content is dragged, the press is a scroll and no longer a click.
				_dragging = true;
				if (_captures[0].HasValue)
				{
					_captures[0] = null;
					surface.RefreshInteraction();
				}
			}

			offset = _dragStartOffset - delta;
		}

		if (surface.Scroll.ScrollTo(container, offset))
		{
			surface.RequestRepaint();
		}

		return true;
	}

	private void EndDrag()
	{
		_dragContainer = null;
		_dragging = false;
		_dragThumb = false;
	}

	/// <summary>
	/// Fires <c>onwheel</c>, then scrolls the innermost container under the pointer that can still move that way.
	/// Any scroll container under the pointer keeps the wheel from gameplay, even at its end.
	/// </summary>
	private bool Wheel(PointerInputEvent input)
	{
		var wheel = input.Value;
		if (input.ShiftKey && wheel.X == 0)
		{
			wheel = new Vector2(wheel.Y, 0);
		}

		// DOM wheel deltas are in pixels, positive towards the end of the content.
		var pixels = new Vector2(wheel.X, -wheel.Y) * UiScrollController.WheelStep;
		var consumed = false;
		var prevented = false;

		if (_hover.Count > 0)
		{
			var result = surface.Dispatch(
				_hover[^1],
				"onwheel",
				_ => new WheelEventArgs
				{
					Type = "wheel",
					DeltaX = pixels.X,
					DeltaY = pixels.Y,
					DeltaMode = 0,
					ClientX = _position.X,
					ClientY = _position.Y,
					ShiftKey = input.ShiftKey,
					CtrlKey = input.CtrlKey,
					AltKey = input.AltKey,
					MetaKey = input.MetaKey
				},
				bubble: true);
			consumed = result.Handled;
			prevented = result.DefaultPrevented;
		}

		for (var i = _hover.Count - 1; i >= 0; i--)
		{
			if (Find(surface.Root, _hover[i]) is not { } node || UiScrollController.IsScrollContainer(node) == false)
			{
				continue;
			}

			consumed = true;
			if (prevented)
			{
				break;
			}

			if (surface.Scroll.ScrollTo(node, node.ScrollOffset + pixels))
			{
				surface.RequestRepaint();
				break;
			}
		}

		return consumed;
	}

	private static bool IsPointerTarget(UiNode node)
	{
		return node.Name == "button" ||
			node.Events.Count > 0 ||
			UiFocusController.IsClickFocusable(node);
	}

	/// <summary>The deepest hovered element that matches, or null.</summary>
	private long? DeepestHovered(Func<UiNode, bool> predicate)
	{
		for (var i = _hover.Count - 1; i >= 0; i--)
		{
			if (Find(surface.Root, _hover[i]) is { } node && predicate(node))
			{
				return node.Identity;
			}
		}

		return null;
	}

	private bool IsDisabled(long id)
	{
		var path = new List<long>();
		return FindPath(surface.Root, id, path) == false ||
			path.Any(item => Find(surface.Root, item)?.Disabled == true);
	}

	private void UpdateHover(PointerInputEvent input)
	{
		if (_hitRevision == surface.Performance.Revision && _hitContext == _context && _hitPosition == input.Position)
		{
			return;
		}

		_hitContext = _context;
		_hitPosition = input.Position;
		_position = (input.Position - _context.Origin) *
			new Vector2(surface.LogicalWidth / _context.Size.X, surface.LogicalHeight / _context.Size.Y);
		_hit.Clear();
		if (_context.Available &&
		    _position.X >= 0 &&
		    _position.Y >= 0 &&
		    _position.X < surface.LogicalWidth &&
		    _position.Y < surface.LogicalHeight)
		{
			Hit(surface.Root, _position, new Vector4(0, 0, surface.LogicalWidth, surface.LogicalHeight), _hit);
		}

		_hitRevision = surface.Performance.Revision;
		if (_hover.SequenceEqual(_hit))
		{
			return;
		}

		var old = _hover.ToArray();
		var next = _hit.ToArray();
		_hover.Clear();
		_hover.AddRange(next);
		foreach (var id in old.Reverse())
		{
			if (next.Contains(id) == false)
			{
				Dispatch(id, "onmouseleave", input, false);
			}
		}

		foreach (var id in next)
		{
			if (old.Contains(id) == false)
			{
				Dispatch(id, "onmouseenter", input, false);
			}
		}

		surface.RefreshInteraction();
		_hitRevision = surface.Performance.Revision;
	}

	private void Dispatch(long identity, string name, PointerInputEvent input, bool bubble)
	{
		var path = new List<long>();
		if (FindPath(surface.Root, identity, path) == false)
		{
			return;
		}

		for (var i = path.Count - 1; i >= 0; i--)
		{
			var node = Find(surface.Root, path[i]);
			if (node is null)
			{
				continue;
			}

			if (node.Disabled || IsDisabled(node.Identity))
			{
				return;
			}

			var stop = node.Attributes.TryGetValue("__internal_stopPropagation_" + name, out var value) && value is true;
			if (node.Events.TryGetValue(name, out var handler))
			{
				var local = node.HasPaintTransform
					? Vector2.Transform(_position, node.PaintTransformInverse)
					: _position;
				surface.DispatchMouse(handler, new MouseEventArgs
				{
					ClientX = _position.X,
					ClientY = _position.Y,
					OffsetX = local.X - node.PaintLeft,
					OffsetY = local.Y - node.PaintTop,
					Button = Math.Max(0, PointerInputQueue.Button(input.Binding)),
					Buttons = input.Buttons,
					Type = name[2..],
					Detail = name == "onclick" ? 1 : 0,
					ShiftKey = input.ShiftKey,
					CtrlKey = input.CtrlKey,
					AltKey = input.AltKey,
					MetaKey = input.MetaKey
				});
			}

			if (bubble == false || stop)
			{
				return;
			}
		}
	}

	internal static UiNode? Find(UiNode? node, long identity)
	{
		if (node is null)
		{
			return null;
		}

		if (node.Identity == identity)
		{
			return node;
		}

		foreach (var child in node.Children)
		{
			if (Find(child, identity) is { } found)
			{
				return found;
			}
		}

		return null;
	}

	private static bool FindPath(UiNode? node, long identity, List<long> path)
	{
		path.Clear();
		return AppendPath(node, identity, path);
	}

	private static bool AppendPath(UiNode? current, long identity, List<long> path)
	{
		if (current is null)
		{
			return false;
		}

		path.Add(current.Identity);
		if (current.Identity == identity)
		{
			return true;
		}

		foreach (var child in current.Children)
		{
			if (AppendPath(child, identity, path))
			{
				return true;
			}
		}

		path.RemoveAt(path.Count - 1);
		return false;
	}

	/// <summary>
	/// Hit-tests in reverse paint order against drawn boxes: layout positions moved by scrolling and anchors, inside
	/// every ancestor's clip, rounded clips included. A transformed element is tested in its own space, by taking
	/// <paramref name="position"/> through its inverse transform.
	/// </summary>
	internal static bool Hit(UiNode? node, Vector2 position, Vector4 clip, List<long> path)
	{
		if (node is null ||
		    node.Style.Display == false ||
		    node.PaintHidden ||
		    position.X < clip.X ||
		    position.Y < clip.Y ||
		    position.X >= clip.Z ||
		    position.Y >= clip.W)
		{
			return false;
		}

		var count = path.Count;
		path.Add(node.Identity);

		var left = node.PaintLeft;
		var top = node.PaintTop;
		var right = left + node.Width;
		var bottom = top + node.Height;
		var radius = UiFrameBuilder.ResolveRadius(node);
		var local = node.HasPaintTransform
			? Vector2.Transform(position, node.PaintTransformInverse)
			: position;
		var inside = local.X >= left &&
		             local.Y >= top &&
		             local.X < right &&
		             local.Y < bottom &&
		             (radius <= 0 || UiClipping.InsideRoundedRect(local, new Vector2(left, top), new Vector2(right, bottom), radius));
		var childClip = clip;
		var childrenReachable = true;

		if (node.Style.ClipOverflow &&
		    node.HasPaintTransform)
		{
			// The clip rectangle is on screen and this box need not be, so only its own shape clips its children.
			childrenReachable = inside;
		}
		else if (node.Style.ClipOverflow)
		{
			childClip = new Vector4(
				Math.Max(clip.X, left),
				Math.Max(clip.Y, top),
				Math.Min(clip.Z, right),
				Math.Min(clip.W, bottom));
			childrenReachable = inside;
		}

		if (childrenReachable)
		{
			for (var i = node.Children.Count - 1; i >= 0; i--)
			{
				if (Hit(node.Children[i], position, childClip, path))
				{
					return true;
				}
			}
		}

		if (node.IsText == false && node.Style.PointerEvents && inside)
		{
			return true;
		}

		path.RemoveRange(count, path.Count - count);
		return false;
	}
}
