using System.Globalization;
using ImGuiNET;
using WolfEngine.Navigation;

namespace WolfEngine.Editor.UI;

/// <summary>
/// The Navigation window: bakes the scene's navmesh, shows what the last bake made, and turns the navmesh debug view on
/// and off. The bake settings live on the scene's <see cref="NavMeshSurface"/>, edited in the inspector.
/// </summary>
internal sealed class NavigationWindow : EditorWindow
{
	private readonly NavMeshBakeService _bake;
	private readonly NavMeshGizmoDrawer _gizmos;
	private readonly IEditorOperationService _operations;
	private readonly IEditorPlaySession _playSession;
	private readonly INavigationService _navigation;

	public NavigationWindow(
		NavMeshBakeService bake,
		NavMeshGizmoDrawer gizmos,
		IEditorOperationService operations,
		IEditorPlaySession playSession,
		INavigationService navigation)
	{
		_bake = bake ?? throw new ArgumentNullException(nameof(bake));
		_gizmos = gizmos ?? throw new ArgumentNullException(nameof(gizmos));
		_operations = operations ?? throw new ArgumentNullException(nameof(operations));
		_playSession = playSession ?? throw new ArgumentNullException(nameof(playSession));
		_navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
	}

	public override string Name => "Navigation";

	public override void Draw(EditorScene scene)
	{
		Begin();

		var surface = _bake.FindSurface(scene);
		if (surface.IsValid)
		{
			var component = scene.World.GetComponent<NavMeshSurface>(surface);
			ImGui.TextUnformatted(component.NavMesh.IsValid ? "Surface: baked" : "Surface: not baked yet");
			if (ImGui.Button("Select surface"))
			{
				EditorGui.ReplaceEntitySelection(surface, scene.World);
			}
		}
		else
		{
			ImGui.TextWrapped("This scene has no navmesh surface. Baking adds one, whose settings you can then change in the inspector.");
		}

		var canBake = _operations.Current.IsActive == false && _playSession.IsActive == false;
		ImGui.BeginDisabled(canBake == false);
		if (ImGui.Button("Bake navmesh"))
		{
			_bake.BeginBake();
		}

		ImGui.EndDisabled();
		if (_playSession.IsActive)
		{
			ImGui.TextDisabled("Stop Play mode to bake.");
		}

		ImGui.Separator();
		var enabled = _gizmos.Enabled;
		if (ImGui.Checkbox("Show navmesh", ref enabled))
		{
			_gizmos.Enabled = enabled;
		}

		var radius = _gizmos.Radius;
		if (ImGui.SliderFloat("Draw radius", ref radius, 10.0f, 300.0f, "%.0f m"))
		{
			_gizmos.Radius = radius;
		}

		DrawState(_playSession.RuntimeScene?.World ?? scene.World);
		DrawLastBake();

		ImGui.End();
	}

	private void DrawState(ECS.World world)
	{
		var state = _navigation.GetState(world);
		if (state.IsLoaded == false)
		{
			return;
		}

		ImGui.Separator();
		ImGui.TextUnformatted(string.Create(
			CultureInfo.InvariantCulture,
			$"{state.TileCount} tiles, {state.PolygonCount} polygons, {state.TileLayerCount} layers"));
		ImGui.TextUnformatted(string.Create(
			CultureInfo.InvariantCulture,
			$"{state.ObstacleCount} obstacles, {state.LinkCount} links, {state.AgentCount} agents"));
	}

	private void DrawLastBake()
	{
		if (_bake.LastResult is not { } result)
		{
			return;
		}

		ImGui.Separator();
		ImGui.TextUnformatted("Last bake");
		ImGui.TextUnformatted(string.Create(
			CultureInfo.InvariantCulture,
			$"{result.Stats.TileCountX} x {result.Stats.TileCountZ} tiles, {result.Stats.LayerCount} layers, {result.Stats.CompressedBytes / 1024.0:0.#} KiB"));
		ImGui.TextUnformatted(string.Create(
			CultureInfo.InvariantCulture,
			$"{result.ColliderCount} colliders, {result.TerrainCount} terrains, {result.FoliageShapeCount} foliage shapes"));
		ImGui.TextUnformatted(string.Create(
			CultureInfo.InvariantCulture,
			$"Took {result.Stats.Duration.TotalSeconds:0.0} s"));
		ImGui.TextWrapped(result.AssetPath);
	}
}
