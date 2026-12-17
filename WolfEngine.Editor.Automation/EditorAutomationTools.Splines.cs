using System.ComponentModel;
using System.Numerics;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "get_splines"), Description("List the splines of the active scene (Play mode's while it runs): each entity's id and name, whether the spline is closed, its interpolation and length, its water body kind if it has one, and every point's world position, channel values and Scene viewport position in the logical points set_scene_pointer takes, so a point can be clicked. See docs/splines.md.")]
	public Task<AutomationSplineState[]> GetSplines(
		[Description("Persistent id of one entity; omit for every spline.")] string? entityId = null,
		CancellationToken cancellationToken = default) =>
		_controller.GetSplinesAsync(string.IsNullOrWhiteSpace(entityId) ? null : Guid.Parse(entityId), cancellationToken);

	[McpServerTool(Name = "edit_spline"), Description("Edit an entity's spline the way the scene-view spline tool does, as one undoable step: 'move' point index to a world position, 'insert' a point at t (0 to 1) along the curve after point index with every channel interpolated, 'delete' point index (refused below two points, three when closed), 'set_channel' to set one point's channel value, or 'snap' point index, or every point for a negative index, to the terrain. Returns the spline afterwards.")]
	public Task<AutomationSplineState> EditSpline(
		[Description("Persistent id of the entity with the spline.")] string entityId,
		[Description("move, insert, delete, set_channel or snap.")] string action,
		[Description("The point, or for insert the point the curve runs from.")] int index,
		[Description("move: world X.")] float x = 0.0f,
		[Description("move: world Y.")] float y = 0.0f,
		[Description("move: world Z.")] float z = 0.0f,
		[Description("insert: how far along the curve to the next point, 0 to 1.")] float t = 0.5f,
		[Description("set_channel: the channel's name, such as Width.")] string? channel = null,
		[Description("set_channel: the value.")] float value = 0.0f,
		CancellationToken cancellationToken = default) =>
		_controller.EditSplineAsync(Guid.Parse(entityId), action, index, new Vector3(x, y, z), t, channel, value, cancellationToken);
}
