using System.Numerics;

namespace WolfEngine.UI;

/// <summary>One axis of <c>overflow</c>: <c>visible</c>, <c>hidden</c> (or <c>clip</c>), or <c>auto</c>/<c>scroll</c>.</summary>
internal enum UiOverflow
{
	Visible,
	Hidden,
	Scroll
}

/// <summary><c>scrollbar-width</c>: how thick a scroll container's scrollbar is drawn, or <c>none</c> to hide it.</summary>
internal enum UiScrollbarWidth
{
	Auto,
	Thin,
	None
}

/// <summary>A scrollbar's track and thumb, in logical paint coordinates.</summary>
internal readonly record struct UiScrollbar(Vector2 TrackMin, Vector2 TrackMax, Vector2 ThumbMin, Vector2 ThumbMax, bool Vertical)
{
	public bool ThumbContains(Vector2 point)
	{
		return point.X >= ThumbMin.X &&
			point.Y >= ThumbMin.Y &&
			point.X < ThumbMax.X &&
			point.Y < ThumbMax.Y;
	}
}

/// <summary>
/// Scroll positions of <c>overflow: auto | scroll</c> containers, kept by element identity so they survive Razor
/// renders. Offsets only move what is drawn and hit: layout never sees them.
/// </summary>
internal sealed class UiScrollController
{
	/// <summary>Logical pixels scrolled per wheel notch.</summary>
	public const float WheelStep = 48.0f;

	private const float ScrollbarInset = 2.0f;
	private const float MinimumThumbLength = 20.0f;

	private readonly Dictionary<long, Vector2> _offsets = [];
	private readonly HashSet<long> _seen = [];
	private readonly List<long> _stale = [];

	public static bool IsScrollContainer(UiNode node)
	{
		return node.IsText == false &&
			(node.Style.ScrollX || node.Style.ScrollY);
	}

	public void BeginPass()
	{
		_seen.Clear();
	}

	/// <summary>Measures how far the container's content overflows and clamps its stored offset to it.</summary>
	public void Update(UiNode node)
	{
		var max = MeasureScrollMax(node);
		if (node.Style.ScrollX == false)
		{
			max.X = 0;
		}

		if (node.Style.ScrollY == false)
		{
			max.Y = 0;
		}

		_seen.Add(node.Identity);
		_offsets.TryGetValue(node.Identity, out var offset);
		offset = Vector2.Clamp(offset, Vector2.Zero, max);
		_offsets[node.Identity] = offset;
		node.ScrollMax = max;
		node.ScrollOffset = offset;
	}

	/// <summary>Forgets containers that were not updated since <see cref="BeginPass"/>.</summary>
	public void EndPass()
	{
		_stale.Clear();
		foreach (var identity in _offsets.Keys)
		{
			if (_seen.Contains(identity) == false)
			{
				_stale.Add(identity);
			}
		}

		foreach (var identity in _stale)
		{
			_offsets.Remove(identity);
		}
	}

	public Vector2 GetOffset(long identity)
	{
		return _offsets.TryGetValue(identity, out var offset) ? offset : Vector2.Zero;
	}

	/// <summary>Moves a container's content, clamped to what it can scroll. Returns whether it moved.</summary>
	public bool ScrollTo(UiNode node, Vector2 offset)
	{
		var clamped = Vector2.Clamp(offset, Vector2.Zero, node.ScrollMax);
		if (clamped == node.ScrollOffset)
		{
			return false;
		}

		_offsets[node.Identity] = clamped;
		node.ScrollOffset = clamped;
		return true;
	}

	/// <summary>
	/// Scrolls each container on <paramref name="path"/>, innermost first, just far enough to show the last node of
	/// the path. Returns whether anything moved.
	/// </summary>
	public bool ScrollIntoView(List<UiNode> path)
	{
		if (path.Count < 2)
		{
			return false;
		}

		var target = path[^1];
		var min = new Vector2(target.Left, target.Top);
		var max = min + new Vector2(target.Width, target.Height);
		var moved = false;

		for (var i = path.Count - 2; i >= 0; i--)
		{
			var container = path[i];
			if (IsScrollContainer(container) == false)
			{
				continue;
			}

			// The visible window in the container's layout space, and the target's rectangle in that space: already
			// moved by the containers inside this one.
			var padding = container.ResolvedPadding;
			var windowMin = new Vector2(container.Left + padding.Left, container.Top + padding.Top);
			var windowMax = new Vector2(
				container.Left + container.Width - padding.Right,
				container.Top + container.Height - padding.Bottom);
			var offset = container.ScrollOffset;

			if (container.Style.ScrollY)
			{
				offset.Y = Reveal(offset.Y, windowMin.Y, windowMax.Y, min.Y, max.Y);
			}

			if (container.Style.ScrollX)
			{
				offset.X = Reveal(offset.X, windowMin.X, windowMax.X, min.X, max.X);
			}

			moved |= ScrollTo(container, offset);
			min -= container.ScrollOffset;
			max -= container.ScrollOffset;
		}

		return moved;
	}

