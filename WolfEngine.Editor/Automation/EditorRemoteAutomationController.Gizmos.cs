namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorRemoteAutomationController
{
	private readonly PhysicsColliderGizmoOverlay _colliderGizmoOverlay;

	/// <summary>
	/// Changes the scene view's Gizmos menu options. Like the menu, this changes the editor preferences, which are saved
	/// when the editor closes.
	/// </summary>
	public Task<string> SetGizmosAsync(
		bool? entityIcons,
		bool? allColliders,
		bool? gameplay,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (entityIcons.HasValue)
			{
				EditorPreferences.SetShowEntityIconGizmos(entityIcons.Value);
			}

			if (allColliders.HasValue)
			{
				EditorPreferences.SetShowAllColliderGizmos(allColliders.Value);
			}

			if (gameplay.HasValue)
			{
				EditorPreferences.SetShowGameplayGizmos(gameplay.Value);
			}

			return $"Entity icons: {EditorPreferences.GetShowEntityIconGizmos()}, " +
			       $"all physics colliders: {EditorPreferences.GetShowAllColliderGizmos()}, " +
			       $"gameplay: {EditorPreferences.GetShowGameplayGizmos()}. " +
			       $"Colliders drawn in the last frame: {_colliderGizmoOverlay.LastColliderCount}.";
		}, cancellationToken);
}
