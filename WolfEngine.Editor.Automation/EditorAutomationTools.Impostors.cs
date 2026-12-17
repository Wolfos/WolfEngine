using System.ComponentModel;
using ModelContextProtocol.Server;
using WolfEngine.Editor.Impostors;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "bake_impostor"), Description("Bake a prefab's octahedral impostor and make it the prefab's last level of detail, saving the prefab, an Impostor material and three atlases in an Impostors folder beside it. The entity already drawing an impostor is reused, or replace_entity_id names one (such as an imported billboard), or a level is added. Baking again keeps every id. Returns the level, bounds, coverage and bake time. See docs/impostors.md.")]
	public Task<ImpostorBakeReport> BakeImpostor(
		[Description("Project-relative path of the prefab, such as 'Assets/Prefabs/Beech.prefab.json'.")] string prefabPath,
		[Description("Frames along each side of the atlas, 2 to 32.")] int framesPerSide = 12,
		[Description("Width of the albedo and normal-and-depth atlases in texels; the ORM atlas is half as wide.")] int atlasResolution = 1024,
		[Description("'Hemisphere' for objects never seen from below, such as trees, or 'Sphere'.")] string projection = "Hemisphere",
		[Description("Persistent id of the prefab entity to make the impostor level; omit to reuse or add one.")] string? replaceEntityId = null,
		CancellationToken cancellationToken = default) =>
		_controller.BakeImpostorAsync(
			prefabPath,
			new ImpostorBakeOptions
			{
				FramesPerSide = framesPerSide,
				AtlasResolution = atlasResolution,
				Projection = Enum.Parse<ImpostorProjection>(projection, ignoreCase: true),
				ReplaceEntityId = string.IsNullOrWhiteSpace(replaceEntityId) ? Guid.Empty : Guid.Parse(replaceEntityId)
			},
			cancellationToken);
}
