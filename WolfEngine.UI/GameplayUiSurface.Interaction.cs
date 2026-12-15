using System.Numerics;
using Microsoft.AspNetCore.Components;
using WolfEngine.Profiling;

namespace WolfEngine.UI;

/// <summary>Whether any element on an event's path had a handler for it, and whether one prevented its default action.</summary>
internal readonly record struct UiDispatchResult(bool Handled, bool DefaultPrevented);

/// <summary>
/// The parts of a surface that change without a Razor render or a layout: keyboard focus, scrolling, text editing,
/// opacity transitions and world anchors. They only rebuild geometry.
/// </summary>
internal sealed partial class GameplayUiSurface
{
	/// <summary>The caret is shown for this long, then hidden for as long, counted from the last edit or move.</summary>
	private const double CaretBlinkSeconds = 0.53;

	private readonly List<UiNode> _dispatchPath = [];
	private readonly List<(ulong Handler, EventArgs Args)> _dispatchHandlers = [];
	private bool _paintDirty;
	private bool _caretVisible;

	internal UiFocusController Keyboard { get; }
	internal UiScrollController Scroll { get; } = new();
	internal UiTextInputController TextInputs { get; } = new();
	internal UiOpacityAnimator Opacity { get; } = new();
	internal UiWorldAnchors Anchors { get; } = new();

	/// <summary>Real time in seconds: transitions and the caret keep running while the game is paused.</summary>
	internal double Now => _host.Now;

	public bool HasKeyboardFocus => Keyboard.Focused is not null;

	public bool FocusElement(string elementId)
	{
		ArgumentNullException.ThrowIfNull(elementId);
		_host.Dispatcher.Bind();

		if (_disposed || FindById(_root, elementId) is not { } node || UiFocusController.IsFocusable(node, tabOrder: false) == false)
		{
			return false;
		}

		Keyboard.SetFocus(node.Identity, UiFocusReason.Program);
		return true;
	}

	public void ClearFocus()
	{
		_host.Dispatcher.Bind();

		if (_disposed)
		{
			return;
		}

		Keyboard.SetFocus(null, UiFocusReason.Program);
	}

	public void SetWorldAnchor(string key, Vector3 worldPosition, UiWorldAnchorOptions options = default)
	{
		ArgumentNullException.ThrowIfNull(key);
		_host.Dispatcher.Bind();
		Anchors.Set(key, worldPosition, options);
		_paintDirty = true;
	}

	public bool RemoveWorldAnchor(string key)
	{
		ArgumentNullException.ThrowIfNull(key);
		_host.Dispatcher.Bind();
		var removed = Anchors.Remove(key);
		_paintDirty |= removed;
		return removed;
	}

	internal bool UsesWorldAnchors => Options.Kind == UiSurfaceKind.Screen &&
		(Anchors.Count > 0 || Anchors.HasAnchoredElements);

	/// <summary>Repaints when something animates: a transition, the caret blinking, or an anchor or scroll change.</summary>
	internal void Tick()
	{
		if (_disposed || _root is null)
		{
			return;
		}

		if (_paintDirty || Opacity.Animating || CaretPhase() != _caretVisible)
		{
			RepaintDynamic();
		}
	}

	/// <summary>Rebuilds geometry from the current tree, without a Razor render, styles or layout.</summary>
	internal void RepaintDynamic()
	{
		lock (_rebuildSync)
		{
			if (_disposed || _root is null)
			{
				return;
			}

			using (FrameProfiler.Instance.Measure(_profilerName))
			{
				var timer = System.Diagnostics.Stopwatch.StartNew();
				var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
				ResolveOutput(out var scale, out var outputWidth, out var outputHeight, out _, out _);
				BuildGeometry(outputWidth, outputHeight, scale);
				timer.Stop();
				_revision++;
				Performance = new UiPerformanceSnapshot(
					_revision,
					_root.CountNodes(),
					Frame.VertexCount,
					Frame.IndexCount,
					Frame.CommandCount,
					timer.Elapsed.TotalMilliseconds,
					GC.GetAllocatedBytesForCurrentThread() - allocatedBefore,
					LayoutRan: false);
			}

			_host.Publish();
		}
	}

