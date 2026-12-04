using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>
/// What a component that reads a <see cref="Spline"/> adds to the scene-view spline tool: where its points may go, and
/// drawings of its channels, such as a river's width. See <see cref="SplineEditing.Extensions"/>.
/// </summary>
internal interface ISplineEditorExtension
{
	/// <summary>True when the entity has the component this extension is for.</summary>
	bool AppliesTo(World world, Entity entity);

	/// <summary>
	/// Where a point the tool moves to <paramref name="localPosition"/> goes instead, in the entity's local space; a lake
	/// keeps its outline flat, for example. Returns the position unchanged when anywhere is fine.
	/// </summary>
	Vector3 ConstrainPoint(World world, Entity entity, Vector3 localPosition);

	/// <summary>Draws the component's channel visualisations over the sampled curve.</summary>
	void Draw(World world, Entity entity, in Spline spline, in SplineToolView view);
}

/// <summary>
/// The undoable spline edits the scene-view tool, automation and tests share: move, insert and delete points, set a
/// channel value, and snap points to the terrain. Each is one undo step on the authoring scene, and goes through
/// <see cref="Spline"/>'s edit methods, so channels stay in step with the points.
/// </summary>
internal static class SplineEditing
{
	/// <summary>How far a snapped point may already be from the terrain and still count as on it, in metres.</summary>
	private const float SnapToleranceMeters = 1e-3f;

	/// <summary>The extensions of every component that reads a spline.</summary>
	public static IReadOnlyList<ISplineEditorExtension> Extensions { get; } = [new WaterSplineEditorExtension()];

	/// <summary>Where a point moved to <paramref name="localPosition"/> goes, after every extension's constraint.</summary>
	public static Vector3 ConstrainPoint(World world, Entity entity, Vector3 localPosition)
	{
		var constrained = localPosition;
		for (var i = 0; i < Extensions.Count; i++)
		{
			if (Extensions[i].AppliesTo(world, entity))
			{
				constrained = Extensions[i].ConstrainPoint(world, entity, constrained);
			}
		}

		return constrained;
	}

	/// <summary>Moves one point to a world position, as one "Move Spline Point" undo step.</summary>
	public static bool MovePoint(ISceneAuthoringService authoring, EditorScene scene, Entity entity, int index, Vector3 worldPosition)
	{
		var world = scene.World;
		if (TryGetSpline(world, entity, out var spline) == false ||
		    (uint)index >= (uint)spline.PointCount ||
		    Matrix4x4.Invert(world.GetComponent<WorldTransform>(entity).LocalToWorld, out var worldToLocal) == false)
		{
			return false;
		}

		var local = ConstrainPoint(world, entity, Vector3.Transform(worldPosition, worldToLocal));

		return Edit(authoring, scene, entity, "Move Spline Point", (ref Spline edited) => edited.SetPoint(index, local));
	}

	/// <summary>
	/// Inserts a point on the curve between point <paramref name="segment"/> and the next, at <paramref name="t"/>
	/// along it, with every channel interpolated, as one "Insert Spline Point" undo step.
	/// </summary>
	/// <returns>The new point's index, or -1 when there is no such segment.</returns>
	public static int InsertPoint(ISceneAuthoringService authoring, EditorScene scene, Entity entity, int segment, float t)
	{
		var world = scene.World;
		if (TryGetSpline(world, entity, out var spline) == false)
		{
			return -1;
		}

		var segmentCount = spline.Closed ? spline.PointCount : spline.PointCount - 1;
		if ((uint)segment >= (uint)Math.Max(0, segmentCount))
		{
			return -1;
		}

		var inserted = -1;
		Edit(authoring, scene, entity, "Insert Spline Point", (ref Spline edited) =>
		{
			inserted = edited.InsertPointOnSegment(segment, t);
			var constrained = ConstrainPoint(world, entity, edited.Points[inserted]);
			edited.SetPoint(inserted, constrained);
		});

		return inserted;
	}

	/// <summary>
	/// Deletes a point and its channel values, as one "Delete Spline Point" undo step. Refused when the spline would be
	/// left with too few points for a shape.
	/// </summary>
	public static bool RemovePoint(ISceneAuthoringService authoring, EditorScene scene, Entity entity, int index)
	{
		if (CanRemovePoint(scene.World, entity, index) == false)
		{
			return false;
		}

		return Edit(authoring, scene, entity, "Delete Spline Point", (ref Spline edited) => edited.RemovePoint(index));
	}

