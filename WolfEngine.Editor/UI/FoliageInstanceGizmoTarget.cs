using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Lets the transform gizmo move, turn and scale one placed foliage instance. A drag is one "Transform Foliage" undo
/// step, and the selection follows the instance when the drag takes it into another cell.
/// </summary>
internal sealed class FoliageInstanceGizmoTarget : ITransformGizmoTarget
{
	private readonly FoliageInstanceSelection _selection;
	private readonly FoliageAuthoringService _authoring;
	private readonly Matrix4x4 _terrainLocalToWorld;
	private readonly Quaternion _terrainRotation;
	private FoliageInstanceEdit? _edit;
	private FoliageInstance _pending;

	public FoliageInstanceGizmoTarget(FoliageInstanceSelection selection, FoliageAuthoringService authoring)
	{
		_selection = selection ?? throw new ArgumentNullException(nameof(selection));
		_authoring = authoring ?? throw new ArgumentNullException(nameof(authoring));
		_terrainLocalToWorld = selection.TerrainLocalToWorld;
		_terrainRotation = Matrix4x4.Decompose(_terrainLocalToWorld, out _, out var rotation, out _)
			? TransformGizmo.NormalizeOrIdentity(rotation)
			: Quaternion.Identity;
		_pending = selection.Instance;
	}

	public int Count => 1;

	public TransformGizmoTargetState GetState(int index)
	{
		return new TransformGizmoTargetState(
			Vector3.Transform(_pending.Position, _terrainLocalToWorld),
			TransformGizmo.NormalizeOrIdentity(_terrainRotation * _pending.Rotation),
			_pending.Scale);
	}

	public void BeginEdit()
	{
		_edit = _authoring.BeginInstanceEdit(_selection, "Transform Foliage");
	}

	public void SetWorldPosition(int index, Vector3 worldPosition)
	{
		if (Matrix4x4.Invert(_terrainLocalToWorld, out var worldToLocal))
		{
			_pending = _pending with { Position = Vector3.Transform(worldPosition, worldToLocal) };
		}
	}

	public void SetWorldRotation(int index, Quaternion worldRotation)
	{
		_pending = _pending with { Rotation = Quaternion.Conjugate(_terrainRotation) * worldRotation };
	}

	/// <summary>
	/// An instance has one width for X and Z, so whichever of the two the drag moved further sets it.
	/// </summary>
	public void SetLocalScale(int index, Vector3 localScale)
	{
		var width = _selection.Instance.WidthScale;
		_pending = _pending with
		{
			HeightScale = localScale.Y,
			WidthScale = MathF.Abs(localScale.X - width) >= MathF.Abs(localScale.Z - width)
				? localScale.X
				: localScale.Z
		};
	}

	public void OnTransformsChanged()
	{
		if (_edit is null || _edit.Apply(_pending) == false) return;

		Reselect();
	}

	/// <summary>
	/// An abandoned drag still commits, as an entity's does: the instance stays where the drag left it, so that move must
	/// be undoable.
	/// </summary>
	public void EndEdit(bool commit)
	{
		var edit = _edit;
		_edit = null;
		if (edit is null) return;

		edit.Commit();
	}

	private void Reselect()
	{
		if (FoliageInstanceSelection.TryCreate(_selection.Scene, _selection.Terrain, _edit!.Id, out var current))
		{
			EditorGui.SelectFoliageInstance(current);
		}
	}
}
