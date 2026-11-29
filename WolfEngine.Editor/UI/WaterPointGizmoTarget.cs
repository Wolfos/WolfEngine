using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Lets the transform gizmo move one point of a <see cref="WaterBody"/>. A drag is one "Move Water Point" undo step.
/// A lake's outline is flat at the entity's height, so only a river point moves up and down.
/// </summary>
internal sealed class WaterPointGizmoTarget : ITransformGizmoTarget
{
	private readonly EditorScene _scene;
	private readonly Entity _entity;
	private readonly int _pointIndex;
	private readonly ISceneAuthoringService _sceneAuthoring;
	private ISceneComponentEdit? _edit;

	public WaterPointGizmoTarget(EditorScene scene, Entity entity, int pointIndex, ISceneAuthoringService sceneAuthoring)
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
		ref var body = ref world.GetComponent<WaterBody>(_entity);
		var localToWorld = world.GetComponent<WorldTransform>(_entity).LocalToWorld;
		var position = Vector3.Transform(GetLocalPosition(body, _pointIndex), localToWorld);

		return new TransformGizmoTargetState(position, Quaternion.Identity, Vector3.One);
	}

	/// <summary>
	/// The edit keeps the component as it was, and that holds the old points array, so the drag moves a copy of it
	/// and undo still has the points from before.
	/// </summary>
	public void BeginEdit()
	{
		_edit = _sceneAuthoring.BeginComponentEdit(_scene, [_entity], typeof(WaterBody), "Move Water Point");
		var world = _scene.World;
		_edit.Apply(entity =>
		{
			ref var body = ref world.GetComponent<WaterBody>(entity);
			body.Points = (WaterBodyPoint[])body.Points.Clone();
		});
	}

	public void SetWorldPosition(int index, Vector3 worldPosition)
	{
		var world = _scene.World;
		if (_edit is null ||
		    Matrix4x4.Invert(world.GetComponent<WorldTransform>(_entity).LocalToWorld, out var worldToLocal) == false)
		{
			return;
		}

		_edit.Apply(entity =>
		{
			ref var body = ref world.GetComponent<WaterBody>(entity);
			if (_pointIndex >= body.Points.Length)
			{
				return;
			}

			var local = Vector3.Transform(worldPosition, worldToLocal);
			if (body.Kind == WaterBodyKind.Lake)
			{
				local.Y = 0.0f;
			}

			body.Points[_pointIndex].Position = local;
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

	internal static Vector3 GetLocalPosition(in WaterBody body, int index)
	{
		var position = body.Points[index].Position;

		return body.Kind == WaterBodyKind.Lake ? position with { Y = 0.0f } : position;
	}
}
