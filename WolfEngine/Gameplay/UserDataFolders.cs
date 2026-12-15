namespace WolfEngine.Gameplay;

/// <summary>
/// Where a game keeps what belongs to its player rather than to its install, such as save games and settings: Unity's
/// <c>Application.persistentDataPath</c>, in the place each platform expects.
/// </summary>
public static class UserDataFolders
{
	/// <summary>
	/// The folder for <paramref name="product"/> by <paramref name="company"/>, which isn't created here:
	/// <c>~/Library/Application Support/company/product</c> on macOS, <c>%USERPROFILE%\AppData\LocalLow\company\product</c>
	/// on Windows, <c>$XDG_DATA_HOME/company/product</c> (or <c>~/.local/share</c>) on Linux, and the app's own
	/// <c>Documents</c> folder on iOS, whose sandbox already belongs to the game.
	/// </summary>
	public static string Get(string company, string product)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(company);
		ArgumentException.ThrowIfNullOrWhiteSpace(product);

		if (OperatingSystem.IsIOS())
		{
			return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
		}

		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (OperatingSystem.IsMacOS())
		{
			return Path.Combine(home, "Library", "Application Support", company, product);
		}

		if (OperatingSystem.IsWindows())
		{
			return Path.Combine(home, "AppData", "LocalLow", company, product);
		}

		var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
		if (string.IsNullOrEmpty(dataHome))
		{
			dataHome = Path.Combine(home, ".local", "share");
		}

		return Path.Combine(dataHome, company, product);
	}
}
