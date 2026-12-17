using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Physics;

namespace WolfEngine.Editor;

/// <summary>Draws the selected entity's sphere collider.</summary>
internal sealed class SphereColliderGizmoDrawer : IOnDrawGizmos
{
	private readonly IGizmoLineRenderer _lineRenderer;

	public SphereColliderGizmoDrawer(IGizmoLineRenderer lineRenderer)
	{
		_lineRenderer = lineRenderer ?? throw new ArgumentNullException(nameof(lineRenderer));
	}

	public void OnDrawGizmos(World world)
	{
		if (EditorGui.HasSelectedEntity == false)
		{
			return;
		}

		foreach (var entry in world.View<SphereCollider>())
		{
			if (entry.Entity != EditorGui.SelectedEntity ||
			    world.HasComponent<WorldTransform>(entry.Entity) == false)
			{
				continue;
			}

			ColliderGizmos.DrawSphere(
				_lineRenderer,
				world.GetComponent<WorldTransform>(entry.Entity).LocalToWorld,
				entry.First,
				ColliderGizmos.ColliderColor);
		}
	}

	public WorldTag GetTag() => WorldTag.Authoring;
}
