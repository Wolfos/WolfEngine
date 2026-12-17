using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Automation;

/// <summary>One point of a spline as automation reports it.</summary>
/// <param name="Position">World position.</param>
/// <param name="Viewport">
/// Where the point is in the Scene viewport, in logical points from its top-left as <c>set_scene_pointer</c> takes
/// them, or null when it is off screen.
/// </param>
/// <param name="Channels">The point's value in each of the spline's channels, by name.</param>
internal sealed record AutomationSplinePoint(float[] Position, float[]? Viewport, IReadOnlyDictionary<string, float> Channels);

/// <summary>A spline of the active scene, with the component that reads it, if any.</summary>
/// <param name="Length">The sampled curve's length in world metres.</param>
/// <param name="WaterKind">River, Lake or Ocean for an entity with a water body; null otherwise.</param>
internal sealed record AutomationSplineState(
	string EntityId,
	string Name,
	bool Closed,
	string Interpolation,
	float Length,
	string? WaterKind,
	AutomationSplinePoint[] Points);

/// <summary>Spline automation: reads every spline of the active scene and makes the spline tool's undoable edits.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>Every spline of the active scene, or the one on <paramref name="entityId"/>.</summary>
	public Task<AutomationSplineState[]> GetSplinesAsync(Guid? entityId, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _playSession.ActiveScene;
			var world = scene.World;
			var states = new List<AutomationSplineState>();
			foreach (var entry in world.View<Spline, WorldTransform>())
			{
				if (scene.EntityIds.TryGetValue(entry.Entity, out var id) == false ||
				    (entityId.HasValue && id != entityId.Value))
				{
					continue;
				}

				states.Add(DescribeSpline(world, entry.Entity, id));
			}

			return states.ToArray();
		}, cancellationToken);

	/// <summary>
	/// Makes one spline edit on an entity of the active scene, the way the spline tool does, as one undo step:
	/// <c>move</c> a point to a world position, <c>insert</c> one at <paramref name="t"/> along the curve after point
	/// <paramref name="index"/>, <c>delete</c> a point, <c>set_channel</c> to set one point's channel value, or
	/// <c>snap</c> a point, or every point when the index is negative, to the terrain.
	/// </summary>
	public Task<AutomationSplineState> EditSplineAsync(
		Guid entityId,
		string action,
		int index,
		Vector3 position,
		float t,
		string? channel,
		float value,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _playSession.ActiveScene;
			var entity = GetActiveSceneEntity(scene, entityId);
			if (scene.World.HasComponent<Spline>(entity) == false)
			{
				throw new InvalidOperationException($"Entity '{entityId:D}' has no spline.");
			}

			var applied = action switch
			{
				"move" => SplineEditing.MovePoint(_sceneAuthoring, scene, entity, index, position),
				"insert" => SplineEditing.InsertPoint(_sceneAuthoring, scene, entity, index, t) >= 0,
				"delete" => SplineEditing.RemovePoint(_sceneAuthoring, scene, entity, index),
				"set_channel" => SplineEditing.SetChannelValue(_sceneAuthoring, scene, entity, channel ?? string.Empty, index, value),
				"snap" => SplineEditing.SnapToTerrain(_sceneAuthoring, scene, entity, index < 0 ? null : index) > 0,
				_ => throw new ArgumentException($"Unknown spline action '{action}'.", nameof(action))
			};
			if (applied == false)
			{
				throw new InvalidOperationException($"The spline refused '{action}' at {index}.");
			}

			return DescribeSpline(scene.World, entity, entityId);
		}, cancellationToken);

	private AutomationSplineState DescribeSpline(World world, Entity entity, Guid id)
	{
		ref var spline = ref world.GetComponent<Spline>(entity);
		var localToWorld = world.GetComponent<WorldTransform>(entity).LocalToWorld;
		var viewport = _viewportStateBus.GetUiState(RenderViewId.Primary);
		var worldToClip = _viewportStateBus.GetRenderState(RenderViewId.Primary).ViewProjection.WorldToClip;
		var points = new AutomationSplinePoint[spline.PointCount];
		for (var i = 0; i < points.Length; i++)
		{
			var position = Vector3.Transform(SplineEditing.ConstrainPoint(world, entity, spline.Points[i]), localToWorld);
			float[]? screen = null;
			if (viewport.Visible &&
			    TransformGizmo.TryProjectToScreen(position, worldToClip, viewport.ImageMin, viewport.ImageMax, out var projected))
			{
				screen = [projected.X - viewport.ImageMin.X, projected.Y - viewport.ImageMin.Y];
			}

			var channels = new Dictionary<string, float>(StringComparer.Ordinal);
			foreach (var channel in spline.Channels ?? [])
			{
				channels[channel.Name] = channel.GetValue(i);
			}

			points[i] = new AutomationSplinePoint([position.X, position.Y, position.Z], screen, channels);
		}

		var name = world.HasComponent<NameComponent>(entity) ? world.GetComponent<NameComponent>(entity).Name : string.Empty;
		var waterKind = world.HasComponent<WaterBody>(entity) ? world.GetComponent<WaterBody>(entity).Kind.ToString() : null;

		return new AutomationSplineState(
			id.ToString("D"),
			name,
			spline.Closed,
			spline.Interpolation.ToString(),
			spline.GetWorldSamples(localToWorld).Length,
			waterKind,
			points);
	}
}
