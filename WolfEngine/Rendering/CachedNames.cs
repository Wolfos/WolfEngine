using System.Collections.Concurrent;

namespace WolfEngine.Rendering;

/// <summary>
/// Composed names that per-frame code passes every frame: debug names such as <c>CameraBuffer[2]</c> and shader
/// field paths such as <c>planes[5]</c> or <c>cloudComposite.flags</c>. Each is built once and then looked up, since
/// building the string at the call would be garbage every frame.
/// </summary>
internal static class CachedNames
{
	private const int CachedIndexCount = 64;

	private static readonly ConcurrentDictionary<(string Prefix, string Suffix), string[]> IndexedByAffixes = new();
	private static readonly ConcurrentDictionary<(string Path, string Field), string> Members = new();
	private static readonly ConcurrentDictionary<string, string[]> NumberedByPrefix = new(StringComparer.Ordinal);

	/// <summary><paramref name="baseName"/>[<paramref name="index"/>].</summary>
	public static string Indexed(string baseName, int index)
	{
		return Indexed(baseName, index, string.Empty);
	}

	/// <summary><paramref name="prefix"/>[<paramref name="index"/>]<paramref name="suffix"/>.</summary>
	public static string Indexed(string prefix, int index, string suffix)
	{
		if ((uint)index >= CachedIndexCount)
		{
			return $"{prefix}[{index}]{suffix}";
		}

		var names = IndexedByAffixes.GetOrAdd((prefix, suffix), static affixes => CreateIndexed(affixes.Prefix, affixes.Suffix));
		return names[index];
	}

	/// <summary><paramref name="prefix"/> <paramref name="number"/>, with a space between, as in <c>Bloom Upsample 2</c>.</summary>
	public static string Numbered(string prefix, int number)
	{
		if ((uint)number >= CachedIndexCount)
		{
			return $"{prefix} {number}";
		}

		var names = NumberedByPrefix.GetOrAdd(prefix, static name => CreateNumbered(name));
		return names[number];
	}

	/// <summary><paramref name="path"/>.<paramref name="field"/>.</summary>
	public static string Member(string path, string field)
	{
		return Members.GetOrAdd((path, field), static key => $"{key.Path}.{key.Field}");
	}

	private static string[] CreateIndexed(string prefix, string suffix)
	{
		var names = new string[CachedIndexCount];
		for (var i = 0; i < names.Length; i++)
		{
			names[i] = $"{prefix}[{i}]{suffix}";
		}

		return names;
	}

	private static string[] CreateNumbered(string prefix)
	{
		var names = new string[CachedIndexCount];
		for (var i = 0; i < names.Length; i++)
		{
			names[i] = $"{prefix} {i}";
		}

		return names;
	}
}
