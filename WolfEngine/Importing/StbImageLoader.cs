using StbImageSharp;
using File = System.IO.File;

namespace WolfEngine.Importing;

internal sealed class StbImageLoader : IImageLoader
{
	public ImportedTexture Load(string path, TextureSemantic semantic)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			throw new ArgumentException("Path cannot be null or empty.", nameof(path));
		}

		var data = File.ReadAllBytes(path);
		return Decode(data, semantic, path);
	}

	public ImportedTexture LoadEmbedded(byte[] data, TextureSemantic semantic, string nameHint)
	{
		if (data is null || data.Length == 0)
		{
			throw new ArgumentException("Embedded texture data cannot be null or empty.", nameof(data));
		}

		return Decode(data, semantic, nameHint);
	}

	private static ImportedTexture Decode(byte[] data, TextureSemantic semantic, string nameHint)
	{
		if (HdrPixels.IsRadianceHdr(data))
		{
			return DecodeHdr(data, semantic, nameHint);
		}

		if (PsdDecoder.IsPsd(data))
		{
			return DecodePsd(data, semantic, nameHint);
		}

		var image = ImageResult.FromMemory(data, ColorComponents.RedGreenBlueAlpha);

		return new ImportedTexture(
			nameHint,
			image.Width,
			image.Height,
			IsSrgb(semantic),
			semantic,
			[new Rendering.TextureMipData(image.Width, image.Height, image.Data)]);
	}

	/// <summary>
	/// Decodes a Photoshop document with <see cref="PsdDecoder"/>, because stb_image corrupts the colour under an alpha
	/// channel saved in one.
	/// </summary>
	private static ImportedTexture DecodePsd(byte[] data, TextureSemantic semantic, string nameHint)
	{
		var image = PsdDecoder.Decode(data);

		return new ImportedTexture(
			nameHint,
			image.Width,
			image.Height,
			IsSrgb(semantic),
			semantic,
			[new Rendering.TextureMipData(image.Width, image.Height, image.Rgba)]);
	}

	/// <summary>
	/// Decodes a Radiance HDR file to linear half floats. HDR content is always linear, whatever the semantic,
	/// so it is never marked sRGB.
	/// </summary>
	private static ImportedTexture DecodeHdr(byte[] data, TextureSemantic semantic, string nameHint)
	{
		var image = ImageResultFloat.FromMemory(data, ColorComponents.RedGreenBlueAlpha);
		var halfRgba = HdrPixels.PackHalfRgba(image.Data);

		return new ImportedTexture(
			nameHint,
			image.Width,
			image.Height,
			IsSrgb: false,
			semantic,
			[new Rendering.TextureMipData(image.Width, image.Height, halfRgba)],
			Rendering.TextureFormat.Rgba16Float);
	}

	/// <summary>
	/// Whether a semantic holds colour, which is stored sRGB-encoded and decoded to linear when sampled. Albedo is colour
	/// whether or not it carries alpha, so <see cref="TextureSemantic.BaseColorTransparent"/> is sRGB too; its alpha
	/// stays linear, as sRGB formats only encode RGB.
	/// </summary>
	public static bool IsSrgb(TextureSemantic semantic) =>
		semantic is TextureSemantic.BaseColor or TextureSemantic.BaseColorTransparent or TextureSemantic.Emissive;
}
