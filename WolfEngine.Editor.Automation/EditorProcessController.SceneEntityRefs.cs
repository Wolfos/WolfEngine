namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<SceneSaveResult> NewSceneAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().NewSceneAsync(cancellationToken);

	public Task<IReadOnlyList<AutomationSceneEntityTargetResult>> ListSceneEntityTargetsAsync(
		string? scenePath,
		CancellationToken cancellationToken) =>
		GetRunningEditor().ListSceneEntityTargetsAsync(scenePath, cancellationToken);

	public Task<string> SetSceneEntityRefAsync(
		Guid entityId,
		string componentType,
		string field,
		string? scenePath,
		Guid? targetEntityId,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetSceneEntityRefAsync(entityId, componentType, field, scenePath, targetEntityId, cancellationToken);

	public Task<AutomationSceneEntityRefValidationResult> ValidateSceneEntityRefsAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().ValidateSceneEntityRefsAsync(cancellationToken);

	public Task<AutomationFollowSceneEntityRefResult> FollowSceneEntityRefAsync(
		Guid entityId,
		string? componentType,
		string? field,
		CancellationToken cancellationToken) =>
		GetRunningEditor().FollowSceneEntityRefAsync(entityId, componentType, field, cancellationToken);
}
