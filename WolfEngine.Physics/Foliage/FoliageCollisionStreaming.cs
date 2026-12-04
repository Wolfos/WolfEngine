using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// Creates static bodies for placed foliage near physics observers and removes them as the observers move away. See
/// docs/foliage.md.
/// </summary>
internal static class FoliageCollisionStreaming
{
	/// <summary>Brings the foliage bodies up to date with the observers. Runs once per physics step, before the step.</summary>
	public static void Update(World world, PhysicsWorldState state)
	{
	}
}

/// <summary>A physics world's foliage bodies.</summary>
internal sealed class FoliageCollisionWorldState
{
	/// <summary>Removes every foliage body. Called while the physics system still exists.</summary>
	public void Dispose(PhysicsWorldState state)
	{
	}
}
