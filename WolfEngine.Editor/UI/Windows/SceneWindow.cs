using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

internal class SceneWindow: EditorWindow
{
    private static readonly SceneDebugViewOption[] FallbackDebugViews =
    [
        new SceneDebugViewOption(SceneDebugViewIds.FinalColor, "Final Color", SceneDebugViewKind.Color)
    ];

    private readonly EditorViewportStateBus _viewportStateBus;
    private readonly IWorldManager _worldManager;
    private readonly IEditorPlaySession _playSession;
    private readonly IGizmoLineRenderer _gizmoLineRenderer;
    private readonly EntityIconGizmoDrawer _entityIconGizmoDrawer;
    private readonly PhysicsColliderGizmoOverlay _colliderGizmoOverlay;
    private readonly EditorCameraContext _cameraContext;
    private readonly IIconManager _icons;
    private readonly TerrainToolSettingsOverlay _terrainToolSettingsOverlay;
    private readonly TerrainToolController _terrainToolController;
    private readonly TransformGizmoController _transformGizmoController;
    private readonly SceneSelectionController _sceneSelectionController;
    private readonly SelectionOutlineController _selectionOutlineController;
    private float _sceneViewportScale;
    private string _selectedDebugViewId = SceneDebugViewIds.FinalColor;
    private bool _rightMousePressStartedHere;
    private SceneToolMode _sceneToolMode = SceneToolMode.Transform;
    private TerrainTool _terrainTool = TerrainTool.RaiseLower;
    private TransformGizmoMode _gizmoMode = TransformGizmoMode.Translate;
    private TransformSpace _transformSpace = TransformSpace.Local;
    private TransformPivotMode _pivotMode = TransformPivotMode.Center;


    public SceneWindow(
        EditorViewportStateBus viewportStateBus,
        IWorldManager worldManager,
        IEditorPlaySession playSession,
        IGizmoLineRenderer gizmoLineRenderer,
        EntityIconGizmoDrawer entityIconGizmoDrawer,
        IIconManager icons,
        TerrainToolSettingsOverlay terrainToolSettingsOverlay,
        TerrainToolController terrainToolController,
        TransformGizmoController transformGizmoController,
        SceneSelectionController sceneSelectionController,
        SelectionOutlineController selectionOutlineController,
        PhysicsColliderGizmoOverlay colliderGizmoOverlay,
        EditorCameraContext cameraContext)
    {
        _viewportStateBus = viewportStateBus;
        _worldManager = worldManager;
        _playSession = playSession;
        _gizmoLineRenderer = gizmoLineRenderer;
        _entityIconGizmoDrawer = entityIconGizmoDrawer;
        _icons = icons;
        _terrainToolSettingsOverlay = terrainToolSettingsOverlay;
        _terrainToolController = terrainToolController;
        _transformGizmoController = transformGizmoController;
        _sceneSelectionController = sceneSelectionController;
        _selectionOutlineController = selectionOutlineController;
        _colliderGizmoOverlay = colliderGizmoOverlay;
        _cameraContext = cameraContext;

        _sceneViewportScale = Math.Clamp(EditorPreferences.GetSceneViewportResolutionScale(), 0.5f, 1.0f);
    }

    public override string Name => "Scene";

    public override void OnHidden()
    {
        _viewportStateBus.PublishUiState(RenderViewId.Primary, SceneViewportUiState.Hidden);
        _terrainToolController.ClearPreview();
        _gizmoLineRenderer.BeginFrame();
    }

