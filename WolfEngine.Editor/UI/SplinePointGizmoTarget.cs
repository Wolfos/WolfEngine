using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Lets the transform gizmo move one point of a <see cref="Spline"/>. A drag is one "Move Spline Point" undo step.
/// Components reading the spline may constrain where the point goes; a lake keeps its outline flat, for example.
/// </summary>
internal sealed class SplinePointGizmoTarget : ITransformGizmoTarget
{
	private readonly EditorScene _scene;
	private readonly Entity _entity;
	private readonly int _pointIndex;
	private readonly ISceneAuthoringService _sceneAuthoring;
	private ISceneComponentEdit? _edit;

	public SplinePointGizmoTarget(EditorScene scene, Entity entity, int pointIndex, ISceneAuthoringService sceneAuthoring)
	{
		_scene = scene ?? throw new ArgumentNullException(nameof(scene));
		_entity = entity;
		_pointIndex = pointIndex;
		_sceneAuthoring = sceneAuthoring ?? throw new ArgumentNullException(nameof(sceneAuthoring));
	}

	public int Count => 1;

	public TransformGizmoTargetState GetState(int index)
	{
		var world = _scene.World;
		var spline = world.GetComponent<Spline>(_entity);
		var localToWorld = world.GetComponent<WorldTransform>(_entity).LocalToWorld;
		var local = SplineEditing.ConstrainPoint(world, _entity, spline.Points[_pointIndex]);

		return new TransformGizmoTargetState(Vector3.Transform(local, localToWorld), Quaternion.Identity, Vector3.One);
	}

	public void BeginEdit()
	{
		_edit = _sceneAuthoring.BeginComponentEdit(_scene, [_entity], typeof(Spline), "Move Spline Point");
	}

	/// <summary>
	/// Each move replaces the points array rather than writing into it, so the copy the edit keeps for undo still has
	/// the points from before the drag.
	/// </summary>
	public void SetWorldPosition(int index, Vector3 worldPosition)
	{
		var world = _scene.World;
		if (_edit is null ||
		    Matrix4x4.Invert(world.GetComponent<WorldTransform>(_entity).LocalToWorld, out var worldToLocal) == false)
		{
			return;
		}

		var local = SplineEditing.ConstrainPoint(world, _entity, Vector3.Transform(worldPosition, worldToLocal));
		_edit.Apply(entity =>
		{
			ref var spline = ref world.GetComponent<Spline>(entity);
			if (_pointIndex < spline.PointCount)
			{
				spline.SetPoint(_pointIndex, local);
			}
		});
	}

	public void SetWorldRotation(int index, Quaternion worldRotation)
	{
	}

	public void SetLocalScale(int index, Vector3 localScale)
	{
	}

	public void OnTransformsChanged()
	{
	}

	public void EndEdit(bool commit)
	{
		var edit = _edit;
		_edit = null;
		edit?.Commit();
	}
}
