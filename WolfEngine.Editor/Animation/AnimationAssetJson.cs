using System.Text.Json;
using System.Text.Json.Serialization;

namespace WolfEngine.Animation;

/// <summary>
/// Reads and writes animation graph files (<c>*.animgraph.json</c>) the way the editor writes them: indented, with enums
/// by name. The runtime reads the same files.
/// </summary>
public static class AnimationAssetJson
{
	public static readonly JsonSerializerOptions Options = new()
	{
		WriteIndented = true,
		IncludeFields = true,
		Converters = { new JsonStringEnumConverter() }
	};

	public static T Read<T>(string path) =>
		JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
		?? throw new InvalidOperationException($"Animation asset '{path}' is empty.");

	public static void Write<T>(string path, T asset)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
		var temporary = path + ".tmp";
		File.WriteAllText(temporary, JsonSerializer.Serialize(asset, Options));
		File.Move(temporary, path, true);
	}

	public static Type? GetAssetType(string path) =>
		path.EndsWith(AnimationGraph.Extension, StringComparison.OrdinalIgnoreCase) ? typeof(AnimationGraph) :
		null;

	public static object Read(string path, Type type) =>
		JsonSerializer.Deserialize(File.ReadAllText(path), type, Options)
		?? throw new InvalidOperationException($"Animation asset '{path}' is empty.");
}
