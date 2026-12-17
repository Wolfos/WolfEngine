using System.Numerics;
using ImGuiNET;
using WolfEngine.Gizmos;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor;

/// <summary>The editor's <see cref="IGizmoRenderer"/>: draws into the scene view over the current viewport camera.</summary>
internal interface IGizmoLineRenderer : IGizmoRenderer
{
	void BeginFrame();

	/// <summary>
	/// Draws a billboarded icon centred on a world position. The icon keeps a constant size on screen
	/// whatever its distance from the camera.
	/// </summary>
	void DrawIcon(Vector3 positionWorld, nint textureId, float sizePixels, ColorRGBA tint);
}

internal sealed class GizmoLineRenderer : IGizmoLineRenderer
{
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly EditorCameraContext _cameraContext;

	private ImDrawListPtr _drawList;
	private Matrix4x4 _viewProjection;
	private Vector2 _viewportMin;
	private Vector2 _viewportMax;
	private bool _canDraw;

	public GizmoLineRenderer(EditorViewportStateBus viewportStateBus, EditorCameraContext cameraContext)
	{
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		_cameraContext = cameraContext ?? throw new ArgumentNullException(nameof(cameraContext));
	}

	public void BeginFrame()
	{
		_canDraw = false;
		var viewportState = _viewportStateBus.GetUiState(RenderViewId.Primary);
		if (viewportState.Visible == false ||
		    viewportState.ContentSizePixels.X <= 0 ||
		    viewportState.ContentSizePixels.Y <= 0 ||
		    viewportState.ImageMax.X <= viewportState.ImageMin.X ||
		    viewportState.ImageMax.Y <= viewportState.ImageMin.Y ||
		    _cameraContext.TryGet(out var camera, out var cameraWorldTransform) == false ||
		    camera.ScreenResolution.X <= 0 ||
		    camera.ScreenResolution.Y <= 0 ||
		    Matrix4x4.Invert(cameraWorldTransform.LocalToWorld, out var view) == false)
		{
			return;
		}

		_drawList = ImGui.GetWindowDrawList();
		_viewProjection = view * UI.EditorViewportProjection.Resolve(_viewportStateBus.GetRenderState(RenderViewId.Primary), camera);
		_viewportMin = viewportState.ImageMin;
		_viewportMax = viewportState.ImageMax;
		_canDraw = true;
	}

	public void DrawLine(Vector3 startWorld, Vector3 endWorld, ColorRGBA color, float thickness = 2.0f)
	{
		if (_canDraw == false ||
		    TryProjectToScreen(startWorld, out var startScreen) == false ||
		    TryProjectToScreen(endWorld, out var endScreen) == false)
		{
			return;
		}

		// Clipped to the viewport image, as icons are, so a line leaving the view does not cross the toolbar.
		_drawList.PushClipRect(_viewportMin, _viewportMax, true);
		_drawList.AddLine(startScreen, endScreen, ImGui.ColorConvertFloat4ToU32(color), thickness);
		_drawList.PopClipRect();
	}

	public void DrawIcon(Vector3 positionWorld, nint textureId, float sizePixels, ColorRGBA tint)
	{
		if (_canDraw == false ||
		    textureId == 0 ||
		    TryProjectToScreen(positionWorld, out var centerScreen) == false)
		{
			return;
		}

		var halfSize = new Vector2(sizePixels * 0.5f);

		// Clipped to the viewport image so an icon near the edge does not spill over the toolbar.
		_drawList.PushClipRect(_viewportMin, _viewportMax, true);
		_drawList.AddImage(
			textureId,
			centerScreen - halfSize,
			centerScreen + halfSize,
			Vector2.Zero,
			Vector2.One,
			ImGui.ColorConvertFloat4ToU32(tint));
		_drawList.PopClipRect();
	}

	private bool TryProjectToScreen(Vector3 worldPoint, out Vector2 screenPoint)
	{
		screenPoint = Vector2.Zero;
		var clip = Vector4.Transform(new Vector4(worldPoint, 1.0f), _viewProjection);
		if (clip.W <= 1e-6f)
		{
			return false;
		}

		var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
		if (ndc.Z < 0.0f || ndc.Z > 1.0f)
		{
			return false;
		}

		var width = _viewportMax.X - _viewportMin.X;
		var height = _viewportMax.Y - _viewportMin.Y;
		if (width <= 1e-5f || height <= 1e-5f)
		{
			return false;
		}

		var x = _viewportMin.X + (ndc.X * 0.5f + 0.5f) * width;
		var y = _viewportMin.Y + (1.0f - (ndc.Y * 0.5f + 0.5f)) * height;
		screenPoint = new Vector2(x, y);
		return float.IsFinite(x) && float.IsFinite(y);
	}
}
