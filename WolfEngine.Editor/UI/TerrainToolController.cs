using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Physics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

/// <summary>The brush settings of one terrain tool.</summary>
internal sealed class TerrainToolSettings
{
	public float RadiusMeters = 12.0f;
	public float Strength = 0.35f;
	public float Falloff = 1.5f;
	public int LayerIndex;
}

/// <summary>Each terrain tool's own brush settings, so changing one tool's brush leaves the others as they were.</summary>
internal sealed class TerrainToolSettingsSet
{
	private readonly Dictionary<TerrainTool, TerrainToolSettings> _settings = new();

	public TerrainToolSettings Get(TerrainTool tool)
	{
		if (_settings.TryGetValue(tool, out var settings) == false)
		{
			settings = new TerrainToolSettings();
			_settings.Add(tool, settings);
		}

		return settings;
	}
}

internal sealed class TerrainToolController
{
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly EditorCameraContext _cameraContext;
	private readonly ITerrainAuthoringService _terrainAuthoringService;
	private readonly FoliageAuthoringService _foliageAuthoringService;
	private readonly RigidbodySystem _rigidbodySystem;
	private readonly TerrainBrushPreviewDecalController _terrainBrushPreviewDecalController;
	private readonly TerrainTileToolController _tileTool;
	private EditorScene? _previewScene;
	private Entity _previewTerrainEntity;
	private Vector2? _lastFoliageStamp;
	private bool _lastFoliageErase;

	public TerrainToolController(
		EditorViewportStateBus viewportStateBus,
		EditorCameraContext cameraContext,
		ITerrainAuthoringService terrainAuthoringService,
		FoliageAuthoringService foliageAuthoringService,
		RigidbodySystem rigidbodySystem,
		TerrainBrushPreviewDecalController terrainBrushPreviewDecalController,
		TerrainTileToolController tileTool,
		TerrainPen pen)
	{
		Pen = pen;
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		_cameraContext = cameraContext ?? throw new ArgumentNullException(nameof(cameraContext));
		_terrainAuthoringService = terrainAuthoringService ?? throw new ArgumentNullException(nameof(terrainAuthoringService));
		_foliageAuthoringService = foliageAuthoringService ?? throw new ArgumentNullException(nameof(foliageAuthoringService));
		_rigidbodySystem = rigidbodySystem ?? throw new ArgumentNullException(nameof(rigidbodySystem));
		_terrainBrushPreviewDecalController = terrainBrushPreviewDecalController ?? throw new ArgumentNullException(nameof(terrainBrushPreviewDecalController));
		_tileTool = tileTool ?? throw new ArgumentNullException(nameof(tileTool));
	}

	/// <summary>The brush settings per tool. Foliage has its own kind, <see cref="FoliageSettings"/>.</summary>
	public TerrainToolSettingsSet Settings { get; } = new();
	internal TerrainPen Pen { get; }
	internal FoliageBrushSettings FoliageSettings { get; } = new();
	internal List<FoliagePaletteEntry> FoliagePalette { get; } = [];
	internal string? FoliageError { get; private set; }

	/// <summary>The tile mode's state, for its settings panel.</summary>
	public TerrainTileToolController TileTool => _tileTool;

