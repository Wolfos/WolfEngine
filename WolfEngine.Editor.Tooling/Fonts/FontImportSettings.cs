using WolfEngine.AssetPipeline;

namespace WolfEngine.Importing;

/// <summary>Offline font bake settings. Font sizes at runtime remain independent of this resolution.</summary>
internal sealed record FontImportSettings
{
	public int PixelsPerEm { get; init; } = 48;
	public int DistanceRange { get; init; } = 6;
	public int AtlasWidth { get; init; } = 512;

	/// <summary>
	/// Characters to bake besides printable ASCII, which is always baked, such as "ƒ▲é". A character the font lacks is
	/// skipped.
	/// </summary>
	public string ExtraCharacters { get; init; } = "";
}

/// <summary>Bakes a font source into the signed-distance-field atlas and glyph table the runtime draws text with.</summary>
internal interface IFontCompiler
{
	FontCompilationResult Compile(string sourcePath, string outputDirectory, FontImportSettings settings);
}

internal sealed record FontCompilationResult(string ArtifactPath, string AtlasPath, string PreviewPath,
	FontAssetSummary Summary);