    public override void Draw(EditorScene scene)
    {
        var world = scene.World;
        
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 3.0f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
        ImGui.SetNextWindowSize(new Vector2(800.0f, 520.0f), ImGuiCond.FirstUseEver);
        Begin();
        ImGui.PopStyleVar(2);

        ImGui.SetCursorPosX(3);
        if (TransformToolbar.DrawModeButtons(_icons, _gizmoMode, _sceneToolMode == SceneToolMode.Transform) is { } clickedMode)
        {
            SelectTransformMode(clickedMode);
        }
        ImGui.SameLine();
        if (DrawToolbarButton("Terrain", "terrain", _sceneToolMode == SceneToolMode.Terrain))
        {
            _sceneToolMode = SceneToolMode.Terrain;
        }

        ImGui.SameLine();
        TransformToolbar.DrawSpaceDropdown(ref _transformSpace);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(80.0f);
        var pivotLabel = _pivotMode == TransformPivotMode.Center ? "Center" : "Pivot";
        if (ImGui.BeginCombo("##Pivot", pivotLabel))
        {
            if (ImGui.Selectable("Center", _pivotMode == TransformPivotMode.Center))
            {
                _pivotMode = TransformPivotMode.Center;
            }

            if (ImGui.Selectable("Pivot", _pivotMode == TransformPivotMode.TransformPivot))
            {
                _pivotMode = TransformPivotMode.TransformPivot;
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        DrawGizmosMenu();

        ImGui.SameLine();
        var renderState = _viewportStateBus.GetRenderState(RenderViewId.Primary);
        var debugViews = renderState.DebugViews.Length > 0 ? renderState.DebugViews : FallbackDebugViews;
        ImGui.SetNextItemWidth(150.0f);
        if (ImGui.BeginCombo("##DebugView", GetDebugViewLabel(debugViews, renderState.ActiveDebugViewId)))
        {
            for (var i = 0; i < debugViews.Length; i++)
            {
                var debugView = debugViews[i];
                var selected = string.Equals(_selectedDebugViewId, debugView.Id, StringComparison.Ordinal);
                if (ImGui.Selectable(debugView.Label, selected))
                {
                    _selectedDebugViewId = debugView.Id;
                }

                if (selected)
                {
                    ImGui.SetItemDefaultFocus();
                }
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        const float resolutionSliderWidth = 100.0f;
        var resolutionSliderX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - resolutionSliderWidth - 3;
        if (resolutionSliderX > ImGui.GetCursorPosX())
        {
            ImGui.SetCursorPosX(resolutionSliderX);
        }

        var scale = _sceneViewportScale;
        ImGui.SetNextItemWidth(resolutionSliderWidth);
        if (ImGui.SliderFloat("##Resolution", ref scale, 0.5f, 1.0f, "%.2fx"))
        {
            var snapped = (float)Math.Round(scale / 0.05f) * 0.05f;
            _sceneViewportScale = Math.Clamp(snapped, 0.5f, 1.0f);
            EditorPreferences.SetSceneViewportResolutionScale(_sceneViewportScale);
        }

        var io = ImGui.GetIO();
        var hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var focused = ImGui.IsWindowFocused(ImGuiFocusedFlags.ChildWindows);
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            _rightMousePressStartedHere = hovered;
        }
        else if (ImGui.IsMouseDown(ImGuiMouseButton.Right) == false)
        {
            _rightMousePressStartedHere = false;
        }

        var primaryModifierDown = ImGui.IsKeyDown(ImGuiKey.LeftCtrl)
                                  || ImGui.IsKeyDown(ImGuiKey.RightCtrl)
                                  || ImGui.IsKeyDown(ImGuiKey.LeftSuper)
                                  || ImGui.IsKeyDown(ImGuiKey.RightSuper);

        if (_rightMousePressStartedHere == false)
        {
            ApplyShortcut(SceneShortcutResolver.Resolve(new SceneShortcutSnapshot(
                hovered || focused,
                primaryModifierDown,
                ImGui.IsKeyPressed(ImGuiKey.W),
                ImGui.IsKeyPressed(ImGuiKey.E),
                ImGui.IsKeyPressed(ImGuiKey.R),
                ImGui.IsKeyPressed(ImGuiKey.T),
                ImGui.IsKeyPressed(ImGuiKey._1),
                ImGui.IsKeyPressed(ImGuiKey._2),
                ImGui.IsKeyPressed(ImGuiKey._3),
                ImGui.IsKeyPressed(ImGuiKey._4),
                ImGui.IsKeyPressed(ImGuiKey._5),
                ImGui.IsKeyPressed(ImGuiKey._6),
                io.WantTextInput,
                _sceneToolMode)));
        }

        if (_sceneToolMode == SceneToolMode.Terrain)
        {
            ImGui.Separator();
            DrawTerrainToolbar();
        }

        var imageMin = ImGui.GetCursorScreenPos();
        var contentSize = ImGui.GetContentRegionAvail();
        var contentPixels = new Int2(
            Math.Max(0, (int)MathF.Round(contentSize.X * io.DisplayFramebufferScale.X)),
            Math.Max(0, (int)MathF.Round(contentSize.Y * io.DisplayFramebufferScale.Y)));
        var visible = ImGui.IsWindowCollapsed() == false && contentPixels.X > 0 && contentPixels.Y > 0;
        var imageMax = imageMin + contentSize;
        if (renderState.TextureId != 0 && contentSize.X > 0.0f && contentSize.Y > 0.0f)
        {
            ImGui.Image(UiTextureIds.SceneViewport, contentSize);
        }
        else
        {
            ImGui.Dummy(contentSize);
            var drawList = ImGui.GetWindowDrawList();
            drawList.AddText(
                imageMin + new Vector2(10.0f, 10.0f),
                ImGui.ColorConvertFloat4ToU32(new ColorRGBA(0.9f, 0.9f, 0.9f, 1.0f)),
                "Scene render target unavailable.");
        }

        var pointerAvailable = false;
        var pointerCaptured = false;
        if (contentSize.X > 0.0f && contentSize.Y > 0.0f)
        {
            ImGui.SetCursorScreenPos(imageMin);
            ImGui.InvisibleButton(
                "##SceneViewportInput",
                contentSize,
                ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
            pointerAvailable = ImGui.IsItemHovered();
            pointerCaptured = ImGui.IsItemActive();
        }

        if (_sceneToolMode == SceneToolMode.Terrain)
        {
            // The terrain tools prefer the selected terrain, so picking a tree must not move them to another one.
            if (EditorGui.TryGetSelectedFoliage(scene, out var foliageOnTerrain))
            {
                EditorGui.SelectEntity(foliageOnTerrain.Terrain, world, requestFocus: false);
            }

            TerrainLayerSet? layerSet = null;
            if (TerrainToolTarget.TryResolve(world, EditorGui.SelectedEntities, out var terrainEntity))
            {
                layerSet = world.GetComponent<TerrainComponent>(terrainEntity).ResolveLayerSet().Asset;
            }

			_terrainToolSettingsOverlay.Draw(scene, _terrainTool, _terrainToolController, layerSet, imageMin, imageMax);
        }

		if (_sceneToolMode != SceneToolMode.Terrain || _playSession.State != EditorPlayState.Edit)
		{
			_terrainToolController.FinishFoliageStroke();
		}

        _viewportStateBus.PublishUiState(RenderViewId.Primary, new SceneViewportUiState(
            visible,
            contentPixels,
            _sceneViewportScale,
            _selectedDebugViewId,
            hovered,
            focused,
            pointerAvailable,
            pointerCaptured,
            _rightMousePressStartedHere,
            imageMin,
            imageMax));

        _gizmoLineRenderer.BeginFrame();
        DrawDebugGizmos(world);

        // Follows the gizmo rule rather than the tool mode: the outline marks what
        // is selected, which stays meaningful in the terrain tool but must not
        // follow the selection into play mode.
        _selectionOutlineController.Sync(
            world,
            ShouldDrawGizmos(_playSession.State) ? EditorGui.SelectedEntities : Array.Empty<Entity>());

        if (ShouldDrawGizmos(_playSession.State))
        {
            _worldManager.OnDrawGizmos(WorldTag.Authoring);
            _entityIconGizmoDrawer.Draw(scene);

            switch (_sceneToolMode)
            {
                case SceneToolMode.Transform:
                    _terrainToolController.ClearPreview();
                    if (EditorGui.TryGetSelectedFoliage(scene, out var selectedFoliage))
                    {
                        _transformGizmoController.DrawAndHandleFoliage(
                            selectedFoliage,
                            _gizmoMode,
                            _transformSpace,
                            _pivotMode);
                    }
                    else
                    {
                        _transformGizmoController.DrawAndHandle(
                            scene,
                            world,
                            EditorGui.SelectedEntities,
                            _gizmoMode,
                            _transformSpace,
                            _pivotMode);
                    }

                    // After the gizmo, so a press it claimed for a drag does not also change the
                    // selection out from under that drag.
                    _sceneSelectionController.Update(scene, canSelectFoliage: _playSession.State == EditorPlayState.Edit);
                    break;
                case SceneToolMode.Terrain:
					if ((_terrainTool is TerrainTool.Foliage or TerrainTool.Pen) && _playSession.State != EditorPlayState.Edit)
					{
						_terrainToolController.ClearPreview();
					}
					else
					{
						_terrainToolController.DrawAndHandle(scene, _terrainTool);
						if (_terrainTool == TerrainTool.Pen && TerrainPen.TrySelectedSpline(world, out _))
						{
							_transformGizmoController.DrawAndHandle(scene, world, EditorGui.SelectedEntities,
								TransformGizmoMode.Translate, _transformSpace, _pivotMode);
						}
					}

					break;
                default:
                    _terrainToolController.ClearPreview();
                    break;
            }
        }

        _selectionOutlineController.SyncFoliage(
            ShouldDrawGizmos(_playSession.State) && EditorGui.TryGetSelectedFoliage(scene, out var outlinedFoliage)
                ? outlinedFoliage
                : null);

        ImGui.End();
    }

    private static void DrawGizmosMenu()
    {
        ImGui.SetNextItemWidth(80.0f);
        if (ImGui.BeginCombo("##Gizmos", "Gizmos") == false)
        {
            return;
        }

        var showEntityIcons = EditorPreferences.GetShowEntityIconGizmos();
        if (ImGui.Checkbox("Entity icons", ref showEntityIcons))
        {
            EditorPreferences.SetShowEntityIconGizmos(showEntityIcons);
        }

        var showAllColliders = EditorPreferences.GetShowAllColliderGizmos();
        if (ImGui.Checkbox("All physics colliders", ref showAllColliders))
        {
            EditorPreferences.SetShowAllColliderGizmos(showAllColliders);
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Every collider near the camera, not only the selection. Also shown in Play mode.");
        }

        var showGameplayGizmos = EditorPreferences.GetShowGameplayGizmos();
        if (ImGui.Checkbox("Gameplay", ref showGameplayGizmos))
        {
            EditorPreferences.SetShowGameplayGizmos(showGameplayGizmos);
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("What gameplay systems draw in OnDrawGizmos, in Play mode.");
        }

        ImGui.EndCombo();
    }

    /// <summary>
    /// Debug drawing that is not tied to the selection or the tools: the all-colliders overlay, in every mode, and
    /// gameplay systems' gizmos, in Play mode. Both are drawn against the world the scene view shows.
    /// </summary>
    private void DrawDebugGizmos(World world)
    {
        if (EditorPreferences.GetShowAllColliderGizmos() &&
            _cameraContext.TryGet(out _, out var cameraWorldTransform))
        {
            _colliderGizmoOverlay.Draw(world, cameraWorldTransform.LocalToWorld.Translation);
        }

        if (EditorPreferences.GetShowGameplayGizmos() &&
            ShouldDrawGameplayGizmos(_playSession.State))
        {
            _worldManager.OnDrawGizmos(WorldTag.Game, SystemExecutionGroup.Gameplay);
        }
    }

    internal static bool ShouldDrawGameplayGizmos(EditorPlayState playState)
    {
        return playState is EditorPlayState.Playing or EditorPlayState.Paused;
    }

    internal static bool ShouldDrawGizmos(EditorPlayState playState)
    {
        return playState is EditorPlayState.Edit or EditorPlayState.Paused;
    }

    private void ApplyShortcut(SceneShortcutCommand command)
    {
        switch (command)
        {
            case SceneShortcutCommand.SelectTranslate:
                SelectTransformMode(TransformGizmoMode.Translate);
                break;
            case SceneShortcutCommand.SelectRotate:
                SelectTransformMode(TransformGizmoMode.Rotate);
                break;
            case SceneShortcutCommand.SelectScale:
                SelectTransformMode(TransformGizmoMode.Scale);
                break;
            case SceneShortcutCommand.SelectTerrainMode:
                _sceneToolMode = SceneToolMode.Terrain;
                break;
            case SceneShortcutCommand.SelectRaiseLower:
                _terrainTool = TerrainTool.RaiseLower;
                break;
            case SceneShortcutCommand.SelectFlatten:
                _terrainTool = TerrainTool.Flatten;
                break;
            case SceneShortcutCommand.SelectSmooth:
                _terrainTool = TerrainTool.Smooth;
                break;
            case SceneShortcutCommand.SelectBrush:
                _terrainTool = TerrainTool.Brush;
                break;
            case SceneShortcutCommand.SelectEyedropper:
                _terrainTool = TerrainTool.Eyedropper;
                break;
            case SceneShortcutCommand.SelectPen:
                _terrainTool = TerrainTool.Pen;
                break;
        }
    }

    private void DrawTerrainToolbar()
    {
        ImGui.SetCursorPosX(3);
        DrawTerrainToolButton("RaiseLower", "raiselower", TerrainTool.RaiseLower);
        ImGui.SameLine();
        DrawTerrainToolButton("Flatten", "flatten", TerrainTool.Flatten);
        ImGui.SameLine();
        DrawTerrainToolButton("Smooth", "smooth", TerrainTool.Smooth);
        ImGui.SameLine();
        DrawTerrainToolButton("Brush", "brush", TerrainTool.Brush);
        ImGui.SameLine();
        DrawTerrainToolButton("Eyedropper", "eyedropper", TerrainTool.Eyedropper);
        ImGui.SameLine();
        DrawTerrainToolButton("Pen", "pen", TerrainTool.Pen);
		ImGui.SameLine();
		var foliageSelected = _terrainTool == TerrainTool.Foliage;
		if (foliageSelected)
		{
			var selectedColor = ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive];
			ImGui.PushStyleColor(ImGuiCol.Button, selectedColor);
			ImGui.PushStyleColor(ImGuiCol.ButtonHovered, selectedColor);
			ImGui.PushStyleColor(ImGuiCol.ButtonActive, selectedColor);
		}

		if (ImGui.Button("Foliage"))
		{
			_terrainTool = TerrainTool.Foliage;
		}

		if (foliageSelected)
		{
			ImGui.PopStyleColor(3);
		}

		ImGui.SameLine();
		DrawTerrainTextToolButton("Tiles", TerrainTool.Tiles);
    }

	private void DrawTerrainTextToolButton(string label, TerrainTool tool)
	{
		var selected = _terrainTool == tool;
		if (selected)
		{
			var selectedColor = ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive];
			ImGui.PushStyleColor(ImGuiCol.Button, selectedColor);
			ImGui.PushStyleColor(ImGuiCol.ButtonHovered, selectedColor);
			ImGui.PushStyleColor(ImGuiCol.ButtonActive, selectedColor);
		}

		if (ImGui.Button(label))
		{
			_terrainTool = tool;
		}

		if (selected)
		{
			ImGui.PopStyleColor(3);
		}
	}

	/// <summary>Switches the scene view to the terrain tools with one tool chosen, as the toolbar does.</summary>
	internal void SelectTerrainTool(TerrainTool tool)
	{
		_sceneToolMode = SceneToolMode.Terrain;
		_terrainTool = tool;
	}

    private bool DrawTerrainToolButton(string buttonId, string iconName, TerrainTool tool)
    {
        var clicked = DrawToolbarButton(buttonId, iconName, _terrainTool == tool);
        if (clicked)
        {
            _terrainTool = tool;
        }

        return clicked;
    }

    private bool DrawToolbarButton(string buttonId, string iconName, bool isSelected)
    {
        return TransformToolbar.DrawToolButton(_icons, buttonId, iconName, isSelected);
    }

    private void SelectTransformMode(TransformGizmoMode mode)
    {
        _sceneToolMode = SceneToolMode.Transform;
        _gizmoMode = mode;
    }

    private string GetDebugViewLabel(SceneDebugViewOption[] debugViews, string activeDebugViewId)
    {
        for (var i = 0; i < debugViews.Length; i++)
        {
            if (string.Equals(debugViews[i].Id, _selectedDebugViewId, StringComparison.Ordinal))
            {
                return debugViews[i].Label;
            }
        }

        for (var i = 0; i < debugViews.Length; i++)
        {
            if (string.Equals(debugViews[i].Id, activeDebugViewId, StringComparison.Ordinal))
            {
                return debugViews[i].Label;
            }
        }

        return "Final Color";
    }
}
