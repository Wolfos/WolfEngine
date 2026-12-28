using System.Numerics;
using WolfEngine.Mathematics;

namespace WolfEngine.Rendering.UI;

internal static class SceneDebugViewIds
{
	public const string FinalColor = "final-color";
	public const string AmbientOcclusion = "ambient-occlusion";
	public const string ScreenSpaceShadows = "screen-space-shadows";
	public const string Reflections = "reflections";
	public const string TransparentReflections = "transparent-reflections";
	public const string TransparentReflectionNormal = "transparent-reflection-normal";
	public const string ColorPyramid = "color-pyramid";
	public const string RayTracingHitMask = "ray-tracing-hit-mask";
	public const string RayTracingHitDistance = "ray-tracing-hit-distance";
	public const string RayTracingAlbedo = "ray-tracing-albedo";
	public const string DdgiIrradiance = "ddgi-irradiance";
	public const string DdgiProbeBaseWeight = "ddgi-probe-base-weight";
	public const string DdgiWeightedVisibility = "ddgi-weighted-visibility";
	public const string DdgiDominantProbe = "ddgi-dominant-probe";
	public const string DdgiDominantProbeCoord = "ddgi-dominant-probe-coord";
	public const string DdgiProbeRelocation = "ddgi-probe-relocation";
	public const string DdgiProbeRelocationDecision = "ddgi-probe-relocation-decision";
	public const string DdgiVisibility = "ddgi-visibility";
	public const string DdgiFinalContribution = "ddgi-final-contribution";
	public const string DdgiFinalGatherRaw = "ddgi-final-gather-raw";
	public const string DdgiFinalGatherAccumulated = "ddgi-final-gather-accumulated";
	public const string DdgiFinalGatherDenoised = "ddgi-final-gather-denoised";
	public const string PathTracedReference = "path-traced-reference";
	public const string GBufferAlbedo = "gbuffer-albedo";
	public const string GBufferNormal = "gbuffer-normal";
	public const string GBufferMaterial = "gbuffer-material";
	public const string MotionVectors = "motion-vectors";
	public const string BloomPrefilter = "bloom-prefilter";
	public const string BloomContribution = "bloom-contribution";
}

internal enum SceneDebugViewKind
{
	Color,
	Depth,
	/// <summary>
	/// A colour target whose alpha channel holds data rather than coverage, such as the GBuffer material
	/// target's reactive mask. The viewport draws it opaque, since blending by that alpha would hide the image.
	/// </summary>
	ColorIgnoreAlpha
}

internal readonly struct SceneDebugViewOption
{
	public SceneDebugViewOption(string id, string label, SceneDebugViewKind kind)
	{
		Id = id ?? throw new ArgumentNullException(nameof(id));
		Label = label ?? throw new ArgumentNullException(nameof(label));
		Kind = kind;
	}

	public string Id { get; }
	public string Label { get; }
	public SceneDebugViewKind Kind { get; }
}

internal readonly struct SceneViewportUiState
{
	public static readonly SceneViewportUiState Hidden = new(
		visible: false,
		contentSizePixels: Int2.Zero,
		resolutionScale: 1.0f,
		requestedDebugViewId: SceneDebugViewIds.FinalColor,
		hovered: false,
		focused: false,
		pointerAvailable: false,
		pointerCaptured: false,
		rightMousePressStartedHere: false,
		imageMin: Vector2.Zero,
		imageMax: Vector2.Zero);

	public SceneViewportUiState(
		bool visible,
		Int2 contentSizePixels,
		float resolutionScale,
		string requestedDebugViewId,
		bool hovered,
		bool focused,
		bool pointerAvailable,
		bool pointerCaptured,
		bool rightMousePressStartedHere,
		Vector2 imageMin,
		Vector2 imageMax)
	{
		Visible = visible;
		ContentSizePixels = contentSizePixels;
		ResolutionScale = resolutionScale;
		RequestedDebugViewId = string.IsNullOrWhiteSpace(requestedDebugViewId)
			? SceneDebugViewIds.FinalColor
			: requestedDebugViewId;
		Hovered = hovered;
		Focused = focused;
		PointerAvailable = pointerAvailable;
		PointerCaptured = pointerCaptured;
		RightMousePressStartedHere = rightMousePressStartedHere;
		ImageMin = imageMin;
		ImageMax = imageMax;
	}

	public bool Visible { get; }
	public Int2 ContentSizePixels { get; }
	public float ResolutionScale { get; }
	public string RequestedDebugViewId { get; }
	public bool Hovered { get; }
	public bool Focused { get; }

	/// <summary>
	/// The mouse is over the viewport image and no other UI is claiming it: no overlay, popup, modal or
	/// window is on top, and no widget elsewhere is active. Viewport tools must gate the *start* of an
	/// interaction on this instead of hit-testing <see cref="ImageMin"/>/<see cref="ImageMax"/> themselves.
	/// </summary>
	public bool PointerAvailable { get; }

	/// <summary>
	/// A mouse press that started on the viewport image is still held, so the viewport owns the drag.
	/// Viewport tools gate *continuing* an interaction on this; it stays true when the cursor moves over
	/// an overlay or leaves the image, and it prevents any other widget from stealing the drag.
	/// </summary>
	public bool PointerCaptured { get; }

	public bool RightMousePressStartedHere { get; }
	public Vector2 ImageMin { get; }
	public Vector2 ImageMax { get; }
}

