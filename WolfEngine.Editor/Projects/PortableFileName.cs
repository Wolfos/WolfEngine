namespace WolfEngine.Editor.Projects;

/// <summary>
/// Makes and checks file and folder names that work on every platform a project is checked out on.
/// </summary>
/// <remarks>
/// <see cref="Path.GetInvalidFileNameChars"/> describes only the platform it runs on: on macOS and Linux it allows
/// characters such as <c>|</c>, <c>:</c> and <c>?</c>, so a name made there can stop a repository from checking out on
/// Windows. These rules are Windows' rules, applied everywhere.
/// </remarks>
public static class PortableFileName
{
	private const char Replacement = '_';

	private static readonly char[] ReservedCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

	private static readonly string[] ReservedNames =
	[
		"CON",
		"PRN",
		"AUX",
		"NUL",
		"COM1",
		"COM2",
		"COM3",
		"COM4",
		"COM5",
		"COM6",
		"COM7",
		"COM8",
		"COM9",
		"LPT1",
		"LPT2",
		"LPT3",
		"LPT4",
		"LPT5",
		"LPT6",
		"LPT7",
		"LPT8",
		"LPT9"
	];

	/// <summary>
	/// Returns <paramref name="name"/> as a single file or folder name that every platform accepts: characters Windows
	/// does not allow become <c>_</c>, leading and trailing spaces and trailing dots are removed, and a name Windows
	/// reserves for a device, such as <c>CON</c> or <c>NUL.txt</c>, gets a <c>_</c> in front.
	/// </summary>
	/// <param name="name">The name to clean. It is one path segment: <c>/</c> and <c>\</c> are replaced too.</param>
	/// <param name="fallback">The name to return when nothing is left of <paramref name="name"/>.</param>
	public static string Sanitize(string? name, string fallback)
	{
		var characters = (name ?? string.Empty).ToCharArray();
		for (var i = 0; i < characters.Length; i++)
		{
			if (IsReservedCharacter(characters[i]))
			{
				characters[i] = Replacement;
			}
		}

		var cleaned = new string(characters).Trim().TrimEnd('.', ' ');
		if (cleaned.Length == 0)
		{
			return fallback;
		}

		if (IsReservedName(cleaned))
		{
			return Replacement + cleaned;
		}

		return cleaned;
	}

	/// <summary>
	/// Returns whether <paramref name="name"/> is a single file or folder name that every platform accepts, as
	/// <see cref="Sanitize"/> would leave it unchanged.
	/// </summary>
	public static bool IsValid(string? name)
	{
		if (string.IsNullOrWhiteSpace(name)) return false;

		return Sanitize(name, string.Empty) == name;
	}

	private static bool IsReservedCharacter(char character)
	{
		return character < ' ' || Array.IndexOf(ReservedCharacters, character) >= 0;
	}

	private static bool IsReservedName(string name)
	{
		var dot = name.IndexOf('.');
		var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');

		return ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
	}
}
