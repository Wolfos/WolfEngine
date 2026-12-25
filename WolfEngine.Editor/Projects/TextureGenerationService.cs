using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Editor.UI;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Projects;

internal enum GeneratedTextureKind
{
	/// <summary>A normal map estimated from the texture's brightness.</summary>
	NormalMap,

	/// <summary>
	/// The texture with colour extended under its transparent pixels, saved as a TGA so paint tools show that colour and
	/// keep the transparency in a separate alpha channel.
	/// </summary>
	Alphas
}

/// <summary>Generates new texture assets from an existing one.</summary>
internal interface ITextureGenerationService
{
	/// <summary>Whether <paramref name="asset"/> is a texture with its own 8-bit, 2D source in a writable folder.</summary>
	bool CanGenerate(AssetDatabaseEntry asset);

	/// <summary>
	/// Generates the texture away from the editor thread and saves it beside its source, which is left as it is.
	/// <paramref name="completed"/> runs on the editor thread once the new texture is imported, or generation failed.
	/// </summary>
	void Generate(AssetDatabaseEntry asset, GeneratedTextureKind kind, Action<EditorAssetCreationResult> completed);
}

internal sealed class TextureGenerationService(
	IEditorProjectService projectService,
	IAssetMetadataStore metadataStore,
	IEditorOperationService operationService) : ITextureGenerationService
{
	public bool CanGenerate(AssetDatabaseEntry asset)
	{
		return asset.Type == AssetType.Texture2D &&
			asset.IsGenerated == false &&
			projectService.IsAssetReadOnly(asset.Id) == false &&
			asset.TryGetSummary<TextureAssetSummary>(out var summary) &&
			summary.Dimension == TextureDimension.Texture2D &&
			summary.IsHdr == false;
	}

	public void Generate(AssetDatabaseEntry asset, GeneratedTextureKind kind, Action<EditorAssetCreationResult> completed)
	{
		ArgumentNullException.ThrowIfNull(asset);
		ArgumentNullException.ThrowIfNull(completed);
		if (CanGenerate(asset) == false)
		{
			completed(EditorAssetCreationResult.Failed("Select an 8-bit 2D texture that has its own source file in the project."));
			return;
		}

		var sourcePath = projectService.GetAbsoluteAssetPath(asset.Id, asset.RelativeSourcePath);
		var outputPath = GetAvailablePath(asset.RelativeSourcePath, kind);
		var textureId = Guid.Empty;
		var started = operationService.TryStart(
			kind == GeneratedTextureKind.NormalMap ? "Generating Normal Map" : "Generating Alphas",
			progress =>
			{
				progress.Report(Path.GetFileName(sourcePath));
				textureId = CreateTexture(sourcePath, outputPath, kind);
			},
			() => completed(Import(outputPath, textureId)),
			exception => completed(Failed(exception)));
		if (started == false)
		{
			completed(EditorAssetCreationResult.Failed("Wait for the current editor operation to finish."));
		}
	}

	private Guid CreateTexture(string sourcePath, string outputPath, GeneratedTextureKind kind)
	{
		var source = RgbaImage.Load(sourcePath);
		var output = kind == GeneratedTextureKind.NormalMap
			? NormalMapGenerator.Generate(source)
			: GenerateAlphas(source);
		var semantic = kind == GeneratedTextureKind.NormalMap
			? TextureSemantic.Normal
			: TextureSemantic.BaseColorTransparent;

		var textureId = GeneratedTextureWriter.Write(projectService, metadataStore, output, outputPath, semantic);
		CopyImportSettings(sourcePath, projectService.GetAbsolutePath(outputPath), kind);

		return textureId;
	}

	private static RgbaImage GenerateAlphas(RgbaImage source)
	{
		if (AlphaEdgePadding.HasTransparency(source) == false)
		{
			throw new InvalidOperationException("The texture has no transparent pixels.");
		}

		if (AlphaEdgePadding.HasVisiblePixels(source) == false)
		{
			throw new InvalidOperationException("The texture is fully transparent, so it has no colour to extend.");
		}

		return AlphaEdgePadding.Apply(source);
	}

	/// <summary>Imports the new texture at the size its source is, and with the same alpha coverage if it has alpha.</summary>
	private void CopyImportSettings(string sourcePath, string outputPath, GeneratedTextureKind kind)
	{
		var sourceMetaPath = AssetFileExtensions.GetMetaPath(sourcePath);
		if (File.Exists(sourceMetaPath) == false ||
			metadataStore.Load(sourceMetaPath).TryGetImportSettings<TextureImportSettings>(out var sourceSettings) == false)
		{
			return;
		}

		var outputMetaPath = AssetFileExtensions.GetMetaPath(outputPath);
		var metadata = metadataStore.Load(outputMetaPath);
		var settings = metadata.GetImportSettingsOrDefault(() => new TextureImportSettings());
		settings.MaxResolution = sourceSettings.MaxResolution;
		if (kind == GeneratedTextureKind.Alphas)
		{
			settings.PreserveAlphaCoverage = sourceSettings.PreserveAlphaCoverage;
			settings.AlphaCoverageCutoff = sourceSettings.AlphaCoverageCutoff;
		}

		metadata.SetImportSettings(settings);
		metadataStore.Save(outputMetaPath, metadata);
	}

	/// <summary>Importing compresses on the GPU and replaces the asset database, so it stays on the editor thread.</summary>
	private EditorAssetCreationResult Import(string outputPath, Guid textureId)
	{
		try
		{
			projectService.RefreshAssetSource(outputPath);

			return EditorAssetCreationResult.Succeeded(textureId);
		}
		catch (Exception exception)
		{
			return Failed(exception);
		}
	}

	private static EditorAssetCreationResult Failed(Exception exception)
	{
		return EditorAssetCreationResult.Failed($"Failed to generate texture: {exception.Message}");
	}

	/// <summary>A free path beside the source; an existing texture, which may be hand-made, is never overwritten.</summary>
	private string GetAvailablePath(string relativeSourcePath, GeneratedTextureKind kind)
	{
		var folder = ProjectPathUtility.GetFolderPath(relativeSourcePath);
		var suffix = kind == GeneratedTextureKind.NormalMap ? "Normal" : "Padded";
		var extension = kind == GeneratedTextureKind.NormalMap ? ".png" : ".tga";
		var name = $"{Path.GetFileNameWithoutExtension(relativeSourcePath)}_{suffix}";
		var path = $"{folder}/{name}{extension}";
		for (var index = 1; IsTaken(path); index++)
		{
			path = $"{folder}/{name} {index}{extension}";
		}

		return path;
	}

	private bool IsTaken(string relativePath)
	{
		var absolutePath = projectService.GetAbsolutePath(relativePath);

		return File.Exists(absolutePath) || File.Exists(AssetFileExtensions.GetMetaPath(absolutePath));
	}
}
