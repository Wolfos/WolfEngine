using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Physics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

/// <summary>How a viewport pick combines with the selection that is already there.</summary>
internal enum ScenePickSelectionMode
{
	Replace,
	Add,
	Toggle
}

/// <summary>
/// Turns a left click on the scene viewport into a selection: an entity, or one placed foliage instance.
/// </summary>
internal sealed class SceneSelectionController
{
	/// <summary>
	/// How far the cursor may travel between press and release and still count as a click. Selecting
	/// on press would fight camera and gizmo drags that begin the same way, so selection is resolved
	/// on release and a press that turned into a drag is discarded.
	/// </summary>
	private const float ClickDragThresholdPixels = 4.0f;

	/// <summary>Fallback pick range for cameras that report no usable far plane.</summary>
	private const float MinimumPickDistance = 1000.0f;

	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly EditorCameraContext _cameraContext;
	private readonly RigidbodySystem _rigidbodySystem;
	private readonly FoliageTypeRuntimeCache _foliageTypes;
	private readonly TerrainModifiers _terrainModifiers;
	private bool _pressOwnedByViewport;
	private Vector2 _pressPosition;

	public SceneSelectionController(
		EditorViewportStateBus viewportStateBus,
		EditorCameraContext cameraContext,
		RigidbodySystem rigidbodySystem,
		FoliageTypeRuntimeCache foliageTypes,
		TerrainModifiers terrainModifiers)
	{
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		_cameraContext = cameraContext ?? throw new ArgumentNullException(nameof(cameraContext));
		_rigidbodySystem = rigidbodySystem ?? throw new ArgumentNullException(nameof(rigidbodySystem));
		_terrainModifiers = terrainModifiers ?? throw new ArgumentNullException(nameof(terrainModifiers));
		_foliageTypes = foliageTypes ?? throw new ArgumentNullException(nameof(foliageTypes));
	}

	/// <summary>
	/// Resolves the selection change for a pick. Shift extends the selection, the primary modifier
	/// (Ctrl, or Cmd on macOS) toggles a single entity, matching the entity hierarchy.
	/// </summary>
	public static ScenePickSelectionMode ResolveSelectionMode(bool shiftDown, bool primaryModifierDown)
	{
		if (primaryModifierDown)
		{
			return ScenePickSelectionMode.Toggle;
		}

		return shiftDown ? ScenePickSelectionMode.Add : ScenePickSelectionMode.Replace;
	}

	/// <summary>
	/// Must run after the transform gizmo has handled the frame, so a press that the gizmo claimed is
	/// visible here and does not also move the selection.
	/// </summary>
	/// <param name="scene">The scene the viewport shows.</param>
	/// <param name="canSelectFoliage">
	/// False in play mode: its scene shares the terrain asset foliage lives in, so editing an instance there would change
	/// the authoring scene's foliage.
	/// </param>
	internal void Update(EditorScene scene, bool canSelectFoliage)
	{
		ArgumentNullException.ThrowIfNull(scene);

		var viewportState = _viewportStateBus.GetUiState(RenderViewId.Primary);
		if (viewportState.Visible == false)
		{
			_pressOwnedByViewport = false;
			return;
		}

		if (ImGui.IsMouseDown(ImGuiMouseButton.Left) == false && ImGui.IsMouseReleased(ImGuiMouseButton.Left) == false)
		{
			// This only runs while the transform tool is active, so a press can begin in another tool
			// or in play mode and never be seen here. Dropping the latch whenever the button is idle
			// keeps such a press from being honoured as a click much later.
			_pressOwnedByViewport = false;
		}

		if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
		{
			// The gizmo only reports a drag while the button is held, and it has already released by
			// the time this sees the mouse-up. Latching ownership at press time is therefore the only
			// point where a gizmo press and a viewport press can still be told apart.
			_pressOwnedByViewport = viewportState.PointerAvailable && _viewportStateBus.IsGizmoDragging() == false;
			_pressPosition = ImGui.GetIO().MousePos;
		}

		if (ImGui.IsMouseReleased(ImGuiMouseButton.Left) == false)
		{
			return;
		}

		var pressOwnedByViewport = _pressOwnedByViewport;
		_pressOwnedByViewport = false;
		var mousePosition = ImGui.GetIO().MousePos;
		if (pressOwnedByViewport == false ||
		    Vector2.Distance(mousePosition, _pressPosition) > ClickDragThresholdPixels)
		{
			return;
		}

		var io = ImGui.GetIO();
		var primaryModifierDown = io.KeyCtrl || io.KeySuper;
		ApplySelection(
			scene,
			viewportState,
			mousePosition,
			ResolveSelectionMode(io.KeyShift, primaryModifierDown),
			canSelectFoliage);
	}