	internal void DrawAndHandle(EditorScene scene, TerrainTool terrainTool)
	{
		ArgumentNullException.ThrowIfNull(scene);
		if (terrainTool != TerrainTool.Foliage)
		{
			FinishFoliageStroke();
		}

		var viewportState = _viewportStateBus.GetUiState(RenderViewId.Primary);
		if (viewportState.Visible == false ||
		    TerrainToolTarget.TryResolve(scene.World, EditorGui.SelectedEntities, out var terrainEntity) == false ||
		    _cameraContext.TryGet(out var camera, out var cameraWorldTransform) == false)
		{
			ClearPreview();
			HandleRelease();
			return;
		}

		if (terrainTool == TerrainTool.Tiles)
		{
			ClearPreview();
			HandleRelease();
			DrawAndHandleTiles(scene, terrainEntity, viewportState, MathF.Max(camera.FarPlane, 1000.0f));
			return;
		}

		if (terrainTool == TerrainTool.Pen)
		{
			ClearPreview();
			HandleRelease();
			var projection = _viewportStateBus.GetRenderState(RenderViewId.Primary).ViewProjection;
			if (!TerrainPen.TrySelectedSpline(scene.World, out _))
				Pen.Draw(scene, terrainEntity, viewportState, projection);
			return;
		}

		if (terrainTool == TerrainTool.Eyedropper)
		{
			ClearPreview();
			HandleRelease();
			return;
		}

		if (viewportState.PointerAvailable == false && viewportState.PointerCaptured == false)
		{
			ClearPreview();
			HandleRelease();
			return;
		}

		var io = ImGui.GetIO();
		var renderState = _viewportStateBus.GetRenderState(RenderViewId.Primary);
		if (SceneViewportRayUtility.TryBuildWorldRay(viewportState, io.MousePos, renderState.ViewProjection, out var sceneRay) == false)
		{
			ClearPreview();
			HandleRelease();
			return;
		}

		ref var transform = ref scene.World.GetComponent<WorldTransform>(terrainEntity);
		if (_rigidbodySystem.TryRaycast(
			    scene.World,
			    sceneRay.Origin,
			    sceneRay.Direction * MathF.Max(camera.FarPlane, 1000.0f),
			    out var hit) == false ||
		    hit.Entity != terrainEntity ||
		    Matrix4x4.Invert(transform.LocalToWorld, out var worldToLocal) == false)
		{
			ClearPreview();
			HandleRelease();
			return;
		}

		var leftDown = viewportState.PointerCaptured && ImGui.IsMouseDown(ImGuiMouseButton.Left);
		var localHit = Vector3.Transform(hit.Point, worldToLocal);
		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(terrainEntity);
		var isFoliage = terrainTool == TerrainTool.Foliage;
		var toolSettings = Settings.Get(terrainTool);
		var radius = isFoliage ? FoliageSettings.RadiusMeters : toolSettings.RadiusMeters;
		var falloff = isFoliage ? 4.0f : toolSettings.Falloff;
		UpdatePreview(scene, terrainEntity, ref terrain, localHit, radius, falloff);
		if (leftDown)
		{
			var modifiers = new TerrainBrushModifierState(
				ImGui.IsKeyDown(ImGuiKey.LeftShift) || ImGui.IsKeyDown(ImGuiKey.RightShift));
			if (isFoliage)
			{
				_terrainAuthoringService.EndStroke();
				PaintFoliage(scene, terrainEntity, new Vector2(localHit.X, localHit.Z), modifiers);
				return;
			}

			if (_terrainAuthoringService.HasActiveStroke == false)
			{
				_terrainAuthoringService.BeginStroke(scene, terrainEntity, BuildStrokeRequest(terrainTool));
			}

			_terrainAuthoringService.AppendStamp(
				localHit,
				pressure: 1.0f,
				modifiers);
		}
		else
		{
			HandleRelease();
		}
	}

	/// <summary>
	/// The tile mode: the grid is drawn whenever the scene has a terrain; the square under the pointer is picked, and a
	/// click edits it, only while the pointer is over the scene view.
	/// </summary>
	private void DrawAndHandleTiles(EditorScene scene, Entity terrainEntity, in SceneViewportUiState viewportState, float maxDistance)
	{
		Ray? pointerRay = null;
		var clicked = false;
		if (viewportState.PointerAvailable)
		{
			var renderState = _viewportStateBus.GetRenderState(RenderViewId.Primary);
			if (SceneViewportRayUtility.TryBuildWorldRay(viewportState, ImGui.GetIO().MousePos, renderState.ViewProjection, out var ray))
			{
				pointerRay = ray;
				clicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
			}
		}

		var removeModifier = ImGui.IsKeyDown(ImGuiKey.LeftShift) || ImGui.IsKeyDown(ImGuiKey.RightShift);
		_tileTool.DrawAndHandle(scene, terrainEntity, pointerRay, maxDistance, clicked, removeModifier);
	}

	internal void SnapFoliageToTerrain(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);

		FinishFoliageStroke();
		if (TerrainToolTarget.TryResolve(scene.World, EditorGui.SelectedEntities, out var terrainEntity) == false)
		{
			return;
		}

