using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<PhysicsObserverResult> SetPhysicsObserverAsync(Vector3 position, float radius, CancellationToken cancellationToken) =>
		GetRunningEditor().SetPhysicsObserverAsync(position, radius, cancellationToken);

	public Task<PhysicsCapsuleCastResult> CastCapsuleAsync(
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		float radius,
		float halfHeight,
		CancellationToken cancellationToken) =>
		GetRunningEditor().CastCapsuleAsync(origin, direction, maxDistance, radius, halfHeight, cancellationToken);

	public Task<FoliageCollisionStateResult> GetFoliageCollisionStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetFoliageCollisionStateAsync(cancellationToken);
}
