using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.Mathematics;
using WolfEngine.Input;
using WolfEngine.Profiling;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.UI;

internal sealed partial class GameplayUiSurface : IGameplayUiSurface
{
	private readonly object _rebuildSync = new();
	private readonly GameplayUiHost _host;
	private readonly RazorTreeRenderer _renderer;
	private readonly int _rootComponentId;
	private readonly CssStyleSheet _styleSheet;
	private readonly IUiLayoutEngine _layout;
	private readonly UiFrameBuilder _frames;
	private readonly UiTextService _text;
	private readonly string _profilerName;
	private readonly Dictionary<string, object?> _parameters;
	private bool _disposed;
	private long _revision;
	private UiNode? _root;
	private int _layoutWidth;
	private int _layoutHeight;
	private float _layoutScale = 1.0f;
	private readonly List<ComputedStyle> _previousInteractionStyles = [];
	internal UiNode? Root => _root;
	internal float LogicalWidth => _layoutWidth;
	internal float LogicalHeight => _layoutHeight;
	internal UiPointerController Pointer { get; }

	public GameplayUiSurface(
		GameplayUiHost host,
		long id,
		Type componentType,
		UiSurfaceOptions options,
		string? css,
		IReadOnlyDictionary<string, object?> initialParameters,
		IServiceProvider services)
	{
		_host = host;
		Id = id;
		Options = options;
		_profilerName = $"Gameplay UI.Rebuild [{options.Name ?? id.ToString()}]";
		_parameters = new Dictionary<string, object?>(initialParameters);
		_renderer = new RazorTreeRenderer(services, host.Dispatcher, host.Images);
		Pointer = new UiPointerController(this);
		Keyboard = new UiFocusController(this);
		_rootComponentId = _renderer.AttachRoot(componentType);
		_styleSheet = CssStyleSheet.Parse(css ?? string.Empty);
		_text = new UiTextService(host.Fonts);
		_text.SetFonts(_styleSheet.FontSources);
		_layout = new YogaLayoutEngine(_text);
		_frames = new UiFrameBuilder(_text, host.Images);
		if (options.Kind == UiSurfaceKind.Texture)
		{
			Texture = Texture.CreateRenderTarget(
				options.Name ?? $"Gameplay UI Surface {id}",
				Math.Max(1, options.Width),
				Math.Max(1, options.Height),
				format: TextureFormat.Bgra8Unorm);
		}
		Rebuild();
	}

	public long Id { get; }
	public UiSurfaceOptions Options { get; }
	public Texture? Texture { get; }
	public UiPerformanceSnapshot Performance { get; private set; }
	internal UiFrameData Frame { get; private set; } = UiFrameData.Empty;
	internal long FrameRevision { get; private set; }

