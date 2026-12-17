using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Physics;

namespace WolfEngine.Editor;

/// <summary>Draws the selected entity's box collider.</summary>
internal sealed class BoxColliderGizmoDrawer : IOnDrawGizmos
{
	private readonly IGizmoLineRenderer _lineRenderer;

	public BoxColliderGizmoDrawer(IGizmoLineRenderer lineRenderer)
	{
		_lineRenderer = lineRenderer ?? throw new ArgumentNullException(nameof(lineRenderer));
	}

	public void OnDrawGizmos(World world)
	{
		if (EditorGui.HasSelectedEntity == false)
		{
			return;
		}

		foreach (var entry in world.View<BoxCollider>())
		{
			if (entry.Entity != EditorGui.SelectedEntity ||
			    world.HasComponent<WorldTransform>(entry.Entity) == false)
			{
				continue;
			}

			ColliderGizmos.DrawBox(
				_lineRenderer,
				world.GetComponent<WorldTransform>(entry.Entity).LocalToWorld,
				entry.First,
				ColliderGizmos.ColliderColor);
		}
	}

	public WorldTag GetTag() => WorldTag.Authoring;
}
