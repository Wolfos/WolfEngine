using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "bake_navmesh"), Description("Bake the authoring scene's navmesh the way the Navigation window does: add a NavMeshSurface when the scene has none, build it from terrain, static colliders and placed-foliage collision, write it as a data asset beside the scene and point the surface at it. Give all six bounds to bake only that world-space box. Returns tile and layer counts, size, time, what was baked, and the loaded navmesh.")]
	public Task<AutomationNavMeshBakeResult> BakeNavMesh(
		[Description("Minimum X of the box to bake; omit all bounds to bake everything.")] float? minX = null,
		[Description("Minimum Y of the box to bake.")] float? minY = null,
		[Description("Minimum Z of the box to bake.")] float? minZ = null,
		[Description("Maximum X of the box to bake.")] float? maxX = null,
		[Description("Maximum Y of the box to bake.")] float? maxY = null,
		[Description("Maximum Z of the box to bake.")] float? maxZ = null,
		[Description("Voxel size in metres; omit to keep the surface's.")] float? cellSize = null,
		[Description("Agent radius in metres; omit to keep the surface's.")] float? agentRadius = null,
		[Description("Save the scene afterwards so the surface keeps the new asset.")] bool saveScene = true,
		CancellationToken cancellationToken = default)
	{
		var hasBounds = minX.HasValue && minY.HasValue && minZ.HasValue && maxX.HasValue && maxY.HasValue && maxZ.HasValue;

		return _controller.BakeNavMeshAsync(
			hasBounds ? new(minX!.Value, minY!.Value, minZ!.Value) : null,
			hasBounds ? new(maxX!.Value, maxY!.Value, maxZ!.Value) : null,
			cellSize,
			agentRadius,
			saveScene,
			cancellationToken);
	}

	[McpServerTool(Name = "set_navmesh_debug_draw"), Description("Turn the navmesh debug view in the scene viewport on or off: polygon edges, walkable boundaries, off-mesh links, obstacle cuts and agents' paths around the editor camera. It is drawn over the viewport, so capture it with capture_editor_window.")]
	public Task<AutomationNavMeshState> SetNavMeshDebugDraw(
		[Description("Whether to draw the navmesh.")] bool enabled,
		[Description("How far from the camera to draw, in metres; 0 keeps the current radius.")] float radius = 0.0f,
		CancellationToken cancellationToken = default) =>
		_controller.SetNavMeshDebugDrawAsync(enabled, radius, cancellationToken);

	[McpServerTool(Name = "get_navmesh_state"), Description("Return the navmesh loaded for the Play-mode scene, or the authoring scene outside Play mode: tiles, polygons, layers, obstacles, off-mesh links, agents, and the debug view's state.")]
	public Task<AutomationNavMeshState> GetNavMeshState(CancellationToken cancellationToken) =>
		_controller.GetNavMeshStateAsync(cancellationToken);

	[McpServerTool(Name = "find_nav_path"), Description("Find a path on the navmesh of the Play-mode scene, or the authoring scene outside Play mode, between two points snapped onto it. Returns Complete, Partial or Invalid, the length and the corners.")]
	public Task<AutomationNavPathResult> FindNavPath(
		float startX,
		float startY,
		float startZ,
		float endX,
		float endY,
		float endZ,
		CancellationToken cancellationToken = default) =>
		_controller.FindNavPathAsync(new(startX, startY, startZ), new(endX, endY, endZ), cancellationToken);

	[McpServerTool(Name = "place_nav_agent"), Description("Make an entity of the Play-mode scene a NavMeshAgent, or make a new agent with a character controller, standing at a point. Calling again replaces the previous automation agent.")]
	public Task<AutomationNavAgentResult> PlaceNavAgent(
		float x,
		float y,
		float z,
		[Description("Persistent id of a Play-mode entity to make the agent; omit to make a new entity.")] string? entityId = null,
		[Description("Give the agent a character controller (and a physics observer) when it has none, so it walks the way ICharacterControllerService.Move moves a character.")] bool withCharacterController = true,
		[Description("Top speed in metres per second.")] float speed = 3.5f,
		[Description("Turn speed in degrees per second; 0 leaves its rotation alone.")] float angularSpeed = 0.0f,
		CancellationToken cancellationToken = default) =>
		_controller.PlaceNavAgentAsync(
			new(x, y, z),
			string.IsNullOrWhiteSpace(entityId) ? null : Guid.Parse(entityId),
			withCharacterController,
			speed,
			angularSpeed,
			cancellationToken);

	[McpServerTool(Name = "move_nav_agent"), Description("Send the agent from place_nav_agent to a point and wait, in real time while Play mode runs it, until it arrives, fails or the timeout passes. Returns where it ended, its status, its distance from the destination and samples along the way.")]
	public Task<AutomationNavAgentResult> MoveNavAgent(
		float x,
		float y,
		float z,
		[Description("Seconds to wait at most.")] float timeoutSeconds = 30.0f,
		[Description("Seconds between returned samples.")] float sampleInterval = 0.5f,
		CancellationToken cancellationToken = default) =>
		_controller.MoveNavAgentAsync(new(x, y, z), timeoutSeconds, sampleInterval, cancellationToken);
}
