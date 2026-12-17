using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Impostors;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// Replaces the impostor levels Unity packs bake with Amplify Impostors or The Visual Engine, whose shaders have no
/// WolfEngine conversion and import as plain white cards, by WolfEngine impostors baked from the converted prefab's
/// own level-0 renderers. The renderer's entity keeps its id and level range; the bake keeps the Unity impostor's
/// frame count and projection. See docs/impostors.md.
/// </summary>
/// <remarks>
/// The impostor's assets keep their ids the way the import's own do (<see cref="UnityImportIds"/>): a re-import with
/// <see cref="UnitySceneImportRequest.Replace"/> has deleted their sources but kept their meta files, so the bake writes
/// them again under the same ids, and a fresh target folder gets ids derived from the paths. A bake that fails leaves
/// its meta files without sources, which the re-import then deletes as stale.
/// </remarks>
internal static class UnityImpostorConversion
{
	/// <summary>
	/// Half the width Amplify bakes its pack impostors at (4096), with three atlases instead of four and the ORM atlas at
	/// half this again: about 12.6 MB per type with mips, a seventh of the Unity impostor's.
	/// </summary>
	public const int AtlasResolution = 2048;

	public static void Convert(
		IEditorProjectService projectService,
		UnityImportSession session,
		UnityPrefabExport prefab,
		UnityConvertedPrefab converted)
	{
		for (var node = 0; node < prefab.Nodes.Count && node < converted.NodeEntityIds.Count; node++)
		{
			var entityId = converted.NodeEntityIds[node];
			if (entityId == Guid.Empty || prefab.Nodes[node].Renderer is not { Enabled: true } renderer)
			{
				continue;
			}

			var impostorMaterial = renderer.Materials
				.Select(key => session.Export.Materials.FirstOrDefault(material => material.Key == key))
				.FirstOrDefault(IsUnityImpostor);
			if (impostorMaterial is null)
			{
				continue;
			}

			if (projectService.TryGetAsset(converted.PrefabId, out var prefabEntry) == false)
			{
				session.Warnings.Add($"Prefab '{prefab.Path}' was not found after saving; its Unity impostor was kept as a card.");
				return;
			}

			var options = new ImpostorBakeOptions
			{
				FramesPerSide = GetFramesPerSide(impostorMaterial),
				AtlasResolution = AtlasResolution,
				Projection = GetProjection(impostorMaterial),
				ReplaceEntityId = entityId
			};
			try
			{
				var service = new ImpostorBakeService(projectService, new AssetMetadataStore(), new MaterialAssetStore());
				var report = service.BakePrefab(prefabEntry.RelativeSourcePath, options);
				foreach (var warning in report.Warnings)
				{
					session.Warnings.Add($"Impostor of '{prefab.Path}': {warning}");
				}

				session.Approximate("Unity impostor rebaked as a WolfEngine impostor");
			}
			catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
			{
				session.Warnings.Add($"Prefab '{prefab.Path}': its Unity impostor could not be rebaked ({exception.Message}); it stays a card.");
			}

			return;
		}
	}

	/// <summary>Amplify Impostors' own shaders, and The Visual Engine's impostor shaders built on them.</summary>
	public static bool IsUnityImpostor(UnityMaterialExport? material)
	{
		return material?.Shader is { } shader && shader.Contains("Impostor", StringComparison.OrdinalIgnoreCase);
	}

	private static int GetFramesPerSide(UnityMaterialExport material)
	{
		var frames = material.Floats.TryGetValue("_AI_Frames", out var value) ? (int)MathF.Round(value) : 12;

		return Math.Clamp(frames, ImpostorShading.MinFramesPerSide, ImpostorShading.MaxFramesPerSide);
	}

	/// <summary>Amplify's hemi-octahedral impostors set <c>_HEMI_ON</c>; its octahedral and spherical ones cover every side.</summary>
	private static ImpostorProjection GetProjection(UnityMaterialExport material)
	{
		var hemisphere = material.Keywords.Contains("_HEMI_ON") ||
		                 (material.Shader?.Contains("/Hemi", StringComparison.OrdinalIgnoreCase) ?? false);

		return hemisphere ? ImpostorProjection.Hemisphere : ImpostorProjection.Sphere;
	}
}
