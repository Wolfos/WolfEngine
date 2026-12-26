using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

public enum NavMeshObstacleShape
{
	/// <summary>A box turned with the entity about the vertical axis.</summary>
	Box,

	/// <summary>An upright cylinder.</summary>
	Cylinder
}

/// <summary>
/// Cuts a hole in the navmesh while it is enabled, for something that blocks paths and may move: a door, a cart, a
/// barricade. The tiles it touches are rebuilt from the baked tile-cache layers,
/// and again when it moves or turns past <see cref="MoveThreshold"/>. Its own colliders are left out of the bake.
/// </summary>
public struct NavMeshObstacle : IEntityComponent
{
	public NavMeshObstacleShape Shape;

	/// <summary>The centre relative to the entity, in the entity's space.</summary>
	[Unit("m")]
	public Vector3 Center;

	/// <summary>For a box, its full size along the entity's axes, scaled with the entity.</summary>
	[Unit("m")]
	public Vector3 Size;

	/// <summary>For a cylinder, its radius in metres.</summary>
	[Unit("m")]
	public float Radius;

	/// <summary>For a cylinder, its height in metres.</summary>
	[Unit("m")]
	public float Height;

	/// <summary>How far, in metres, it moves (or how far a box's corner swings) before the navmesh is cut again.</summary>
	[Unit("m")]
	public float MoveThreshold;

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Shape = NavMeshObstacleShape.Box;
		Center = new Vector3(0.0f, 0.5f, 0.0f);
		Size = Vector3.One;
		Radius = 0.5f;
		Height = 2.0f;
		MoveThreshold = 0.1f;
	}

	public static NavMeshObstacle CreateDefault()
	{
		var obstacle = new NavMeshObstacle();
		obstacle.ApplyDefaultValues(null!, new Entity());

		return obstacle;
	}
}
