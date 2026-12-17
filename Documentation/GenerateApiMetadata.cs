#:package Docfx.Dotnet@2.82.0
#:package Microsoft.CodeAnalysis.Workspaces.MSBuild@5.9.0
#:property TargetFramework=net10.0
#:property PublishAot=false

// Generates the API reference metadata that metadata.json describes. Build the site from it afterwards:
//
//   dotnet run Documentation/GenerateApiMetadata.cs
//   dotnet docfx build Documentation/docfx.json
//
// This replaces `docfx metadata` because DocFX's configuration cannot describe the Engine API. Its
// includePrivateMembers switch adds internal and private members together, and the Engine API documents internal types
// and members but not private ones, which only matter inside their own type. Only DocFX's code filter can tell the two
// apart. The script also removes what earlier runs generated, fails when a type or member is documented in two
// sections, and links each section's namespaces to that section's own pages.
//
// Keep Docfx.Dotnet at the version of the docfx tool in .config/dotnet-tools.json, and
// Microsoft.CodeAnalysis.Workspaces.MSBuild at the version Docfx.Dotnet depends on for the target framework set
// above. Docfx.Dotnet depends on a different version per framework, and without a pinned framework a newer SDK on the
// build machine picks a newer one, which no longer matches the version referenced here. The latter is referenced directly
// because NuGet only copies its build host, which loads the projects, for a direct reference. PublishAot is off because
// a file-based app's native AOT defaults disable the reflection-based JSON that the build host connection uses.

using System.Text.Json;
using Docfx.Common;
using Docfx.DataContracts.Common;
using Docfx.Dotnet;
using Microsoft.CodeAnalysis;

var documentationFolder = AppContext.GetData("EntryPointFileDirectoryPath") as string
                          ?? throw new InvalidOperationException("Run this file with `dotnet run`.");
var configPath = Path.Combine(documentationFolder, "metadata.json");
var outputFolders = ReadOutputFolders(configPath, documentationFolder);

foreach (var folder in outputFolders)
{
	DeleteGeneratedFiles(folder);
}

await DotnetApiCatalog.GenerateManagedReferenceYamlFiles(configPath, new DotnetApiOptions
{
	IncludeApi = IncludeApi
});

if (Logger.HasError)
{
	return 1;
}

var sections = new List<ApiSection>();
foreach (var folder in outputFolders)
{
	if (File.Exists(Path.Combine(folder, "toc.yml")) == false)
	{
		Console.Error.WriteLine($"error: No API was generated into {folder}.");
		return 1;
	}

	sections.Add(ApiSection.Read(folder));
}

var uidsInSeveralSections = FindUidsInSeveralSections(sections);
if (uidsInSeveralSections.Count > 0)
{
	foreach (var uid in uidsInSeveralSections)
	{
		Console.Error.WriteLine($"error: {uid} is documented in more than one API section. Check the filter files.");
	}

	return 1;
}

foreach (var section in sections)
{
	section.LinkNamespacesToOwnPages();
}

return 0;

// In sections without includePrivateMembers, DocFX drops internal and private symbols before it asks this filter, so
// only the Engine API's come here. Public symbols fall through to the section's filter file.
static SymbolIncludeState IncludeApi(ISymbol symbol)
{
	if (IsPrivate(symbol))
	{
		return SymbolIncludeState.Exclude;
	}

	// filter-engine.yml leaves the public types of gameplay namespaces to the Gameplay API. Their internal types have
	// no other section, so internal types are included whatever their namespace.
	if (symbol is INamedTypeSymbol type && IsInternal(type))
	{
		return SymbolIncludeState.Include;
	}

	return SymbolIncludeState.Default;
}

static bool IsPrivate(ISymbol symbol)
{
	for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingSymbol)
	{
		// An explicit interface implementation is private to C#, but it is part of the type's public contract.
		if (current.DeclaredAccessibility == Accessibility.Private &&
		    IsExplicitInterfaceImplementation(current) == false)
		{
			return true;
		}

		if (current is INamedTypeSymbol { IsFileLocal: true })
		{
			return true;
		}
	}

	return false;
}

static bool IsInternal(INamedTypeSymbol type)
{
	for (var current = type; current is not null; current = current.ContainingType)
	{
		if (current.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedAndInternal)
		{
			return true;
		}
	}

	return false;
}