	/// <summary>After a text edit: rebuilds the tree so the field's text child shows the new value.</summary>
	internal void RebuildText()
	{
		lock (_rebuildSync)
		{
			if (_disposed == false)
			{
				RebuildCore(false);
			}
		}
	}

	internal void RequestRepaint()
	{
		RepaintDynamic();
	}

	internal void ScrollIntoView(long identity)
	{
		if (_root is null)
		{
			return;
		}

		_dispatchPath.Clear();
		if (UiFocusController.FindPath(_root, identity, _dispatchPath) && Scroll.ScrollIntoView(_dispatchPath))
		{
			RepaintDynamic();
		}
	}

	/// <summary>
	/// Invokes the handlers for <paramref name="name"/> from the element up through its ancestors (or on the element
	/// alone without <paramref name="bubble"/>), honouring Razor's <c>:stopPropagation</c> and <c>:preventDefault</c>.
	/// </summary>
	internal UiDispatchResult Dispatch(long identity, string name, Func<UiNode, EventArgs> createArgs, bool bubble)
	{
		if (_disposed || _root is null)
		{
			return default;
		}

		_dispatchPath.Clear();
		if (UiFocusController.FindPath(_root, identity, _dispatchPath) == false)
		{
			return default;
		}

		_dispatchHandlers.Clear();
		var handled = false;
		var prevented = false;
		var preventAttribute = "__internal_preventDefault_" + name;
		var stopAttribute = "__internal_stopPropagation_" + name;

		for (var i = _dispatchPath.Count - 1; i >= 0; i--)
		{
			var node = _dispatchPath[i];
			if (node.Disabled)
			{
				break;
			}

			if (node.Events.TryGetValue(name, out var handler))
			{
				_dispatchHandlers.Add((handler, createArgs(node)));
				handled = true;
			}

			if (node.Attributes.TryGetValue(preventAttribute, out var prevent) && prevent is true)
			{
				prevented = true;
			}

			var stop = node.Attributes.TryGetValue(stopAttribute, out var stopValue) && stopValue is true;
			if (bubble == false || stop)
			{
				break;
			}
		}

		// Handlers can render and rebuild the tree, so the path is read completely before any of them runs.
		var handlers = _dispatchHandlers.ToArray();
		foreach (var (handler, args) in handlers)
		{
			_renderer.DispatchEvent(handler, args);
		}

		FlushComponentRender();
		return new UiDispatchResult(handled, prevented);
	}

	/// <summary>Builds and publishes geometry for the current tree, after updating everything that only moves paint.</summary>
	private void BuildGeometry(int outputWidth, int outputHeight, float scale)
	{
		UpdatePaintState();

		using (FrameProfiler.Instance.Measure("Gameplay UI.Build Geometry"))
		{
			var nextFrame = _frames.Build(_root!, outputWidth, outputHeight, scale);
			// Publish/retain and replacement/release share a lock: pooled geometry
			// must not be returned while another surface publishes this one.
			lock (_host.FrameSync)
			{
				var previousFrame = Frame;
				Frame = nextFrame;
				FrameRevision++;
				previousFrame.Release();
			}
		}
	}

	/// <summary>
	/// Sets every node's translation, visibility and drawn opacity, clamps scroll offsets to the laid-out content,
	/// and keeps each text field's caret in view.
	/// </summary>
	private void UpdatePaintState()
	{
		using (FrameProfiler.Instance.Measure("Gameplay UI.Paint State"))
		{
			Opacity.BeginPass();
			Scroll.BeginPass();
			Anchors.HasAnchoredElements = false;

			UpdatePaintState(_root!, Vector2.Zero, Matrix3x2.Identity, false, _host.WorldView);

			Opacity.EndPass();
			Scroll.EndPass();
			_paintDirty = false;

			_caretVisible = CaretPhase();
			if (Keyboard.Focused is { } focused && UiPointerController.Find(_root, focused)?.TextEdit is { } edit)
			{
				edit.CaretVisible = _caretVisible;
			}
		}
	}