	public void SetParameters(IReadOnlyDictionary<string, object?> parameters)
	{
		_host.Dispatcher.Bind();
		ArgumentNullException.ThrowIfNull(parameters);
		lock (_rebuildSync)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			CopyParameters(parameters);
			RebuildCore();
		}
	}

	public void Invalidate()
	{
		_host.Dispatcher.Bind();
		lock (_rebuildSync)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			RebuildCore();
		}
	}

	internal void ResizeAndRebuild()
	{
		lock (_rebuildSync)
		{
			if (!_disposed && Options.Kind == UiSurfaceKind.Screen) RebuildCore();
		}
	}


	private void Rebuild()
	{
		lock (_rebuildSync) RebuildCore();
	}

	private void CopyParameters(IReadOnlyDictionary<string, object?> parameters)
	{
		_parameters.Clear();
		if (parameters is Dictionary<string, object?> dictionary)
		{
			foreach (var pair in dictionary) _parameters[pair.Key] = pair.Value;
			return;
		}

		foreach (var pair in parameters) _parameters[pair.Key] = pair.Value;
	}

	internal void DispatchMouse(ulong handler, MouseEventArgs args)
	{
		_renderer.DispatchEvent(handler, args);
		FlushComponentRender();
	}
	internal void FlushComponentRender()
	{
		if (!_disposed && _renderer.DisplayChanged) RebuildCore(false);
	}
	internal void RefreshInteraction()
	{
		if (!_disposed && _root is not null) RebuildCore(false, interactionOnly: true);
	}
	private void RebuildCore(bool renderComponent = true, bool interactionOnly = false)
	{
		using (FrameProfiler.Instance.Measure(_profilerName))
		{
			ResolveOutput(out var scale, out var outputWidth, out var outputHeight, out var width, out var height);
			var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
			var timer = Stopwatch.StartNew();
			using (FrameProfiler.Instance.Measure("Gameplay UI.Razor Render"))
			{
				if (renderComponent) _renderer.Render(_rootComponentId, _parameters);
			}

			UiNode updatedRoot;
			using (FrameProfiler.Instance.Measure("Gameplay UI.Build Tree"))
			{
				if (interactionOnly)
				{
					_previousInteractionStyles.Clear();
					CaptureStyles(_root!);
					updatedRoot = _root!;
				}
				else
				{
					updatedRoot = _renderer.BuildTree(_rootComponentId);
					TextInputs.Decorate(updatedRoot, _renderer, Keyboard.Focused);
					Keyboard.AfterTreeBuilt(updatedRoot);
				}

				Pointer.ApplyState(updatedRoot);
			}

			using (FrameProfiler.Instance.Measure("Gameplay UI.Apply CSS"))
			{
				_styleSheet.Apply(updatedRoot, width, height);
			}

			UiTreeChanges changes;
			using (FrameProfiler.Instance.Measure("Gameplay UI.Reconcile"))
			{
				var styleIndex = 0;
				changes = interactionOnly ? CompareStyles(updatedRoot, ref styleIndex) : _root is null
					? UiTreeChanges.Rebuild
					: UiTreeReconciler.Reconcile(_root, updatedRoot);
			}

			var topologyChanged = !changes.CanRetain;
			if (topologyChanged)
			{
				var previousRoot = _root;
				_root = updatedRoot;
				_renderer.RecycleTree(previousRoot);
			}
			else if (!interactionOnly)
			{
				_renderer.RecycleTree(updatedRoot);
			}

			var fontsChanged = _text.SetFonts(_styleSheet.FontSources);
			var fullLayoutRequired = topologyChanged || _layoutWidth != width || _layoutHeight != height ||
			                         _layoutScale.Equals(scale) == false || changes.LayoutChanged || fontsChanged;
			var layoutRan = fullLayoutRequired || changes.IntrinsicSizeChanged;
			if (layoutRan)
			{
				using (FrameProfiler.Instance.Measure("Gameplay UI.Yoga Layout"))
				{
					_layout.Layout(_root!, width, height, fullLayoutRequired);
				}
				_layoutWidth = width;
				_layoutHeight = height;
				_layoutScale = scale;
			}
			var geometryChanged = layoutRan || changes.VisualChanged || _paintDirty;
			if (geometryChanged)
			{
				BuildGeometry(outputWidth, outputHeight, scale);
			}
			timer.Stop();
			_revision++;
			using (FrameProfiler.Instance.Measure("Gameplay UI.Collect Metrics"))
			{
				Performance = new UiPerformanceSnapshot(
					_revision,
					_root!.CountNodes(),
					Frame.VertexCount,
					Frame.IndexCount,
					Frame.CommandCount,
					timer.Elapsed.TotalMilliseconds,
					GC.GetAllocatedBytesForCurrentThread() - allocatedBefore,
					LayoutRan: layoutRan);
			}
			if (geometryChanged) _host.Publish();
		}
	}

	private void CaptureStyles(UiNode node)
	{
		_previousInteractionStyles.Add(node.Style);
		foreach (var child in node.Children) CaptureStyles(child);
	}
	private UiTreeChanges CompareStyles(UiNode node, ref int index)
	{
		var previous = _previousInteractionStyles[index++];
		var layout = !UiTreeReconciler.LayoutStyleEquals(previous, node.Style);
		var paint = previous != node.Style;
		foreach (var child in node.Children)
		{
			var changes = CompareStyles(child, ref index); layout |= changes.LayoutChanged; paint |= changes.VisualChanged;
		}
		return new(true, layout, false, paint);
	}

	public void Dispose()
	{
		lock (_rebuildSync)
		{
			if (_disposed) return;
			_disposed = true;
			Pointer.Cancel();
			Keyboard.Reset();
#pragma warning disable BL0006
			_renderer.Dispose();
#pragma warning restore BL0006
			_layout.Dispose();
			_renderer.RecycleTree(_root);
			_root = null;
			_host.Remove(this);
			Frame.Release();
			Frame = UiFrameData.Empty;
		}
	}
}