	public static bool CanRemovePoint(World world, Entity entity, int index)
	{
		return TryGetSpline(world, entity, out var spline) &&
		       (uint)index < (uint)spline.PointCount &&
		       spline.PointCount > (spline.Closed ? Spline.MinClosedPoints : Spline.MinOpenPoints);
	}

	/// <summary>Sets one point's value in one channel, as one "Edit Spline Channel" undo step.</summary>
	public static bool SetChannelValue(
		ISceneAuthoringService authoring,
		EditorScene scene,
		Entity entity,
		string channel,
		int index,
		float value)
	{
		if (TryGetSpline(scene.World, entity, out var spline) == false || (uint)index >= (uint)spline.PointCount)
		{
			return false;
		}

		var channelIndex = spline.FindChannel(channel);
		if (channelIndex < 0)
		{
			return false;
		}

		return Edit(
			authoring,
			scene,
			entity,
			"Edit Spline Channel",
			(ref Spline edited) => edited.SetChannelValue(channelIndex, index, value));
	}

	/// <summary>
	/// Puts one point, or every point when <paramref name="index"/> is null, on the terrain below or above it, as one
	/// "Snap Spline To Terrain" undo step. Points with no terrain under them stay where they are.
	/// </summary>
	/// <returns>How many points moved.</returns>
	public static int SnapToTerrain(ISceneAuthoringService authoring, EditorScene scene, Entity entity, int? index)
	{
		var world = scene.World;
		if (TryGetSpline(world, entity, out var spline) == false)
		{
			return 0;
		}

		var localToWorld = world.GetComponent<WorldTransform>(entity).LocalToWorld;
		if (Matrix4x4.Invert(localToWorld, out var worldToLocal) == false)
		{
			return 0;
		}

		var first = index ?? 0;
		var last = index ?? spline.PointCount - 1;
		if (first < 0 || last >= spline.PointCount)
		{
			return 0;
		}

		var snapped = new List<(int Index, Vector3 Local)>();
		for (var i = first; i <= last; i++)
		{
			var worldPosition = Vector3.Transform(spline.Points[i], localToWorld);
			if (TrySampleTerrainHeight(world, worldPosition, out var height) == false ||
			    MathF.Abs(height - worldPosition.Y) <= SnapToleranceMeters)
			{
				continue;
			}

			var local = Vector3.Transform(worldPosition with { Y = height }, worldToLocal);
			snapped.Add((i, ConstrainPoint(world, entity, local)));
		}

		if (snapped.Count == 0)
		{
			return 0;
		}

		Edit(authoring, scene, entity, "Snap Spline To Terrain", (ref Spline edited) =>
		{
			var points = (Vector3[])edited.Points.Clone();
			for (var i = 0; i < snapped.Count; i++)
			{
				points[snapped[i].Index] = snapped[i].Local;
			}

			edited.Points = points;
		});

		return snapped.Count;
	}

	/// <summary>The height of the highest terrain surface above or below <paramref name="worldPosition"/>.</summary>
	public static bool TrySampleTerrainHeight(World world, Vector3 worldPosition, out float height)
	{
		height = float.MinValue;
		var found = false;
		foreach (var entry in world.View<TerrainComponent, WorldTransform>())
		{
			if (world.IsEnabled(entry.Entity) == false)
			{
				continue;
			}

			var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(world, entry.Entity);
			if (runtime.EnsureSampling(entry.First) == false ||
			    runtime.TrySampleHeight(entry.Second.LocalToWorld, worldPosition, out var terrainHeight) == false)
			{
				continue;
			}

			height = Math.Max(height, terrainHeight);
			found = true;
		}

		return found;
	}

	private delegate void SplineChange(ref Spline spline);

	private static bool TryGetSpline(World world, Entity entity, out Spline spline)
	{
		if (world.IsAlive(entity) &&
		    world.HasComponent<Spline>(entity) &&
		    world.HasComponent<WorldTransform>(entity))
		{
			spline = world.GetComponent<Spline>(entity);
			return true;
		}

		spline = default;
		return false;
	}

	private static bool Edit(ISceneAuthoringService authoring, EditorScene scene, Entity entity, string description, SplineChange change)
	{
		var world = scene.World;
		var edit = authoring.BeginComponentEdit(scene, [entity], typeof(Spline), description);
		edit.Apply(target => change(ref world.GetComponent<Spline>(target)));

		return edit.Commit();
	}
}
