using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "new_scene"), Description("Replace the authoring scene with a new, empty, unsaved scene, the way File > New Scene does. Refused during Play mode or while the open scene has unsaved changes; save it first. Save the new scene with save_scene and a scenePath.")]
	public Task<SceneSaveResult> NewScene(CancellationToken cancellationToken = default) =>
		_controller.NewSceneAsync(cancellationToken);

	[McpServerTool(Name = "list_scene_entity_targets"), Description("List the SceneEntityTarget entities of one scene, or of every scene in the project, from each scene's target table: id, cell, name and world pose, read from the authored files (the open scene from memory) without loading the scenes.")]
	public Task<IReadOnlyList<AutomationSceneEntityTargetResult>> ListSceneEntityTargets(
		[Description("Project-relative .scene.json path. Omit for every scene.")] string? scenePath = null,
		CancellationToken cancellationToken = default) =>
		_controller.ListSceneEntityTargetsAsync(scenePath, cancellationToken);

	[McpServerTool(Name = "set_scene_entity_ref"), Description("Set a SceneEntityRef field of a component on an authoring-scene entity to a target in any scene, as one undo step, the way the inspector's picker does. Omit scenePath and targetEntityId to clear it. The scene is not saved.")]
	public Task<string> SetSceneEntityRef(
		[Description("Persistent GUID of the entity holding the field.")] string entityId,
		[Description("Component type name or full type name, such as 'DungeonDoor'.")] string componentType,
		[Description("Field name, such as 'Exit'.")] string field,
		[Description("Project-relative .scene.json path of the target's scene.")] string? scenePath = null,
		[Description("Persistent GUID of the target entity, which has a SceneEntityTarget.")] string? targetEntityId = null,
		CancellationToken cancellationToken = default) =>
		_controller.SetSceneEntityRefAsync(
			Guid.Parse(entityId),
			componentType,
			field,
			scenePath,
			string.IsNullOrWhiteSpace(targetEntityId) ? null : Guid.Parse(targetEntityId),
			cancellationToken);

	[McpServerTool(Name = "validate_scene_entity_refs"), Description("Scan the project's saved scenes, prefabs and data assets for SceneEntityRef values and list those whose scene or target is missing.")]
	public Task<AutomationSceneEntityRefValidationResult> ValidateSceneEntityRefs(CancellationToken cancellationToken = default) =>
		_controller.ValidateSceneEntityRefsAsync(cancellationToken);

	[McpServerTool(Name = "follow_scene_entity_ref"), Description("In Play mode, follow a SceneEntityRef on an entity's component the way a door does: look the target up in its scene's target table, load its scene through the gameplay scene-load service when it isn't running, and resolve the reference in the new world. Reports whether it resolved before and after the load, and the table and entity positions.")]
	public Task<AutomationFollowSceneEntityRefResult> FollowSceneEntityRef(
		[Description("Persistent GUID of the Play-mode entity holding the reference, such as a door.")] string entityId,
		[Description("Optional component type name; the first SceneEntityRef field found is used when omitted.")] string? componentType = null,
		[Description("Optional field name.")] string? field = null,
		CancellationToken cancellationToken = default) =>
		_controller.FollowSceneEntityRefAsync(Guid.Parse(entityId), componentType, field, cancellationToken);
}
