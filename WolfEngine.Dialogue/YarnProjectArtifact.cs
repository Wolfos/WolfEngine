using System.Text;
using Google.Protobuf;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Dialogue;

/// <summary>
/// The cooked form of a <see cref="YarnProject"/>: the compiled program's protobuf bytes followed by the base-language
/// string table, each line with its hashtags. The same file is read by the editor from the Library and by games from
/// their content pack. Version 1 had no hashtags and still reads, with none.
/// </summary>
internal static class YarnProjectArtifact
{
	private static ReadOnlySpan<byte> Magic => "WYRN"u8;
	private const int Version = 2;
	private const int VersionWithoutMetadata = 1;

	public static void Write(string path, Yarn.Program program, IReadOnlyDictionary<string, string> lines,
		IReadOnlyDictionary<string, string[]>? metadata = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
		using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
		Write(stream, program, lines, metadata);
	}

	/// <param name="metadata">Each line's hashtags without the <c>#</c>, by line ID; lines with none may be left out.</param>
	public static void Write(Stream stream, Yarn.Program program, IReadOnlyDictionary<string, string> lines,
		IReadOnlyDictionary<string, string[]>? metadata = null)
	{
		ArgumentNullException.ThrowIfNull(stream);
		ArgumentNullException.ThrowIfNull(program);
		ArgumentNullException.ThrowIfNull(lines);

		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Version);
		var programBytes = program.ToByteArray();
		writer.Write(programBytes.Length);
		writer.Write(programBytes);

		// Sorted so reimporting an unchanged project writes the same bytes and the same content hash.
		var ordered = lines.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
		writer.Write(ordered.Length);
		foreach (var (id, text) in ordered)
		{
			writer.Write(id);
			writer.Write(text);
			var tags = metadata is not null && metadata.TryGetValue(id, out var lineTags)
				? lineTags
				: [];
			writer.Write(tags.Length);
			foreach (var tag in tags)
			{
				writer.Write(tag);
			}
		}
	}

	public static YarnProject Read(string path, string name)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		return Read(stream, name);
	}

	public static YarnProject Read(Stream stream, string name)
	{
		ArgumentNullException.ThrowIfNull(stream);
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
			throw new InvalidDataException("Not a cooked Yarn project.");
		var version = reader.ReadInt32();
		if (version != Version &&
		    version != VersionWithoutMetadata)
		{
			throw new InvalidDataException($"Cooked Yarn project version {version} is not supported; reimport it.");
		}

		var program = Yarn.Program.Parser.ParseFrom(reader.ReadBytes(reader.ReadInt32()));
		var count = reader.ReadInt32();
		var lines = new Dictionary<string, string>(count, StringComparer.Ordinal);
		var metadata = new Dictionary<string, string[]>(StringComparer.Ordinal);
		for (var i = 0; i < count; i++)
		{
			var id = reader.ReadString();
			lines[id] = reader.ReadString();
			if (version == VersionWithoutMetadata)
			{
				continue;
			}

			var tagCount = reader.ReadInt32();
			if (tagCount == 0)
			{
				continue;
			}

			var tags = new string[tagCount];
			for (var tag = 0; tag < tagCount; tag++)
			{
				tags[tag] = reader.ReadString();
			}

			metadata[id] = tags;
		}

		return new YarnProject(name, program, lines, metadata);
	}
}

/// <summary>Loads a Yarn project from its imported artifact, for the editor and for games run from it.</summary>
internal sealed class YarnProjectRuntimeResolver : IYarnProjectRuntimeResolver
{
	object IRuntimeAssetResolver.Resolve(RuntimeAssetResolveContext context)
	{
		var artifact = context.Asset.Artifacts.FirstOrDefault(item =>
			               string.Equals(item.Kind, YarnProjectConstants.RuntimeArtifactKind, StringComparison.Ordinal))
		               ?? throw new InvalidDataException($"Yarn project '{context.Asset.Name}' has no runtime artifact.");
		return YarnProjectArtifact.Read(context.GetAbsolutePath(artifact.RelativePath), context.Asset.Name);
	}
}