internal readonly struct SceneViewportRenderState
{
	public static readonly SceneViewportRenderState Empty = new(
		textureId: 0,
		renderSizePixels: Int2.Zero,
		projection: Matrix4x4.Identity,
		debugViews: Array.Empty<SceneDebugViewOption>(),
		activeDebugViewId: SceneDebugViewIds.FinalColor);

	public SceneViewportRenderState(
		nint textureId,
		Int2 renderSizePixels,
		Matrix4x4 projection,
		SceneDebugViewOption[] debugViews,
		string activeDebugViewId,
		ViewProjection viewProjection = default)
	{
		TextureId = textureId;
		RenderSizePixels = renderSizePixels;
		Projection = projection;
		ViewProjection = viewProjection;
		DebugViews = debugViews ?? Array.Empty<SceneDebugViewOption>();
		ActiveDebugViewId = string.IsNullOrWhiteSpace(activeDebugViewId)
			? SceneDebugViewIds.FinalColor
			: activeDebugViewId;
	}

	public nint TextureId { get; }
	public Int2 RenderSizePixels { get; }

	public Matrix4x4 Projection { get; }
	/// <summary>The unjittered camera projection for this rendered view and frame.</summary>
	public ViewProjection ViewProjection { get; }
	public SceneDebugViewOption[] DebugViews { get; }
	public string ActiveDebugViewId { get; }
}

/// <summary>
/// Carries viewport state between the game thread, which owns the panels, and the render thread, which owns
/// the images. State is held per <see cref="RenderViewId"/>: every viewport has its own size, hover, focus,
/// pointer capture and debug-view selection, and its own resolved output.
/// </summary>
/// <remarks>
/// The parameterless members address <see cref="RenderViewId.Primary"/>. They exist so the single-viewport
/// editor keeps working while viewports are made per-panel; new code should name its view.
/// </remarks>
internal sealed class EditorViewportStateBus
{
	private readonly object _sync = new();
	private readonly Dictionary<RenderViewId, ViewState> _views = new();
	private bool _gizmoDragging;
	private string? _debugViewOverrideId;

	public SceneViewportUiState GetUiState() => GetUiState(RenderViewId.Primary);

	public SceneViewportUiState GetUiState(RenderViewId view)
	{
		lock (_sync)
		{
			return _views.TryGetValue(view, out var state) ? state.Ui : SceneViewportUiState.Hidden;
		}
	}

	public void PublishUiState(SceneViewportUiState state) => PublishUiState(RenderViewId.Primary, state);

	public void PublishUiState(RenderViewId view, SceneViewportUiState state)
	{
		lock (_sync)
		{
			GetOrAdd(view).Ui = _debugViewOverrideId is null
				? state
				: WithDebugView(state, _debugViewOverrideId);
		}
	}

	/// <summary>Views that have published state, in creation order.</summary>
	public IReadOnlyList<RenderViewId> GetViews()
	{
		lock (_sync)
		{
			var views = new List<RenderViewId>(_views.Keys);
			views.Sort();
			return views;
		}
	}

	/// <summary>
	/// Drops a view's state when its panel closes, so a later view reusing the slot cannot inherit it.
	/// </summary>
	public void RemoveView(RenderViewId view)
	{
		lock (_sync)
		{
			_views.Remove(view);
		}
	}

	/// <summary>Overrides the UI-selected debug view for every view until released.</summary>
	public void OverrideDebugView(string? debugViewId)
	{
		lock (_sync)
		{
			_debugViewOverrideId = string.IsNullOrWhiteSpace(debugViewId) ? null : debugViewId;
			if (_debugViewOverrideId is null)
			{
				return;
			}

			foreach (var state in _views.Values)
			{
				state.Ui = WithDebugView(state.Ui, _debugViewOverrideId);
			}
		}
	}

	private static SceneViewportUiState WithDebugView(in SceneViewportUiState state, string debugViewId) => new(
		state.Visible,
		state.ContentSizePixels,
		state.ResolutionScale,
		debugViewId,
		state.Hovered,
		state.Focused,
		state.PointerAvailable,
		state.PointerCaptured,
		state.RightMousePressStartedHere,
		state.ImageMin,
		state.ImageMax);

	public SceneViewportRenderState GetRenderState() => GetRenderState(RenderViewId.Primary);

	public SceneViewportRenderState GetRenderState(RenderViewId view)
	{
		lock (_sync)
		{
			return _views.TryGetValue(view, out var state) ? state.Render : SceneViewportRenderState.Empty;
		}
	}

	public void PublishRenderState(SceneViewportRenderState state) =>
		PublishRenderState(RenderViewId.Primary, state);

	public void PublishRenderState(RenderViewId view, SceneViewportRenderState state)
	{
		lock (_sync)
		{
			GetOrAdd(view).Render = state;
		}
	}

	public bool IsGizmoDragging()
	{
		lock (_sync)
		{
			return _gizmoDragging;
		}
	}

	public void PublishGizmoDragging(bool dragging)
	{
		lock (_sync)
		{
			_gizmoDragging = dragging;
		}
	}

	private ViewState GetOrAdd(RenderViewId view)
	{
		if (view.IsValid == false)
		{
			throw new ArgumentException("Viewport state needs a valid view id.", nameof(view));
		}

		if (_views.TryGetValue(view, out var state) == false)
		{
			state = new ViewState();
			_views.Add(view, state);
		}

		return state;
	}

	private sealed class ViewState
	{
		public SceneViewportUiState Ui = SceneViewportUiState.Hidden;
		public SceneViewportRenderState Render = SceneViewportRenderState.Empty;
	}
}
