using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Logging;

namespace WolfEngine.Editor;

/// <summary>
/// Warns when deleting an entity, or removing its <see cref="SceneEntityTarget"/>, would leave saved
/// <c>SceneEntityRef</c> values pointing at nothing. The edit still happens and can be undone.
/// </summary>
internal interface ISceneEntityTargetGuard
{
	/// <summary>The warnings of the last check, empty when it found no references.</summary>
	IReadOnlyList<string> LastWarnings { get; }

	/// <summary>Checks <paramref name="entities"/>, every entity about to be deleted, before they are destroyed.</summary>
	void CheckDelete(EditorScene scene, IReadOnlyList<Entity> entities);

	/// <summary>Checks a component removal before it happens. Only a <see cref="SceneEntityTarget"/> removal is checked.</summary>
	void CheckRemoveComponent(EditorScene scene, Entity entity, Type componentType);
}

internal sealed class SceneEntityTargetGuard : ISceneEntityTargetGuard
{
	private readonly IEditorProjectService _project;
	private readonly IEditorNotificationService? _notifications;
	private readonly ILogService? _log;
	private List<string> _lastWarnings = [];

	public SceneEntityTargetGuard(
		IEditorProjectService project,
		IEditorNotificationService? notifications = null,
		ILogService? log = null)
	{
		_project = project ?? throw new ArgumentNullException(nameof(project));
		_notifications = notifications;
		_log = log;
	}

	public IReadOnlyList<string> LastWarnings => _lastWarnings;

	public void CheckDelete(EditorScene scene, IReadOnlyList<Entity> entities)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(entities);

		Check(scene, entities, "Deleting");
	}

	public void CheckRemoveComponent(EditorScene scene, Entity entity, Type componentType)
	{
		ArgumentNullException.ThrowIfNull(scene);
		ArgumentNullException.ThrowIfNull(componentType);

		if (componentType != typeof(SceneEntityTarget))
		{
			_lastWarnings = [];
			return;
		}

		Check(scene, [entity], $"Removing the {nameof(SceneEntityTarget)} from");
	}

	private void Check(EditorScene scene, IReadOnlyList<Entity> entities, string action)
	{
		_lastWarnings = [];
		if (scene.World.Tag != WorldTag.Authoring)
		{
			return;
		}

		var targets = EditorSceneEntityTargets.GetTargets(scene, entities);
		if (targets.Count == 0)
		{
			return;
		}

		var ids = targets.Select(target => target.Id).ToHashSet();
		var references = SceneEntityReferenceScanner.FindReferencesTo(_project, ids);
		if (references.Count == 0)
		{
			return;
		}

		var warnings = new List<string>();
		for (var i = 0; i < targets.Count; i++)
		{
			var (id, name) = targets[i];
			var uses = references.Where(reference => reference.Reference.Target == id).ToList();
			if (uses.Count == 0)
			{
				continue;
			}

			var sources = string.Join(
				", ",
				uses.Select(use => string.IsNullOrEmpty(use.OwnerName)
					? $"{use.SourcePath} ({use.Path})"
					: $"{use.OwnerName} in {use.SourcePath} ({use.Path})"));
			var label = string.IsNullOrEmpty(name) ? id.ToString("D") : $"'{name}'";
			warnings.Add(
				$"{action} {label} breaks {uses.Count} scene entity reference{(uses.Count == 1 ? string.Empty : "s")}: {sources}.");
		}

		_lastWarnings = warnings;
		for (var i = 0; i < warnings.Count; i++)
		{
			_log?.Warning(warnings[i]);
			_notifications?.ReportError(warnings[i]);
		}
	}
}