internal sealed class GameplayUiHost : IGameplayUiHost, IGameplayUiFrameProvider, IPointerInputRouter, IDisposable
{
	private readonly IServiceProvider _services;
	private readonly object _sync = new();
	internal object FrameSync => _sync;
	private readonly List<GameplayUiSurface> _surfaces = [];
	private readonly ConcurrentQueue<GameplayUiRenderFrame> _pendingFrames = new();
	private long _nextSurfaceId;
	private Int2 _viewportSize = new(1280, 720);
	private float _displayScale = 1.0f;
	private Int2 _requestedViewportSize = new(1280, 720);
	private float _requestedScale = 1;
	private bool _resizePending;
	internal UiDispatcher Dispatcher { get; } = new();
	private GameplayUiSurface? _inputSurface;
	private PointerInputContext _inputContext;
	private readonly Stopwatch _clock = Stopwatch.StartNew();
	private readonly List<GameplayUiSurface> _tickSurfaces = [];
	private ViewProjection? _worldView;

	/// <summary>Real time in seconds for transitions, the caret blink and key repeat. Tests replace it.</summary>
	internal Func<double>? Clock { get; set; }
	internal double Now => Clock?.Invoke() ?? _clock.Elapsed.TotalSeconds;

	/// <summary>The camera world-anchored elements project through, or null when none is set.</summary>
	internal ViewProjection? WorldView => _worldView;

	private const float MinDisplayScale = 0.25f;
	private const float MaxDisplayScale = 8.0f;

	internal UiFontCatalog Fonts { get; }
	internal UiImageSources Images { get; }
	public GameplayUiHost(IServiceProvider services)
	{
		_services = services;
		Fonts = new UiFontCatalog(services.GetService<IFontContentProvider>());
		Images = new UiImageSources(services.GetService<ITextureSourceProvider>());
	}

	/// <summary>Screen render target size, in physical pixels.</summary>
	internal Int2 ViewportSize
	{
		get { lock (_sync) return _viewportSize; }
	}

	/// <summary>Physical pixels per logical pixel. Screen surfaces lay out in logical pixels and scale on output.</summary>
	internal float DisplayScale
	{
		get { lock (_sync) return _displayScale; }
	}

	public UiPerformanceSnapshot AggregatePerformance
	{
		get
		{
			lock (_sync)
			{
				return new UiPerformanceSnapshot(
					_surfaces.Count == 0 ? 0 : _surfaces.Max(x => x.Performance.Revision),
					_surfaces.Sum(x => x.Performance.NodeCount),
					_surfaces.Sum(x => x.Performance.VertexCount),
					_surfaces.Sum(x => x.Performance.IndexCount),
					_surfaces.Sum(x => x.Performance.DrawCalls),
					_surfaces.Sum(x => x.Performance.BuildMilliseconds),
					_surfaces.Sum(x => x.Performance.ManagedBytesAllocated),
					_surfaces.Any(x => x.Performance.LayoutRan));
			}
		}
	}