	/// <summary>The smallest change to <paramref name="offset"/> that shows <paramref name="min"/> to <paramref name="max"/>.</summary>
	private static float Reveal(float offset, float windowMin, float windowMax, float min, float max)
	{
		if (max > windowMax + offset)
		{
			offset = max - windowMax;
		}

		// When the target is larger than the window, its start wins.
		if (min < windowMin + offset)
		{
			offset = min - windowMin;
		}

		return offset;
	}

	/// <summary>
	/// The scrollbar drawn for one axis of a container, or false when that axis does not overflow or
	/// <c>scrollbar-width</c> is <c>none</c>.
	/// </summary>
	public static bool TryGetScrollbar(UiNode node, bool vertical, out UiScrollbar scrollbar)
	{
		scrollbar = default;
		var style = node.Style;
		var max = vertical ? node.ScrollMax.Y : node.ScrollMax.X;

		if (style.ScrollbarWidth == UiScrollbarWidth.None || max <= 0.5f)
		{
			return false;
		}

		var thickness = style.ScrollbarWidth == UiScrollbarWidth.Thin ? 5.0f : 8.0f;
		var left = node.PaintLeft;
		var top = node.PaintTop;
		var right = left + node.Width;
		var bottom = top + node.Height;
		var bothAxes = node.ScrollMax.X > 0.5f && node.ScrollMax.Y > 0.5f && style.ScrollX && style.ScrollY;
		var corner = bothAxes ? thickness + ScrollbarInset : 0.0f;

		Vector2 trackMin;
		Vector2 trackMax;
		float client;
		float offset;

		if (vertical)
		{
			trackMin = new Vector2(right - ScrollbarInset - thickness, top + ScrollbarInset);
			trackMax = new Vector2(right - ScrollbarInset, bottom - ScrollbarInset - corner);
			client = node.Height;
			offset = node.ScrollOffset.Y;
		}
		else
		{
			trackMin = new Vector2(left + ScrollbarInset, bottom - ScrollbarInset - thickness);
			trackMax = new Vector2(right - ScrollbarInset - corner, bottom - ScrollbarInset);
			client = node.Width;
			offset = node.ScrollOffset.X;
		}

		var trackLength = vertical ? trackMax.Y - trackMin.Y : trackMax.X - trackMin.X;
		if (trackLength <= MinimumThumbLength)
		{
			return false;
		}

		var thumbLength = MathF.Max(MinimumThumbLength, trackLength * client / (client + max));
		thumbLength = MathF.Min(thumbLength, trackLength);
		var thumbStart = (trackLength - thumbLength) * Math.Clamp(offset / max, 0, 1);

		var thumbMin = vertical
			? new Vector2(trackMin.X, trackMin.Y + thumbStart)
			: new Vector2(trackMin.X + thumbStart, trackMin.Y);
		var thumbMax = vertical
			? new Vector2(trackMax.X, thumbMin.Y + thumbLength)
			: new Vector2(thumbMin.X + thumbLength, trackMax.Y);

		scrollbar = new UiScrollbar(trackMin, trackMax, thumbMin, thumbMax, vertical);
		return true;
	}

	/// <summary>How many logical pixels of content one pixel of thumb travel scrolls.</summary>
	public static float ThumbRatio(UiNode node, UiScrollbar scrollbar)
	{
		var trackLength = scrollbar.Vertical
			? scrollbar.TrackMax.Y - scrollbar.TrackMin.Y
			: scrollbar.TrackMax.X - scrollbar.TrackMin.X;
		var thumbLength = scrollbar.Vertical
			? scrollbar.ThumbMax.Y - scrollbar.ThumbMin.Y
			: scrollbar.ThumbMax.X - scrollbar.ThumbMin.X;
		var max = scrollbar.Vertical ? node.ScrollMax.Y : node.ScrollMax.X;
		var travel = trackLength - thumbLength;

		return travel > 0 ? max / travel : 0.0f;
	}

	/// <summary>
	/// How far the container's children reach past its padding box, from their layout boxes. Only direct children
	/// count, and content that overflows to the left or top cannot be scrolled to, as in CSS.
	/// </summary>
	private static Vector2 MeasureScrollMax(UiNode node)
	{
		var padding = node.ResolvedPadding;
		var contentRight = node.Left + padding.Left;
		var contentBottom = node.Top + padding.Top;

		foreach (var child in node.Children)
		{
			if (child.Style.Display == false)
			{
				continue;
			}

			contentRight = MathF.Max(contentRight, child.Left + child.Width);
			contentBottom = MathF.Max(contentBottom, child.Top + child.Height);
		}

		var extentWidth = contentRight + padding.Right - node.Left;
		var extentHeight = contentBottom + padding.Bottom - node.Top;

		return new Vector2(
			MathF.Max(0, extentWidth - node.Width),
			MathF.Max(0, extentHeight - node.Height));
	}
}
