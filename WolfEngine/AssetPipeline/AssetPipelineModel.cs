using System.Text.Json;
using System.Text.Json.Serialization;

namespace WolfEngine.AssetPipeline;

internal static class AssetPipelinePaths
{
	public const string AssetsFolderName = "Assets";
	public const string LibraryFolderName = "Library";
	public const string ImportedFolderName = "Imported";
	public const string ArtifactsFolderName = "Artifacts";
	public const string SqliteFileName = "AssetPipeline.sqlite";

	public static string GetAssetsPath(string projectRootPath) => Path.Combine(projectRootPath, AssetsFolderName);
	public static string GetLibraryPath(string projectRootPath) => Path.Combine(projectRootPath, LibraryFolderName);
	public static string GetImportedRoot(string projectRootPath) => Path.Combine(GetLibraryPath(projectRootPath), ImportedFolderName);
	public static string GetArtifactsRoot(string projectRootPath) => Path.Combine(GetLibraryPath(projectRootPath), ArtifactsFolderName);
	public static string GetSqlitePath(string projectRootPath) => Path.Combine(GetLibraryPath(projectRootPath), SqliteFileName);
}

public static class AssetImporterIds
{
	public const string Font = "font";
	public const string Texture = "texture";
	public const string Audio = "audio";
	public const string ColorLookupTable = "color-lookup-table";
	public const string ComputeShader = "compute-shader";
	public const string Material = "material";
	public const string DataAsset = "data";
	public const string Terrain = "terrain";
	public const string ThreeDScene = "three-d-scene";
	public const string EditorScene = "editor-scene";
	public const string SceneCell = "scene-cell";
	public const string EditorPrefab = "editor-prefab";
	public const string AnimationClip = "animation-clip";
	public const string YarnProject = "yarn-project";
	public const string YarnScript = "yarn-script";
}

/// <summary>
/// Versions of importers whose output other code writes metadata for. Raising one re-imports every source of that
/// importer the next time a project's library is refreshed.
/// </summary>
internal static class AssetImporterVersions
{
	/// <summary>
	/// Version 2 imports <see cref="WolfEngine.Importing.TextureSemantic.BaseColorTransparent"/> as sRGB, like opaque
	/// base colour; version 1 sampled it as stored.
	/// </summary>
	public const int Texture = 2;
}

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

public sealed class AssetSubAssetManifestEntry
{
	public string Key { get; set; } = string.Empty;
	public Guid NodeId { get; set; }
	public AssetType Type { get; set; }
	public string Name { get; set; } = string.Empty;
}

internal sealed class AssetSourceRecord
{
	public Guid SourceId { get; set; }
	public string RelativeSourcePath { get; set; } = string.Empty;
	public string RelativeMetaPath { get; set; } = string.Empty;
	public string ImporterId { get; set; } = string.Empty;
	public int ImporterVersion { get; set; }
	public string SourceContentHash { get; set; } = string.Empty;
	public long SourceFileSize { get; set; }
	public long SourceLastWriteTimeUtcTicks { get; set; }
	public string ImportSettingsJson { get; set; } = "{}";
}

internal sealed class AssetNodeRecord
{
	public Guid NodeId { get; set; }
	public Guid SourceId { get; set; }
	public AssetType Type { get; set; }
	public string NodeKey { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
	public bool IsGenerated { get; set; }
	public string RelativeSourcePath { get; set; } = string.Empty;
	public string RelativeAssetPath { get; set; } = string.Empty;
	public string RelativeMetaPath { get; set; } = string.Empty;
	public string SummaryJson { get; set; } = "{}";
}

internal sealed class AssetArtifactRecord
{
	public Guid NodeId { get; set; }
	public string ArtifactKey { get; set; } = string.Empty;
	public string Kind { get; set; } = string.Empty;
	public string Target { get; set; } = string.Empty;
	public string RelativePath { get; set; } = string.Empty;
	public string ContentHash { get; set; } = string.Empty;
	public long ByteSize { get; set; }
	public int ChunkIndex { get; set; }
	public int ChunkCount { get; set; }
	public string StreamGroup { get; set; } = string.Empty;
	public string MetadataJson { get; set; } = "{}";
}

internal sealed class AssetDependencyRecord
{
	public Guid FromNodeId { get; set; }
	public Guid ToNodeId { get; set; }
	public string Kind { get; set; } = string.Empty;
	public bool IsHard { get; set; } = true;
}

internal sealed class AssetImportResult
{
	public Guid? PrimaryNodeId { get; init; }
	public Guid? PrimarySourceId { get; init; }
}

internal static class AssetPipelineSerialization
{
	public static string Serialize<T>(T value)
	{
		return JsonSerializer.Serialize(value, AssetJson.SerializerOptions);
	}

	public static T Deserialize<T>(string json)
	{
		return JsonSerializer.Deserialize<T>(json, AssetJson.SerializerOptions)
		       ?? throw new InvalidOperationException($"Failed to deserialize '{typeof(T).FullName}'.");
	}
}
