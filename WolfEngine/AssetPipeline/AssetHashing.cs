using System.Security.Cryptography;

namespace WolfEngine.AssetPipeline;

internal static class AssetHashing
{
	public static string ComputeFileHash(string absolutePath)
	{
		using var stream = File.OpenRead(absolutePath);
		using var sha256 = SHA256.Create();
		var hash = sha256.ComputeHash(stream);
		return Convert.ToHexString(hash);
	}
}