	private void ApplySelection(
		EditorScene scene,
		in SceneViewportUiState viewportState,
		Vector2 mousePosition,
		ScenePickSelectionMode mode,
		bool canSelectFoliage)
	{
		var world = scene.World;
		var renderState = _viewportStateBus.GetRenderState(RenderViewId.Primary);
		if (_cameraContext.TryGet(out var camera, out _) == false ||
		    SceneViewportRayUtility.TryBuildWorldRay(viewportState, mousePosition, renderState.ViewProjection, out var ray) == false)
		{
			return;
		}

		var maxDistance = MathF.Max(camera.FarPlane, MinimumPickDistance);
		var hasEntity = TryPick(world, ray, maxDistance, out var entity, out var entityDistance);
		if (canSelectFoliage &&
		    FoliageViewportPicker.TryPick(
			    world,
			    ray,
			    hasEntity ? entityDistance : maxDistance,
			    _foliageTypes,
			    out var foliageHit))
		{
			ApplyFoliageSelection(scene, foliageHit, mode);
			return;
		}

		if (hasEntity == false)
		{
			// A click on empty space clears the selection, but a modified click is an edit to an
			// existing selection and must not throw it away when it misses.
			if (mode == ScenePickSelectionMode.Replace)
			{
				EditorGui.ClearEntitySelection();
			}

			return;
		}

		// Focus is not requested: a click in the viewport should leave focus in the viewport rather
		// than pulling the Components tab to the front on every pick.
		switch (mode)
		{
			case ScenePickSelectionMode.Toggle:
				EditorGui.ToggleEntitySelection(entity, world, requestFocus: false);
				break;
			case ScenePickSelectionMode.Add:
				EditorGui.AddEntitySelection(entity, world, requestFocus: false);
				break;
			default:
				EditorGui.ReplaceEntitySelection(entity, world, requestFocus: false);
				break;
		}
	}

	/// <summary>
	/// Foliage instances are selected one at a time and never together with entities, so a modified click does not add
	/// one to a selection of entities, and must not throw that selection away either.
	/// </summary>
	private void ApplyFoliageSelection(EditorScene scene, in FoliagePickHit hit, ScenePickSelectionMode mode)
	{
		if (mode != ScenePickSelectionMode.Replace && EditorGui.HasSelectedEntity) return;

		var preview = scene.World.GetComponent<TerrainComponent>(hit.Terrain).ModifierPreview;
		var owner = _terrainModifiers.Owner(preview, hit.Id);
		if (!FoliageInstanceSelection.TryCreate(scene, hit.Terrain, hit.Id, out var selection, owner))
		{
			return;
		}

		if (mode == ScenePickSelectionMode.Toggle &&
		    EditorGui.TryGetSelectedFoliage(scene, out var selected) &&
		    selected.Terrain == selection.Terrain &&
		    selected.Id == selection.Id)
		{
			EditorGui.ClearEntitySelection();
			return;
		}

		EditorGui.SelectFoliageInstance(selection);
	}

	private bool TryPick(World world, in Ray ray, float maxDistance, out Entity entity, out float distance)
	{
		entity = default;
		distance = maxDistance;
		var hasMeshHit = SceneViewportPicker.TryPick(world, ray, maxDistance, out var meshHit);
		var meshDistance = hasMeshHit ? meshHit.Distance : float.PositiveInfinity;
		if (TryPickTerrain(world, ray, maxDistance, out var terrainEntity, out var terrainDistance) &&
		    terrainDistance < meshDistance)
		{
			entity = terrainEntity;
			distance = terrainDistance;
			return true;
		}

		if (hasMeshHit == false)
		{
			return false;
		}

		entity = meshHit.Entity;
		distance = meshDistance;
		return true;
	}

	/// <summary>
	/// Terrain is not drawn through a mesh renderer, so its surface is invisible to
	/// <see cref="SceneViewportPicker"/>. Its heightfield collider is queried instead — the same path
	/// the terrain brush already aims with — and non-terrain colliders are rejected so that an
	/// invisible trigger volume never becomes selectable when nothing was drawn for it.
	/// </summary>
	private bool TryPickTerrain(
		World world,
		in Ray ray,
		float maxDistance,
		out Entity entity,
		out float distance)
	{
		entity = default;
		distance = float.PositiveInfinity;
		if (HasTerrain(world) == false)
		{
			// Querying physics builds world state on demand. Scenes without terrain have nothing to
			// gain from that, so they never pay for it.
			return false;
		}

		if (_rigidbodySystem.TryRaycast(world, ray.Origin, ray.Direction * maxDistance, out var hit) == false ||
		    world.IsAlive(hit.Entity) == false ||
		    world.HasComponent<TerrainComponent>(hit.Entity) == false)
		{
			return false;
		}

		entity = hit.Entity;
		distance = hit.Fraction * maxDistance;
		return true;
	}

	private static bool HasTerrain(World world)
	{
		foreach (var entry in world.View<WorldTransform, TerrainComponent>())
		{
			return true;
		}

		return false;
	}
}
