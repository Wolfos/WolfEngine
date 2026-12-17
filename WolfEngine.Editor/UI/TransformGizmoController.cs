using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

/// <summary>
/// The scene view's transform gizmo: binds a <see cref="TransformGizmo"/> to the primary render
/// view, the editor camera and the selected entities or foliage instance.
/// </summary>
internal sealed class TransformGizmoController
{
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly EditorCameraContext _cameraContext;
	private readonly ISceneAuthoringService _sceneAuthoring;
	private readonly FoliageAuthoringService _foliageAuthoring;
	private readonly FoliageTypeRuntimeCache _foliageTypes;
	private readonly TransformGizmo _gizmo = new();
	private readonly SplinePointEditor _splinePoints = new();

	public TransformGizmoController(
		EditorViewportStateBus viewportStateBus,
		EditorCameraContext cameraContext,
		ISceneAuthoringService sceneAuthoring,
		FoliageAuthoringService foliageAuthoring,
		FoliageTypeRuntimeCache foliageTypes)
	{
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		_cameraContext = cameraContext ?? throw new ArgumentNullException(nameof(cameraContext));
		_sceneAuthoring = sceneAuthoring ?? throw new ArgumentNullException(nameof(sceneAuthoring));
		_foliageAuthoring = foliageAuthoring ?? throw new ArgumentNullException(nameof(foliageAuthoring));
		_foliageTypes = foliageTypes ?? throw new ArgumentNullException(nameof(foliageTypes));
	}

	public void DrawAndHandle(
		EditorScene scene,
		World world,
		IReadOnlyList<Entity> selectedEntities,
		TransformGizmoMode mode,
		TransformSpace space,
		TransformPivotMode pivotMode)
	{
		if (selectedEntities.Count == 0 ||
		    TryGetViewport(out var viewportState) == false)
		{
			CancelAndPublish();
			return;
		}

		var transformEntities = GetTransformEntities(world, selectedEntities);
		if (transformEntities.Count == 0)
		{
			CancelAndPublish();
			return;
		}

		var viewProjection = _viewportStateBus.GetRenderState(RenderViewId.Primary).ViewProjection;
		if (transformEntities.Count == 1 &&
		    _splinePoints.Draw(world, transformEntities[0], viewportState, viewProjection.WorldToClip, ImGui.GetWindowDrawList()))
		{
			var handled = DrawAndHandleSplinePoint(scene, transformEntities[0], viewportState, viewProjection);
			_splinePoints.DrawPanel(scene, _sceneAuthoring, viewportState);
			if (handled)
			{
				return;
			}
		}
		else
		{
			_splinePoints.Reset();
		}

		var pivotWorld = transformEntities.Count == 1
			? ResolveGizmoPivotWorld(world, transformEntities[0], pivotMode)
			: GetAverageWorldPosition(world, transformEntities);
		var target = new SceneEntityGizmoTarget(
			scene,
			transformEntities,
			_sceneAuthoring);
		var view = new TransformGizmoView(viewportState, viewProjection);
		var options = new TransformGizmoOptions(
			mode,
			space,
			pivotWorld,
			transformEntities.Count > 1 || pivotMode == TransformPivotMode.Center);

		_gizmo.Update(target, view, TransformGizmoPointer.FromImGui(viewportState), options);
		_gizmo.Draw(ImGui.GetWindowDrawList());
		_viewportStateBus.PublishGizmoDragging(_gizmo.IsDragging);
	}

	/// <summary>Moves, turns or scales the selected placed foliage instance, as <see cref="DrawAndHandle"/> does an entity.</summary>
	public void DrawAndHandleFoliage(
		FoliageInstanceSelection selection,
		TransformGizmoMode mode,
		TransformSpace space,
		TransformPivotMode pivotMode)
	{
		ArgumentNullException.ThrowIfNull(selection);

		_splinePoints.Reset();
		if (TryGetViewport(out var viewportState) == false ||
		    _foliageAuthoring.CanEdit(selection) == false)
		{
			CancelAndPublish();
			return;
		}

		var target = new FoliageInstanceGizmoTarget(selection, _foliageAuthoring);
		var view = new TransformGizmoView(
			viewportState,
			_viewportStateBus.GetRenderState(RenderViewId.Primary).ViewProjection);
		var options = new TransformGizmoOptions(
			mode,
			space,
			ResolveFoliagePivotWorld(selection, pivotMode),
			pivotMode == TransformPivotMode.Center);

		_gizmo.Update(target, view, TransformGizmoPointer.FromImGui(viewportState), options);
		_gizmo.Draw(ImGui.GetWindowDrawList());
		_viewportStateBus.PublishGizmoDragging(_gizmo.IsDragging);
	}

	private Vector3 ResolveFoliagePivotWorld(FoliageInstanceSelection selection, TransformPivotMode pivotMode)
	{
		var instance = selection.Instance;
		var local = pivotMode == TransformPivotMode.Center &&
		            _foliageTypes.Resolve(selection.Type.Asset, renderGraph: null) is { } type
			? TerrainFoliageRuntime.GetInstanceBounds(type, instance).Center
			: instance.Position;

		return Vector3.Transform(local, selection.TerrainLocalToWorld);
	}

	private bool TryGetViewport(out SceneViewportUiState viewportState)
	{
		viewportState = _viewportStateBus.GetUiState(RenderViewId.Primary);

		return IsViewportValid(viewportState) &&
		       _cameraContext.TryGet(out var camera, out _) &&
		       camera.ScreenResolution.X > 0 &&
		       camera.ScreenResolution.Y > 0;
	}

