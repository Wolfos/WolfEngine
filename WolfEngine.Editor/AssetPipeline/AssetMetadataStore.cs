using System.Text.Json;

namespace WolfEngine.AssetPipeline;

/// <summary>Where an asset source's <c>.meta</c> file is: beside the source, with <c>.meta</c> appended to its name.</summary>
public static class AssetFileExtensions
{
	public static string GetMetaPath(string absoluteSourcePath) => absoluteSourcePath + ".meta";

	public static string GetRelativeMetaPath(string relativeSourcePath) => relativeSourcePath + ".meta";
}

/// <summary>Reads and writes the <c>.meta</c> files that give asset sources their ids, importer and import settings.</summary>
public interface IAssetMetadataStore
{
	AssetSourceMetaFile Load(string absoluteMetaPath);
	void Save(string absoluteMetaPath, AssetSourceMetaFile metadata);
}

/// <summary>
/// Reads and writes <c>.meta</c> files as JSON. A save writes through a temporary file, so a crash never leaves a
/// truncated <c>.meta</c>.
/// </summary>
internal sealed class AssetMetadataStore : IAssetMetadataStore
{
	public AssetSourceMetaFile Load(string absoluteMetaPath)
	{
		if (string.IsNullOrWhiteSpace(absoluteMetaPath))
		{
			throw new ArgumentException("Meta path cannot be null or empty.", nameof(absoluteMetaPath));
		}

		var json = File.ReadAllText(absoluteMetaPath);
		var metadata = JsonSerializer.Deserialize<AssetSourceMetaFile>(json, AssetJson.SerializerOptions)
		               ?? throw new InvalidOperationException($"Failed to deserialize asset metadata '{absoluteMetaPath}'.");
		if (metadata.Version != AssetSourceMetaFile.CurrentVersion)
		{
			throw new InvalidOperationException(
				$"Unsupported asset metadata version {metadata.Version}. Expected {AssetSourceMetaFile.CurrentVersion}.");
		}

		metadata.SubAssets ??= new List<AssetSubAssetManifestEntry>();
		NormalizeLegacyImportSettings(metadata);
		return metadata;
	}

	public void Save(string absoluteMetaPath, AssetSourceMetaFile metadata)
	{
		if (string.IsNullOrWhiteSpace(absoluteMetaPath))
		{
			throw new ArgumentException("Meta path cannot be null or empty.", nameof(absoluteMetaPath));
		}

		ArgumentNullException.ThrowIfNull(metadata);
		metadata.Version = AssetSourceMetaFile.CurrentVersion;
		metadata.SubAssets ??= new List<AssetSubAssetManifestEntry>();
		NormalizeLegacyImportSettings(metadata);
		metadata.ExtensionData = null;
		WriteJsonAtomically(absoluteMetaPath, metadata);
	}

	private static void NormalizeLegacyImportSettings(AssetSourceMetaFile metadata)
	{
		if (string.Equals(metadata.ImporterId, AssetImporterIds.Texture, StringComparison.Ordinal) &&
		    metadata.ExtensionData is not null &&
		    metadata.ExtensionData.TryGetValue("TextureImportSettings", out var legacySettingsJson) &&
		    (string.IsNullOrWhiteSpace(metadata.ImportSettingsJson) ||
		     string.Equals(metadata.ImportSettingsJson, "{}", StringComparison.Ordinal)))
		{
			var legacySettings = legacySettingsJson.Deserialize<TextureImportSettings>(AssetJson.SerializerOptions);
			if (legacySettings is not null)
			{
				metadata.SetImportSettings(legacySettings);
			}
		}
	}

	private static void WriteJsonAtomically<T>(string path, T value)
	{
		var directory = Path.GetDirectoryName(path);
		if (string.IsNullOrWhiteSpace(directory) == false)
		{
			Directory.CreateDirectory(directory);
		}

		var tempPath = path + ".tmp";
		var json = JsonSerializer.Serialize(value, AssetJson.SerializerOptions);
		File.WriteAllText(tempPath, json);
		File.Move(tempPath, path, true);
	}
}
