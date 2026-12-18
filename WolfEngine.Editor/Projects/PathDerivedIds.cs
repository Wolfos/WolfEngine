using System.Security.Cryptography;
using System.Text;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

/// <summary>
/// Ids that depend only on an asset's project path, so a tool that writes an asset into an empty folder writes the same
/// ids every time instead of new random ones.
/// </summary>
/// <remarks>
/// An asset keeps the ids of the meta file already beside it; only an asset without one gets ids derived from its path.
/// </remarks>
internal static class PathDerivedIds
{
	private const string Namespace = "WolfEngine:PathDerivedIds";

	/// <summary>An id that depends only on <paramref name="scope"/> and <paramref name="key"/>.</summary>
	public static Guid Derive(string scope, string key)
	{
		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{Namespace}\n{scope}\n{key}"));
		var id = bytes.AsSpan(0, 16).ToArray();

		// Mark it as a name-based (version 5 style) RFC 4122 id, so it can't be mistaken for a random one.
		id[7] = (byte)((id[7] & 0x0F) | 0x50);
		id[8] = (byte)((id[8] & 0x3F) | 0x80);

		return new Guid(id);
	}

	/// <summary>
	/// The meta file for a single-asset source at <paramref name="relativePath"/>: the source and main node ids of the meta
	/// file already there, or ids derived from the path.
	/// </summary>
	public static AssetSourceMetaFile CreateMetadata(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		string relativePath,
		string importerId,
		AssetType type,
		string name)
	{
		var metaPath = AssetFileExtensions.GetMetaPath(projectService.GetAbsolutePath(relativePath));
		var sourceId = Guid.Empty;
		var nodeId = Guid.Empty;
		if (File.Exists(metaPath))
		{
			var existing = metadataStore.Load(metaPath);
			sourceId = existing.SourceId;
			nodeId = existing.SubAssets.FirstOrDefault(subAsset => subAsset.Key == "main")?.NodeId ?? Guid.Empty;
		}

		var normalized = relativePath.Replace('\\', '/');
		if (sourceId == Guid.Empty)
		{
			sourceId = Derive(normalized, "source");
		}

		if (nodeId == Guid.Empty)
		{
			nodeId = Derive(normalized, "main");
		}

		return new AssetSourceMetaFile
		{
			SourceId = sourceId,
			ImporterId = importerId,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = nodeId,
					Type = type,
					Name = name
				}
			]
		};
	}
}