	/// <summary>
	/// Edits the selected entity's spline: moves its selected point with the gizmo, and inserts and deletes points. A
	/// click on another point selects that one, and the press is claimed so it does not also change the entity
	/// selection. Returns false when no point is selected and the input was not the tool's, so the gizmo moves the
	/// entity as a whole.
	/// </summary>
	private bool DrawAndHandleSplinePoint(
		EditorScene scene,
		Entity entity,
		in SceneViewportUiState viewportState,
		ViewProjection viewProjection)
	{
		if (_gizmo.IsDragging == false &&
		    _gizmo.IsHovered == false &&
		    viewportState.PointerAvailable &&
		    ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
		    ImGui.GetIO().KeyShift == false &&
		    _splinePoints.TryPick(ImGui.GetIO().MousePos))
		{
			_gizmo.Cancel();
			_viewportStateBus.PublishGizmoDragging(true);
			return true;
		}

		var toolView = new SplineToolView(viewportState, viewProjection.WorldToClip, ImGui.GetWindowDrawList());
		if (_gizmo.IsDragging == false &&
		    _gizmo.IsHovered == false &&
		    _splinePoints.HandleEditInput(scene, _sceneAuthoring, viewportState, toolView))
		{
			_gizmo.Cancel();
			_viewportStateBus.PublishGizmoDragging(true);
			return true;
		}

		if (_splinePoints.SelectedPoint < 0)
		{
			return false;
		}

		var target = new SplinePointGizmoTarget(scene, entity, _splinePoints.SelectedPoint, _sceneAuthoring);
		var view = new TransformGizmoView(viewportState, viewProjection);
		var options = new TransformGizmoOptions(
			TransformGizmoMode.Translate,
			TransformSpace.World,
			target.GetState(0).WorldPosition,
			false);

		_gizmo.Update(target, view, TransformGizmoPointer.FromImGui(viewportState), options);
		_gizmo.Draw(ImGui.GetWindowDrawList());
		_viewportStateBus.PublishGizmoDragging(_gizmo.IsDragging);
		return true;
	}

	private void CancelAndPublish()
	{
		_gizmo.Cancel();
		_viewportStateBus.PublishGizmoDragging(false);
	}

	private static Vector3 ResolveGizmoPivotWorld(World world, Entity entity, TransformPivotMode pivotMode)
	{
		var worldPosition = world.GetComponent<WorldTransform>(entity).LocalToWorld.Translation;
		if (pivotMode == TransformPivotMode.TransformPivot)
		{
			return worldPosition;
		}

		if (TryGetVisualCenterWorld(world, entity, out var visualCenter))
		{
			return visualCenter;
		}

		return worldPosition;
	}

	private static List<Entity> GetTransformEntities(World world, IReadOnlyList<Entity> selectedEntities)
	{
		var entities = new List<Entity>(selectedEntities.Count);
		foreach (var entity in selectedEntities)
		{
			if (world.IsAlive(entity) &&
			    world.HasComponent<LocalTransform>(entity) &&
			    world.HasComponent<WorldTransform>(entity))
			{
				entities.Add(entity);
			}
		}

		return entities;
	}

	private static Vector3 GetAverageWorldPosition(World world, IReadOnlyList<Entity> entities)
	{
		var position = Vector3.Zero;
		foreach (var entity in entities)
		{
			position += world.GetComponent<WorldTransform>(entity).LocalToWorld.Translation;
		}

		return position / entities.Count;
	}

	private static bool TryGetVisualCenterWorld(World world, Entity entity, out Vector3 visualCenter)
	{
		visualCenter = Vector3.Zero;
		if (TryGetEntityMeshCenter(world, entity, out visualCenter))
		{
			return true;
		}

		if (world.HasComponent<Children>(entity) == false)
		{
			return false;
		}

		var sum = Vector3.Zero;
		var count = 0;
		var child = world.GetComponent<Children>(entity).First;
		while (child.IsValid)
		{
			AccumulateDescendantMeshCenters(world, child, ref sum, ref count);
			if (world.HasComponent<Sibling>(child) == false)
			{
				break;
			}

			child = world.GetComponent<Sibling>(child).Next;
		}

		if (count == 0)
		{
			return false;
		}

		visualCenter = sum / count;
		return true;
	}

	private static void AccumulateDescendantMeshCenters(World world, Entity entity, ref Vector3 sum, ref int count)
	{
		if (TryGetEntityMeshCenter(world, entity, out var center))
		{
			sum += center;
			count++;
		}

		if (world.HasComponent<Children>(entity) == false)
		{
			return;
		}

		var child = world.GetComponent<Children>(entity).First;
		while (child.IsValid)
		{
			AccumulateDescendantMeshCenters(world, child, ref sum, ref count);
			if (world.HasComponent<Sibling>(child) == false)
			{
				break;
			}

			child = world.GetComponent<Sibling>(child).Next;
		}
	}

	private static bool TryGetEntityMeshCenter(World world, Entity entity, out Vector3 centerWorld)
	{
		centerWorld = Vector3.Zero;
		if (world.HasComponent<MeshRenderer>(entity) == false || world.HasComponent<WorldTransform>(entity) == false)
		{
			return false;
		}

		ref var meshRenderer = ref world.GetComponent<MeshRenderer>(entity);
		if (meshRenderer.Mesh is null)
		{
			return false;
		}

		ref var entityWorldTransform = ref world.GetComponent<WorldTransform>(entity);
		var centerLocal = meshRenderer.Mesh.BoundingSphere.Center;
		centerWorld = Vector3.Transform(centerLocal, entityWorldTransform.LocalToWorld);
		return true;
	}

	private static bool IsViewportValid(in SceneViewportUiState state)
	{
		return state.Visible &&
		       state.ContentSizePixels.X > 0 &&
		       state.ContentSizePixels.Y > 0 &&
		       state.ImageMax.X > state.ImageMin.X &&
		       state.ImageMax.Y > state.ImageMin.Y;
	}
}
