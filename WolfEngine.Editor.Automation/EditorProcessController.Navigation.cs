using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationNavMeshBakeResult> BakeNavMeshAsync(
		Vector3? boundsMin,
		Vector3? boundsMax,
		float? cellSize,
		float? agentRadius,
		bool saveScene,
		CancellationToken cancellationToken) =>
		GetRunningEditor().BakeNavMeshAsync(boundsMin, boundsMax, cellSize, agentRadius, saveScene, cancellationToken);

	public Task<AutomationNavMeshState> SetNavMeshDebugDrawAsync(bool enabled, float radius, CancellationToken cancellationToken) =>
		GetRunningEditor().SetNavMeshDebugDrawAsync(enabled, radius, cancellationToken);

	public Task<AutomationNavMeshState> GetNavMeshStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetNavMeshStateAsync(cancellationToken);

	public Task<AutomationNavPathResult> FindNavPathAsync(Vector3 start, Vector3 end, CancellationToken cancellationToken) =>
		GetRunningEditor().FindNavPathAsync(start, end, cancellationToken);

	public Task<AutomationNavAgentResult> PlaceNavAgentAsync(
		Vector3 position,
		Guid? entityId,
		bool withCharacterController,
		float speed,
		float angularSpeed,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PlaceNavAgentAsync(position, entityId, withCharacterController, speed, angularSpeed, cancellationToken);

	public Task<AutomationNavAgentResult> MoveNavAgentAsync(
		Vector3 destination,
		float timeoutSeconds,
		float sampleInterval,
		CancellationToken cancellationToken) =>
		GetRunningEditor().MoveNavAgentAsync(destination, timeoutSeconds, sampleInterval, cancellationToken);
}
