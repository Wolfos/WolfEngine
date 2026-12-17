using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Physics;

namespace WolfEngine.Editor;

/// <summary>Draws the selected entity's capsule collider.</summary>
internal sealed class CapsuleColliderGizmoDrawer : IOnDrawGizmos
{
	private readonly IGizmoLineRenderer _lineRenderer;

	public CapsuleColliderGizmoDrawer(IGizmoLineRenderer lineRenderer)
	{
		_lineRenderer = lineRenderer ?? throw new ArgumentNullException(nameof(lineRenderer));
	}

	public void OnDrawGizmos(World world)
	{
		if (EditorGui.HasSelectedEntity == false)
		{
			return;
		}

		foreach (var entry in world.View<CapsuleCollider>())
		{
			if (entry.Entity != EditorGui.SelectedEntity ||
			    world.HasComponent<WorldTransform>(entry.Entity) == false)
			{
				continue;
			}

			ColliderGizmos.DrawCapsule(
				_lineRenderer,
				world.GetComponent<WorldTransform>(entry.Entity).LocalToWorld,
				entry.First,
				ColliderGizmos.ColliderColor);
		}
	}

	public WorldTag GetTag() => WorldTag.Authoring;
}