		try
		{
			FoliageError = null;
			_foliageAuthoringService.SnapToTerrain(scene, terrainEntity);
		}
		catch (Exception exception)
		{
			FoliageError = exception.Message;
		}
	}

	internal void FinishFoliageStroke()
	{
		_foliageAuthoringService.EndStroke();
		_lastFoliageStamp = null;
	}

	private void PaintFoliage(EditorScene scene, Entity entity, Vector2 localPosition, TerrainBrushModifierState modifiers)
	{
		if (FoliageError is not null && ImGui.IsMouseClicked(ImGuiMouseButton.Left) == false) return;

		try
		{
			FoliageError = null;
			if (_foliageAuthoringService.IsStrokeOn(scene, entity) == false)
			{
				_lastFoliageStamp = null;
				if (_foliageAuthoringService.BeginStroke(scene, entity, FoliageSettings, FoliagePalette) == false)
				{
					FoliageError = "This terrain needs an editable terrain asset with at least one tile.";
					return;
				}
			}

			if (_lastFoliageStamp is not { } last || _lastFoliageErase != modifiers.Invert)
			{
				_foliageAuthoringService.AppendStamp(localPosition, modifiers);
				_lastFoliageStamp = localPosition;
				_lastFoliageErase = modifiers.Invert;
				return;
			}

			var distance = Vector2.Distance(last, localPosition);
			var step = FoliageSettings.RadiusMeters * 0.35f;
			if (distance < step) return;

			var count = (int)MathF.Min(MathF.Floor(distance / step), 64.0f);
			step = MathF.Max(step, distance / 64.0f);
			for (var i = 1; i <= count; i++)
			{
				var position = Vector2.Lerp(last, localPosition, i * step / distance);
				_foliageAuthoringService.AppendStamp(position, modifiers);
				_lastFoliageStamp = position;
			}
		}
		catch (Exception exception)
		{
			FinishFoliageStroke();
			FoliageError = exception.Message;
		}
	}

	private void UpdatePreview(
		EditorScene scene,
		Entity terrainEntity,
		ref TerrainComponent terrain,
		Vector3 localHit,
		float radius,
		float falloff)
	{
		if (!ReferenceEquals(_previewScene, scene) || _previewTerrainEntity != terrainEntity)
		{
			ClearPreview();
			_previewScene = scene;
			_previewTerrainEntity = terrainEntity;
		}

		_terrainBrushPreviewDecalController.ApplyPreview(ref terrain, localHit, radius, falloff);
	}

	internal void ClearPreview()
	{
		if (_previewScene is null ||
		    _previewScene.World.IsAlive(_previewTerrainEntity) == false ||
		    _previewScene.World.HasComponent<TerrainComponent>(_previewTerrainEntity) == false)
		{
			_previewScene = null;
			_previewTerrainEntity = default;
			return;
		}

		ref var terrain = ref _previewScene.World.GetComponent<TerrainComponent>(_previewTerrainEntity);
		_terrainBrushPreviewDecalController.ClearPreview(ref terrain);
		_previewScene = null;
		_previewTerrainEntity = default;
	}

	private void HandleRelease()
	{
		if (ImGui.IsMouseDown(ImGuiMouseButton.Left) == false)
		{
			FinishFoliageStroke();
		}

		if (ImGui.IsMouseReleased(ImGuiMouseButton.Left))
		{
			_terrainAuthoringService.EndStroke();
		}
		else if (ImGui.IsMouseDown(ImGuiMouseButton.Left) == false && _terrainAuthoringService.HasActiveStroke)
		{
			_terrainAuthoringService.EndStroke();
		}
	}

	private TerrainBrushStrokeRequest BuildStrokeRequest(TerrainTool tool)
	{
		var toolSettings = Settings.Get(tool);
		var settings = new TerrainBrushSettings(
			MathF.Max(toolSettings.RadiusMeters, 0.1f),
			Math.Clamp(toolSettings.Strength, 0.0f, 1.0f),
			MathF.Max(toolSettings.Falloff, 0.1f),
			Math.Clamp(toolSettings.LayerIndex, 0, TerrainLayerSet.MaxLayerCount),
			FlattenHeightNormalized: null);
		return tool switch
		{
			TerrainTool.RaiseLower => new TerrainBrushStrokeRequest(TerrainAuthoringSurfaceTarget.Heightmap, TerrainBrushOperation.RaiseLower, settings),
			TerrainTool.Flatten => new TerrainBrushStrokeRequest(TerrainAuthoringSurfaceTarget.Heightmap, TerrainBrushOperation.Flatten, settings),
			TerrainTool.Smooth => new TerrainBrushStrokeRequest(TerrainAuthoringSurfaceTarget.Heightmap, TerrainBrushOperation.Smooth, settings),
			_ => new TerrainBrushStrokeRequest(TerrainAuthoringSurfaceTarget.LayerMaps, TerrainBrushOperation.PaintLayer, settings)
		};
	}
}