	private void UpdatePaintState(
		UiNode node,
		Vector2 translation,
		Matrix3x2 parentTransform,
		bool hidden,
		Mathematics.ViewProjection? view)
	{
		if (node.Style.Display == false)
		{
			return;
		}

		if (Options.Kind == UiSurfaceKind.Screen &&
		    Anchors.TryResolve(node, view, LogicalWidth, LogicalHeight, out var point, out var visible))
		{
			translation += point;
			hidden |= visible == false;
		}

		node.Translation = translation;
		var transform = ResolveTransform(node) * parentTransform;
		node.PaintTransform = transform;
		node.HasPaintTransform = transform.IsIdentity == false;
		if (node.HasPaintTransform &&
		    Matrix3x2.Invert(transform, out var inverse))
		{
			node.PaintTransformInverse = inverse;
		}
		else
		{
			// A scale of zero collapses the element to nothing: it draws nothing and nothing can hit it.
			node.PaintTransformInverse = Matrix3x2.Identity;
			hidden |= node.HasPaintTransform;
		}

		node.PaintHidden = hidden;
		node.PaintOpacity = Opacity.Evaluate(node, Now);

		if (node.Name == "input" && node.TextEdit is not null)
		{
			TextInputs.UpdateScroll(node, _text);
		}
		else if (UiScrollController.IsScrollContainer(node))
		{
			Scroll.Update(node);
		}
		else
		{
			node.ScrollOffset = Vector2.Zero;
			node.ScrollMax = Vector2.Zero;
		}

		var childTranslation = translation - node.ScrollOffset;
		foreach (var child in node.Children)
		{
			UpdatePaintState(child, childTranslation, transform, hidden, view);
		}
	}

	/// <summary>The element's own <c>transform</c> about its <c>transform-origin</c>, in painted logical pixels.</summary>
	private Matrix3x2 ResolveTransform(UiNode node)
	{
		var style = node.Style;
		if (style.Transform.IsNone)
		{
			return Matrix3x2.Identity;
		}

		var size = new Vector2(node.Width, node.Height);
		var originX = UiCssValues.Resolve(
			style.TransformOrigin.X,
			LogicalWidth,
			LogicalHeight,
			style.FontSize,
			style.RootFontSize,
			size.X);
		var originY = UiCssValues.Resolve(
			style.TransformOrigin.Y,
			LogicalWidth,
			LogicalHeight,
			style.FontSize,
			style.RootFontSize,
			size.Y);
		var origin = new Vector2(node.PaintLeft + originX, node.PaintTop + originY);

		return style.Transform.Resolve(
			origin,
			size,
			LogicalWidth,
			LogicalHeight,
			style.FontSize,
			style.RootFontSize);
	}

	/// <summary>Whether the focused field's caret is in the visible half of its blink.</summary>
	private bool CaretPhase()
	{
		if (Keyboard.Focused is not { } focused ||
		    UiPointerController.Find(_root, focused)?.TextEdit is not { } edit)
		{
			return false;
		}

		var elapsed = Math.Max(0, Now - edit.LastActivity);
		return elapsed % (CaretBlinkSeconds * 2) < CaretBlinkSeconds;
	}

	private void ResolveOutput(out float scale, out int outputWidth, out int outputHeight, out int width, out int height)
	{
		var isScreen = Options.Kind == UiSurfaceKind.Screen;
		scale = isScreen ? _host.DisplayScale : 1.0f;
		outputWidth = isScreen ? Math.Max(1, _host.ViewportSize.X) : Math.Max(1, Options.Width);
		outputHeight = isScreen ? Math.Max(1, _host.ViewportSize.Y) : Math.Max(1, Options.Height);
		if (isScreen && Options.ReferenceWidth > 0 && float.IsFinite(Options.ReferenceWidth))
		{
			scale = outputWidth / Options.ReferenceWidth;
		}
		else if (isScreen && Options.ReferenceHeight > 0 && float.IsFinite(Options.ReferenceHeight))
		{
			scale = outputHeight / Options.ReferenceHeight;
		}

		width = Math.Max(1, (int)MathF.Round(outputWidth / scale));
		height = Math.Max(1, (int)MathF.Round(outputHeight / scale));
	}

	private static UiNode? FindById(UiNode? node, string id)
	{
		if (node is null)
		{
			return null;
		}

		if (node.IsText == false && string.Equals(node.Id, id, StringComparison.Ordinal))
		{
			return node;
		}

		foreach (var child in node.Children)
		{
			if (FindById(child, id) is { } found)
			{
				return found;
			}
		}

		return null;
	}
}