static bool IsExplicitInterfaceImplementation(ISymbol symbol)
{
	return symbol switch
	{
		IMethodSymbol method => method.ExplicitInterfaceImplementations.Length > 0,
		IPropertySymbol property => property.ExplicitInterfaceImplementations.Length > 0,
		IEventSymbol @event => @event.ExplicitInterfaceImplementations.Length > 0,
		_ => false
	};
}

static List<string> ReadOutputFolders(string configPath, string documentationFolder)
{
	using var config = JsonDocument.Parse(File.ReadAllText(configPath));
	var folders = new List<string>();
	foreach (var section in config.RootElement.GetProperty("metadata").EnumerateArray())
	{
		var destination = section.GetProperty("dest").GetString()
		                  ?? throw new InvalidDataException($"A metadata section in {configPath} has no dest.");
		folders.Add(Path.GetFullPath(Path.Combine(documentationFolder, destination)));
	}

	return folders;
}

// DocFX writes into the output folders without removing what earlier runs wrote, so a type that left a section would
// keep its old page there, under the same uid as its new one. index.md is the section's hand-written landing page.
static void DeleteGeneratedFiles(string folder)
{
	if (Directory.Exists(folder) == false) return;

	foreach (var file in Directory.EnumerateFiles(folder, "*.yml"))
	{
		File.Delete(file);
	}

	File.Delete(Path.Combine(folder, ".manifest"));
}

// Only a namespace may be in several sections, because its types can be. DocFX resolves a duplicate uid to the page
// whose path sorts first, so links to a type or member documented in two sections would all open one of them.
static List<string> FindUidsInSeveralSections(List<ApiSection> sections)
{
	var namespaceUids = new HashSet<string>(StringComparer.Ordinal);
	var sectionCountByUid = new Dictionary<string, int>(StringComparer.Ordinal);
	foreach (var section in sections)
	{
		namespaceUids.UnionWith(section.NamespaceUids());

		foreach (var uid in section.PagesByUid.Keys)
		{
			sectionCountByUid[uid] = sectionCountByUid.GetValueOrDefault(uid) + 1;
		}
	}

	return sectionCountByUid
		.Where(pair => pair.Value > 1 && namespaceUids.Contains(pair.Key) == false)
		.Select(pair => pair.Key)
		.Order(StringComparer.Ordinal)
		.ToList();
}

sealed class ApiSection
{
	private readonly string _tocPath;
	private readonly TocItemViewModel _toc;

	private ApiSection(string tocPath, TocItemViewModel toc, Dictionary<string, string> pagesByUid)
	{
		_tocPath = tocPath;
		_toc = toc;
		PagesByUid = pagesByUid;
	}

	// Every uid in the section, mapped to the metadata file that documents it.
	public Dictionary<string, string> PagesByUid { get; }

	public static ApiSection Read(string folder)
	{
		var tocPath = Path.Combine(folder, "toc.yml");
		var manifestPath = Path.Combine(folder, ".manifest");
		var pagesByUid = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifestPath))
		                 ?? throw new InvalidDataException($"{manifestPath} is empty.");

		return new ApiSection(tocPath, YamlUtility.Deserialize<TocItemViewModel>(tocPath), pagesByUid);
	}

	public IEnumerable<string> NamespaceUids()
	{
		return NamespaceItems(_toc.Items).Select(item => item.Uid);
	}

	// The table of contents names namespaces by uid, and a namespace shared with another section would open that
	// section's page if its folder sorts first. Linking the section's own page by file keeps the reader in the section.
	public void LinkNamespacesToOwnPages()
	{
		foreach (var item in NamespaceItems(_toc.Items).ToList())
		{
			item.Href = PagesByUid[item.Uid!];
			item.Uid = null;
		}

		YamlUtility.Serialize(_tocPath, _toc, YamlMime.TableOfContent);
	}

	private static IEnumerable<TocItemViewModel> NamespaceItems(List<TocItemViewModel>? items)
	{
		if (items is null) yield break;

		foreach (var item in items)
		{
			if (item.Type == "Namespace" && item.Uid is not null)
			{
				yield return item;
			}

			foreach (var child in NamespaceItems(item.Items))
			{
				yield return child;
			}
		}
	}
}