	public IGameplayUiSurface Create<TComponent>(UiSurfaceOptions options, string? cssResourceName = null,
		IReadOnlyDictionary<string, object?>? initialParameters = null) where TComponent : IComponent
	{
		ArgumentNullException.ThrowIfNull(options);
		Dispatcher.Bind();
		var css = LoadCss(typeof(TComponent).Assembly, cssResourceName);
		GameplayUiSurface surface;
		lock (_sync)
		{
			surface = new GameplayUiSurface(this, ++_nextSurfaceId, typeof(TComponent), options, css,
				initialParameters ?? new Dictionary<string, object?>(), _services);
			_surfaces.Add(surface);
		}
		Publish();
		return surface;
	}

	public void SetViewportSize(Int2 size, float displayScale = 1.0f)
	{
		lock (_sync)
		{
			if (size.X <= 0 || size.Y <= 0) return;

			var scale = float.IsFinite(displayScale)
				? Math.Clamp(displayScale, MinDisplayScale, MaxDisplayScale)
				: 1.0f;

			if (_requestedViewportSize.X == size.X && _requestedViewportSize.Y == size.Y && _requestedScale.Equals(scale)) return;
			_requestedViewportSize = size; _requestedScale = scale; _resizePending = true;
		}
	}

	/// <summary>Pump once on the gameplay thread, even when interaction is disabled.</summary>
	public void BeginFrame(PointerInputContext context)
	{
		Dispatcher.Pump();
		_inputContext = context;
		lock (_sync)
		{
			if (_resizePending)
			{
				_viewportSize = _requestedViewportSize; _displayScale = _requestedScale; _resizePending = false;
				foreach (var surface in _surfaces) if (surface.Options.Kind == UiSurfaceKind.Screen) surface.ResizeAndRebuild();
			}
			GameplayUiSurface? selected = null;
			foreach (var surface in _surfaces)
			{
				surface.FlushComponentRender();
				if (surface.Options.Kind == UiSurfaceKind.Screen && (selected is null || surface.Options.Layer >= selected.Options.Layer)) selected = surface;
			}
			if (!ReferenceEquals(_inputSurface, selected))
			{
				_inputSurface?.Pointer.Cancel();
				_inputSurface?.Keyboard.Reset();
				_inputSurface = selected;
			}
		}
		_inputSurface?.Pointer.BeginFrame(context);
		_inputSurface?.Keyboard.BeginFrame(context);
		TickSurfaces();
	}

	public bool Route(PointerInputEvent input)
	{
		if (input.IsKey || input.IsText)
		{
			return _inputSurface?.Keyboard.Route(input) ?? false;
		}

		return _inputSurface?.Pointer.Route(input) ?? false;
	}

	/// <summary>
	/// Sets the camera that elements with <c>data-world-anchor</c> project through, and repaints them at once. Call it
	/// every frame after the camera and the anchored objects moved, so anchors never lag a frame behind.
	/// </summary>
	public void SetWorldView(in ViewProjection view)
	{
		Dispatcher.Bind();
		_worldView = view.IsValid ? view : null;
		RepaintAnchoredSurfaces();
	}

	/// <summary>Removes the world camera: every anchored element is hidden until a view is set again.</summary>
	public void ClearWorldView()
	{
		Dispatcher.Bind();
		_worldView = null;
		RepaintAnchoredSurfaces();
	}

	private void RepaintAnchoredSurfaces()
	{
		GameplayUiSurface[] surfaces;
		lock (_sync)
		{
			surfaces = _surfaces.ToArray();
		}

		foreach (var surface in surfaces)
		{
			if (surface.UsesWorldAnchors)
			{
				surface.RepaintDynamic();
			}
		}
	}

