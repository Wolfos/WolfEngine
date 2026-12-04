using System.Diagnostics.CodeAnalysis;
using WolfEngine.Editor.Tooling.Imaging;

namespace WolfEngine.Editor.UnityImport;

/// <summary>Reads the image files a Unity project's textures come from.</summary>
internal static class UnityImageFiles
{
	/// <summary>
	/// Loads an image, or adds a warning and returns false when its format can't be read. Unity reads formats the
	/// importer's decoder does not, such as TIFF, EXR and 16-bit PSD, and one such texture should cost its material that
	/// texture, not the whole import.
	/// </summary>
	public static bool TryLoad(string path, string unityPath, ICollection<string> warnings, [NotNullWhen(true)] out RgbaImage? image)
	{
		try
		{
			image = RgbaImage.Load(path);
			return true;
		}
		catch (InvalidOperationException exception)
		{
			warnings.Add($"Texture '{unityPath}' could not be read ({exception.Message}); it imports without that texture.");
			image = null;
			return false;
		}
	}
}
