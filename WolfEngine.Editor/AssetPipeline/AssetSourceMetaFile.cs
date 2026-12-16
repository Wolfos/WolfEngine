using System.Text.Json;
using System.Text.Json.Serialization;

namespace WolfEngine.AssetPipeline;

/// <summary>
/// An asset source's <c>.meta</c> file: the source's id, the importer that imports it with its settings, and the ids of
/// the assets it produces, which references to them keep across reimports.
/// </summary>
public sealed class AssetSourceMetaFile
{
	public const int CurrentVersion = 1;

	public int Version { get; set; } = CurrentVersion;
	public Guid SourceId { get; set; }
	public string ImporterId { get; set; } = string.Empty;
	public int ImporterVersion { get; set; } = 1;
	public string ImportSettingsJson { get; set; } = "{}";
	public List<AssetSubAssetManifestEntry> SubAssets { get; set; } = new();
	[JsonExtensionData]
	public Dictionary<string, JsonElement>? ExtensionData { get; set; }

	public bool TryGetImportSettings<T>(out T settings)
	{
		if (string.IsNullOrWhiteSpace(ImportSettingsJson) || string.Equals(ImportSettingsJson, "{}", StringComparison.Ordinal))
		{
			settings = default!;
			return false;
		}

		try
		{
			settings = AssetPipelineSerialization.Deserialize<T>(ImportSettingsJson);
			return settings is not null;
		}
		catch (JsonException)
		{
			settings = default!;
			return false;
		}
	}

	public T GetImportSettingsOrDefault<T>(Func<T> createDefault)
	{
		ArgumentNullException.ThrowIfNull(createDefault);
		if (TryGetImportSettings<T>(out var settings))
		{
			return settings;
		}

		settings = createDefault();
		SetImportSettings(settings);
		return settings;
	}

	public void SetImportSettings<T>(T settings)
	{
		ArgumentNullException.ThrowIfNull(settings);
		ImportSettingsJson = AssetPipelineSerialization.Serialize(settings);
	}
}

/// <summary>One asset a source produces, keyed within the source so a reimport gives it the same <see cref="NodeId"/>.</summary>
public sealed class AssetSubAssetManifestEntry
{
	public string Key { get; set; } = string.Empty;
	public Guid NodeId { get; set; }
	public AssetType Type { get; set; }
	public string Name { get; set; } = string.Empty;
}
