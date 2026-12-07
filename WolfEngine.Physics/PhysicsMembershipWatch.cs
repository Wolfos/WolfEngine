using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// Tells when the components that decide which entities have a body, and with which collider and filter, were added,
/// removed, enabled or disabled, by the move counters of their pools.
/// </summary>
internal sealed class PhysicsMembershipWatch
{
	private readonly PoolVersion?[] _cells = new PoolVersion?[7];
	private readonly int[] _values = new int[7];

	/// <summary>Whether anything changed since the last call. True the first time.</summary>
	public bool Update(World world)
	{
		var changed = Update(0, world.GetPool<TerrainComponent>().VersionCell);
		changed |= Update(1, world.GetPool<BoxCollider>().VersionCell);
		changed |= Update(2, world.GetPool<SphereCollider>().VersionCell);
		changed |= Update(3, world.GetPool<CapsuleCollider>().VersionCell);
		changed |= Update(4, world.GetPool<MeshCollider>().VersionCell);
		changed |= Update(5, world.GetPool<CollisionFilter>().VersionCell);
		changed |= Update(6, world.GetPool<Vehicle>().VersionCell);

		return changed;
	}

	private bool Update(int index, PoolVersion cell)
	{
		if (ReferenceEquals(_cells[index], cell) && _values[index] == cell.Value) return false;

		_cells[index] = cell;
		_values[index] = cell.Value;

		return true;
	}
}