	private void TickSurfaces()
	{
		_tickSurfaces.Clear();
		lock (_sync)
		{
			_tickSurfaces.AddRange(_surfaces);
		}

		foreach (var surface in _tickSurfaces)
		{
			surface.Tick();
		}

		_tickSurfaces.Clear();
	}
	public void EndFrame()
	{
		Dispatcher.Pump();
		lock (_sync) foreach (var surface in _surfaces) surface.FlushComponentRender();
		_inputSurface?.Pointer.BeginFrame(_inputContext);
	}

	public bool TryConsumeLatest(out GameplayUiRenderFrame frame)
	{
		frame = GameplayUiRenderFrame.Empty;
		while (_pendingFrames.TryDequeue(out var candidate))
		{
			if (!ReferenceEquals(frame, GameplayUiRenderFrame.Empty)) frame.Release();
			frame = candidate;
		}
		return !ReferenceEquals(frame, GameplayUiRenderFrame.Empty);
	}

	internal void Publish()
	{
		using (FrameProfiler.Instance.Measure("Gameplay UI.Publish Frame"))
		{
			GameplayUiRenderFrame frame;
			lock (_sync)
			{
				GameplayUiSurface? screen = null;
				var textureCount = 0;
				for (var i = 0; i < _surfaces.Count; i++)
				{
					var surface = _surfaces[i];
					if (surface.Options.Kind == UiSurfaceKind.Screen &&
					    (screen is null || surface.Options.Layer >= screen.Options.Layer)) screen = surface;
					else if (surface.Options.Kind == UiSurfaceKind.Texture && surface.Texture is not null) textureCount++;
				}

				var textureSurfaces = textureCount == 0
					? Array.Empty<GameplayUiTextureSurfaceFrame>()
					: new GameplayUiTextureSurfaceFrame[textureCount];
				var textureIndex = 0;
				for (var i = 0; i < _surfaces.Count; i++)
				{
					var surface = _surfaces[i];
					if (surface.Options.Kind != UiSurfaceKind.Texture || surface.Texture is null) continue;
					textureSurfaces[textureIndex++] = new GameplayUiTextureSurfaceFrame
					{
						SurfaceId = surface.Id,
						Target = surface.Texture,
						Frame = surface.Frame.Retain(),
						Revision = surface.FrameRevision,
						ClearColor = surface.Options.ClearColor
					};
				}

				frame = new GameplayUiRenderFrame
				{
					Screen = screen?.Frame.Retain() ?? UiFrameData.Empty,
					TextureSurfaces = textureSurfaces
				};
			}
			_pendingFrames.Enqueue(frame);
			while (_pendingFrames.Count > 2 && _pendingFrames.TryDequeue(out var dropped)) dropped.Release();
		}
	}

	internal void Remove(GameplayUiSurface surface)
	{
		lock (_sync) _surfaces.Remove(surface);
		Publish();
	}

	private static string? LoadCss(System.Reflection.Assembly assembly, string? resourceName)
	{
		if (string.IsNullOrWhiteSpace(resourceName)) return null;
		var resolved = assembly.GetManifestResourceNames().FirstOrDefault(x =>
			string.Equals(x, resourceName, StringComparison.Ordinal) || x.EndsWith(resourceName, StringComparison.Ordinal));
		if (resolved is null) throw new InvalidOperationException($"Embedded UI stylesheet '{resourceName}' was not found in '{assembly.GetName().Name}'.");
		using var stream = assembly.GetManifestResourceStream(resolved)!;
		using var reader = new StreamReader(stream);
		return reader.ReadToEnd();
	}

	/// <summary>Closes every surface still open. Call it once the gameplay thread no longer updates the UI.</summary>
	public void Dispose()
	{
		Dispatcher.TakeOver();

		GameplayUiSurface[] surfaces;
		lock (_sync) surfaces = _surfaces.ToArray();
		for (var i = 0; i < surfaces.Length; i++) surfaces[i].Dispose();
		Fonts.Dispose();
		while (_pendingFrames.TryDequeue(out var frame)) frame.Release();
	}
}
