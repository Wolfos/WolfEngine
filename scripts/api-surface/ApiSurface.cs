#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property PublishAot=false

// Measures which public types and members of the engine's assemblies are referenced from which other assemblies,
// by reading their compiled IL. See README.md next to this file.
//
// Usage: dotnet run ApiSurface.cs -- <config.json> [report.json]

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

if (args.Length == 0)
{
	Console.Error.WriteLine("Usage: dotnet run ApiSurface.cs -- <config.json> [report.json]");

	return 1;
}

var configPath = Path.GetFullPath(args[0]);
var options = new JsonSerializerOptions
{
	PropertyNameCaseInsensitive = true,
	WriteIndented = true
};

var config = JsonSerializer.Deserialize<SurfaceConfig>(File.ReadAllText(configPath), options);
if (config is null)
{
	Console.Error.WriteLine($"Could not read {configPath}.");

	return 1;
}

var analysis = new SurfaceAnalysis(config, Path.GetDirectoryName(configPath)!);
analysis.Run();
analysis.PrintSummary(Console.Out);

if (args.Length > 1)
{
	File.WriteAllText(args[1], JsonSerializer.Serialize(analysis.BuildReport(), options));
	Console.WriteLine($"Report written to {args[1]}");
}

return 0;

/// <summary>
/// What to measure. Paths are relative to the config file. Each consumer has a category; a type is classified by the
/// first category in <see cref="CategoryOrder"/> that references it, so the most important consumer comes first.
/// </summary>
sealed record SurfaceConfig(List<string> Producers, List<SurfaceConsumer> Consumers, List<string> CategoryOrder);

sealed record SurfaceConsumer(string Path, string Category);

sealed class SurfaceType
{
	public required string Key { get; init; }

	public required string Assembly { get; init; }

	public required string Namespace { get; init; }

	public required string Name { get; init; }

	public required string Kind { get; init; }

	public string? BaseKey { get; set; }

	public Dictionary<string, SurfaceMember> Members { get; } = new();

	/// <summary>
	/// Types the declaration itself names: its base type, its interfaces and the constraints of its generic
	/// parameters, including every generic argument inside them.
	/// </summary>
	public HashSet<string> DeclarationTypes { get; } = new();

	/// <summary>
	/// Public types of the measured assemblies whose declaration or public members name this type, anywhere in a
	/// signature: directly, as a generic argument, as an array, pointer or by-reference element, or in a constraint.
	/// While any of them stays public, this type has to stay public too.
	/// </summary>
	public HashSet<string> ExposedBy { get; } = new();

	public Dictionary<string, HashSet<string>> UsedBy { get; } = new();

	public Dictionary<string, HashSet<string>> DerivedBy { get; } = new();

	public string Classification { get; set; } = "";

	public bool ReachableFromTopCategory { get; set; }
}

sealed class SurfaceMember
{
	public required string Name { get; init; }

	public bool IsLiteral { get; set; }

	public bool IsOverridable { get; set; }

	public HashSet<string> SignatureTypes { get; } = new();

	public Dictionary<string, HashSet<string>> UsedBy { get; } = new();
}

sealed class SurfaceAnalysis
{
	private const string Unused = "own assembly only";

	private readonly SurfaceConfig _config;
	private readonly string _baseDirectory;
	private readonly Dictionary<string, SurfaceType> _types = new();

	public SurfaceAnalysis(SurfaceConfig config, string baseDirectory)
	{
		_config = config;
		_baseDirectory = baseDirectory;
	}

	public void Run()
	{
		foreach (var path in _config.Producers)
		{
			ReadProducer(Resolve(path));
		}

		foreach (var consumer in _config.Consumers)
		{
			var path = Resolve(consumer.Path);
			if (File.Exists(path) == false)
			{
				Console.Error.WriteLine($"Skipping missing consumer {path}");

				continue;
			}

			ReadConsumer(path, consumer.Category);
		}

		Classify();
		MarkExposed();
		MarkReachable();
	}

	private string Resolve(string path)
	{
		return Path.GetFullPath(Path.Combine(_baseDirectory, path));
	}

	private void ReadProducer(string path)
	{
		using var stream = File.OpenRead(path);
		using var pe = new PEReader(stream);
		var md = pe.GetMetadataReader();
		var assemblyName = md.GetString(md.GetAssemblyDefinition().Name);
		var collector = new TypeKeyCollector(md, assemblyName);

		foreach (var handle in md.TypeDefinitions)
		{
			var definition = md.GetTypeDefinition(handle);
			if (IsVisible(md, definition) == false)
			{
				continue;
			}

			var name = TypeKeyCollector.DefinitionName(md, handle);
			if (name.Contains('<'))
			{
				continue;
			}

			var type = new SurfaceType
			{
				Key = assemblyName + "|" + name,
				Assembly = assemblyName,
				Namespace = md.GetString(TopLevel(md, definition).Namespace),
				Name = name,
				Kind = KindOf(md, definition)
			};

			if (definition.BaseType.IsNil == false)
			{
				var baseTypes = collector.Decode(definition.BaseType);
				type.BaseKey = baseTypes.FirstOrDefault();
				type.DeclarationTypes.UnionWith(baseTypes);
			}

			foreach (var implementation in definition.GetInterfaceImplementations())
			{
				var interfaceHandle = md.GetInterfaceImplementation(implementation).Interface;
				type.DeclarationTypes.UnionWith(collector.Decode(interfaceHandle));
			}

			ReadConstraints(md, definition.GetGenericParameters(), type.DeclarationTypes, collector);
			ReadMembers(md, definition, type, collector);
			_types[type.Key] = type;
		}
	}

	private static void ReadMembers(MetadataReader md, TypeDefinition definition, SurfaceType type, TypeKeyCollector collector)
	{
		foreach (var handle in definition.GetMethods())
		{
			var method = md.GetMethodDefinition(handle);
			var access = method.Attributes & MethodAttributes.MemberAccessMask;
			if (access != MethodAttributes.Public &&
			    access != MethodAttributes.Family &&
			    access != MethodAttributes.FamORAssem)
			{
				continue;
			}

			var member = GetMember(type, NormalizeMemberName(md.GetString(method.Name)));
			var isVirtual = (method.Attributes & MethodAttributes.Virtual) != 0;
			var isFinal = (method.Attributes & MethodAttributes.Final) != 0;
			if (isVirtual && isFinal == false)
			{
				member.IsOverridable = true;
			}

			var signature = method.DecodeSignature(collector, null);
			member.SignatureTypes.UnionWith(signature.ReturnType);
			foreach (var parameter in signature.ParameterTypes)
			{
				member.SignatureTypes.UnionWith(parameter);
			}

			ReadConstraints(md, method.GetGenericParameters(), member.SignatureTypes, collector);
		}

		foreach (var handle in definition.GetFields())
		{
			var field = md.GetFieldDefinition(handle);
			var access = field.Attributes & FieldAttributes.FieldAccessMask;
			if (access != FieldAttributes.Public &&
			    access != FieldAttributes.Family &&
			    access != FieldAttributes.FamORAssem)
			{
				continue;
			}

			var member = GetMember(type, md.GetString(field.Name));
			member.IsLiteral = (field.Attributes & FieldAttributes.Literal) != 0;
			member.SignatureTypes.UnionWith(field.DecodeSignature(collector, null));
		}
	}

	private static void ReadConstraints(
		MetadataReader md,
		GenericParameterHandleCollection parameters,
		HashSet<string> target,
		TypeKeyCollector collector)
	{
		foreach (var parameterHandle in parameters)
		{
			var parameter = md.GetGenericParameter(parameterHandle);
			foreach (var constraintHandle in parameter.GetConstraints())
			{
				var constraint = md.GetGenericParameterConstraint(constraintHandle);
				target.UnionWith(collector.Decode(constraint.Type));
			}
		}
	}

	private static SurfaceMember GetMember(SurfaceType type, string name)
	{
		if (type.Members.TryGetValue(name, out var member) == false)
		{
			member = new SurfaceMember
			{
				Name = name
			};
			type.Members[name] = member;
		}

		return member;
	}

	private void ReadConsumer(string path, string category)
	{
		using var stream = File.OpenRead(path);
		using var pe = new PEReader(stream);
		var md = pe.GetMetadataReader();
		var assemblyName = md.GetString(md.GetAssemblyDefinition().Name);
		var collector = new TypeKeyCollector(md, assemblyName);

		foreach (var handle in md.TypeReferences)
		{
			var key = collector.Decode(handle).FirstOrDefault();
			if (TryGetForeignType(key, assemblyName, out var type))
			{
				Add(type.UsedBy, category, assemblyName);
			}
		}

		foreach (var handle in md.MemberReferences)
		{
			var reference = md.GetMemberReference(handle);
			var key = collector.Decode(reference.Parent).FirstOrDefault();
			if (TryGetForeignType(key, assemblyName, out var type) == false)
			{
				continue;
			}

			var memberName = NormalizeMemberName(md.GetString(reference.Name));
			if (type.Members.TryGetValue(memberName, out var member))
			{
				Add(member.UsedBy, category, assemblyName);
			}
		}

		foreach (var handle in md.TypeDefinitions)
		{
			var definition = md.GetTypeDefinition(handle);
			var bases = new List<string?>();
			if (definition.BaseType.IsNil == false)
			{
				bases.Add(collector.Decode(definition.BaseType).FirstOrDefault());
			}

			foreach (var implementation in definition.GetInterfaceImplementations())
			{
				var interfaceHandle = md.GetInterfaceImplementation(implementation).Interface;
				bases.Add(collector.Decode(interfaceHandle).FirstOrDefault());
			}

			foreach (var baseKey in bases)
			{
				if (TryGetForeignType(baseKey, assemblyName, out var type))
				{
					Add(type.DerivedBy, category, assemblyName);
				}
			}
		}
	}

	private bool TryGetForeignType(string? key, string consumerAssembly, out SurfaceType type)
	{
		type = null!;
		if (key is null || _types.TryGetValue(key, out var found) == false)
		{
			return false;
		}

		if (found.Assembly == consumerAssembly)
		{
			return false;
		}

		type = found;

		return true;
	}

	private static void Add(Dictionary<string, HashSet<string>> map, string category, string assemblyName)
	{
		if (map.TryGetValue(category, out var set) == false)
		{
			set = new HashSet<string>();
			map[category] = set;
		}

		set.Add(assemblyName);
	}

	private void Classify()
	{
		foreach (var type in _types.Values)
		{
			type.Classification = Unused;
			foreach (var category in _config.CategoryOrder)
			{
				if (type.UsedBy.ContainsKey(category) || type.DerivedBy.ContainsKey(category))
				{
					type.Classification = category;

					break;
				}
			}
		}
	}

	/// <summary>
	/// Records, for every measured type, which other public types name it in their declaration or public members,
	/// whatever consumers use them.
	/// </summary>
	private void MarkExposed()
	{
		foreach (var type in _types.Values)
		{
			var named = new HashSet<string>(type.DeclarationTypes);
			foreach (var member in type.Members.Values)
			{
				named.UnionWith(member.SignatureTypes);
			}

			foreach (var key in named)
			{
				if (key == type.Key)
				{
					continue;
				}

				if (_types.TryGetValue(key, out var exposed))
				{
					exposed.ExposedBy.Add(type.Key);
				}
			}
		}
	}

	/// <summary>
	/// Marks the types that the public members of top-category types expose, directly or through other exposed types.
	/// Making one of those internal also means making the exposing members internal.
	/// </summary>
	private void MarkReachable()
	{
		var top = _config.CategoryOrder.FirstOrDefault();
		var frontier = new Stack<SurfaceType>(_types.Values.Where(type => type.Classification == top));
		var seen = new HashSet<string>(frontier.Select(type => type.Key));

		while (frontier.Count > 0)
		{
			var type = frontier.Pop();
			foreach (var member in type.Members.Values)
			{
				foreach (var key in member.SignatureTypes)
				{
					if (_types.TryGetValue(key, out var exposed) && seen.Add(key))
					{
						if (exposed.Classification != top)
						{
							exposed.ReachableFromTopCategory = true;
						}

						frontier.Push(exposed);
					}
				}
			}
		}
	}

	public void PrintSummary(TextWriter writer)
	{
		var columns = _config.CategoryOrder.Append(Unused).ToList();
		var top = _config.CategoryOrder.FirstOrDefault() ?? "";

		writer.WriteLine($"{_types.Count} public types in {_config.Producers.Count} assemblies, by first consumer category:");
		writer.WriteLine();
		writer.WriteLine($"{"assembly",-28}{"total",7}" + string.Concat(columns.Select(column => $"{Truncate(column, 14),15}")));

		foreach (var group in _types.Values.GroupBy(type => type.Assembly).OrderByDescending(group => group.Count()))
		{
			var counts = columns.Select(column => group.Count(type => type.Classification == column));
			writer.WriteLine($"{group.Key,-28}{group.Count(),7}" + string.Concat(counts.Select(count => $"{count,15}")));
		}

		var reachable = _types.Values.Count(type => type.ReachableFromTopCategory);
		writer.WriteLine();
		writer.WriteLine($"{reachable} types outside '{top}' are exposed by the public members of '{top}' types.");

		var memberCount = 0;
		foreach (var type in _types.Values.Where(type => type.Classification == top))
		{
			foreach (var member in type.Members.Values)
			{
				if (member.IsLiteral || member.UsedBy.ContainsKey(top))
				{
					continue;
				}

				var usedElsewhere = member.UsedBy.Keys.Any(category => category != top);
				if (usedElsewhere)
				{
					memberCount++;
				}
			}
		}

		writer.WriteLine($"{memberCount} public members of '{top}' types are used by other consumers but not by '{top}'.");

		var unexposed = _types.Values.Count(type => type.Classification == Unused && type.ExposedBy.Count == 0);
		writer.WriteLine($"{unexposed} types are used by no consumer and named by no other public type.");
		writer.WriteLine();
	}

	private static string Truncate(string text, int length)
	{
		return text.Length <= length ? text : text.Substring(0, length);
	}

	public object BuildReport()
	{
		return _types.Values
			.OrderBy(type => type.Key, StringComparer.Ordinal)
			.Select(type => new
			{
				type.Key,
				type.Assembly,
				type.Namespace,
				type.Name,
				type.Kind,
				type.BaseKey,
				type.Classification,
				type.ReachableFromTopCategory,
				ExposedBy = type.ExposedBy.OrderBy(key => key, StringComparer.Ordinal).ToList(),
				UsedBy = ToSortedLists(type.UsedBy),
				DerivedBy = ToSortedLists(type.DerivedBy),
				Members = type.Members.Values
					.OrderBy(member => member.Name, StringComparer.Ordinal)
					.Select(member => new
					{
						member.Name,
						member.IsLiteral,
						member.IsOverridable,
						SignatureTypes = member.SignatureTypes
							.Where(key => key != type.Key)
							.OrderBy(key => key, StringComparer.Ordinal)
							.ToList(),
						UsedBy = ToSortedLists(member.UsedBy)
					})
					.ToList()
			})
			.ToList();
	}

	private static Dictionary<string, List<string>> ToSortedLists(Dictionary<string, HashSet<string>> map)
	{
		return map.ToDictionary(
			pair => pair.Key,
			pair => pair.Value.OrderBy(name => name, StringComparer.Ordinal).ToList());
	}

	private static string NormalizeMemberName(string name)
	{
		string[] accessorPrefixes =
		[
			"get_",
			"set_",
			"add_",
			"remove_"
		];

		foreach (var prefix in accessorPrefixes)
		{
			if (name.StartsWith(prefix, StringComparison.Ordinal))
			{
				return name.Substring(prefix.Length);
			}
		}

		return name;
	}

	private static TypeDefinition TopLevel(MetadataReader md, TypeDefinition definition)
	{
		while (definition.GetDeclaringType().IsNil == false)
		{
			definition = md.GetTypeDefinition(definition.GetDeclaringType());
		}

		return definition;
	}

	private static bool IsVisible(MetadataReader md, TypeDefinition definition)
	{
		while (true)
		{
			var visibility = definition.Attributes & TypeAttributes.VisibilityMask;
			if (definition.GetDeclaringType().IsNil)
			{
				return visibility == TypeAttributes.Public;
			}

			if (visibility != TypeAttributes.NestedPublic &&
			    visibility != TypeAttributes.NestedFamily &&
			    visibility != TypeAttributes.NestedFamORAssem)
			{
				return false;
			}

			definition = md.GetTypeDefinition(definition.GetDeclaringType());
		}
	}

	private static string KindOf(MetadataReader md, TypeDefinition definition)
	{
		if ((definition.Attributes & TypeAttributes.Interface) != 0)
		{
			return "interface";
		}

		if (definition.BaseType.IsNil)
		{
			return "class";
		}

		var baseName = "";
		if (definition.BaseType.Kind == HandleKind.TypeReference)
		{
			baseName = md.GetString(md.GetTypeReference((TypeReferenceHandle)definition.BaseType).Name);
		}

		switch (baseName)
		{
			case "Enum":
				return "enum";

			case "ValueType":
				return "struct";

			case "MulticastDelegate":
				return "delegate";
		}

		var isAbstract = (definition.Attributes & TypeAttributes.Abstract) != 0;
		var isSealed = (definition.Attributes & TypeAttributes.Sealed) != 0;

		return isAbstract && isSealed ? "static class" : "class";
	}
}

/// <summary>
/// Collects the keys ("Assembly|Namespace.Outer+Inner") of every named type in a signature. For a generic
/// instantiation the generic definition comes first, so the first key is the type a member belongs to.
/// </summary>
sealed class TypeKeyCollector : ISignatureTypeProvider<ImmutableArray<string>, object?>
{
	private static readonly ImmutableArray<string> None = ImmutableArray<string>.Empty;

	private readonly MetadataReader _md;
	private readonly string _assemblyName;

	public TypeKeyCollector(MetadataReader md, string assemblyName)
	{
		_md = md;
		_assemblyName = assemblyName;
	}

	public ImmutableArray<string> Decode(EntityHandle handle)
	{
		switch (handle.Kind)
		{
			case HandleKind.TypeDefinition:
				return GetTypeFromDefinition(_md, (TypeDefinitionHandle)handle, 0);

			case HandleKind.TypeReference:
				return GetTypeFromReference(_md, (TypeReferenceHandle)handle, 0);

			case HandleKind.TypeSpecification:
				return GetTypeFromSpecification(_md, null, (TypeSpecificationHandle)handle, 0);

			default:
				return None;
		}
	}

	public static string DefinitionName(MetadataReader md, TypeDefinitionHandle handle)
	{
		var definition = md.GetTypeDefinition(handle);
		var name = md.GetString(definition.Name);
		if (definition.GetDeclaringType().IsNil == false)
		{
			return DefinitionName(md, definition.GetDeclaringType()) + "+" + name;
		}

		var ns = md.GetString(definition.Namespace);

		return ns.Length == 0 ? name : ns + "." + name;
	}

	public ImmutableArray<string> GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
	{
		return ImmutableArray.Create(_assemblyName + "|" + DefinitionName(reader, handle));
	}

	public ImmutableArray<string> GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
	{
		var (assembly, name) = ResolveReference(reader, handle);
		if (assembly is null)
		{
			return None;
		}

		return ImmutableArray.Create(assembly + "|" + name);
	}

	private (string? Assembly, string Name) ResolveReference(MetadataReader reader, TypeReferenceHandle handle)
	{
		var reference = reader.GetTypeReference(handle);
		var name = reader.GetString(reference.Name);
		var ns = reader.GetString(reference.Namespace);
		var qualifiedName = ns.Length == 0 ? name : ns + "." + name;
		var scope = reference.ResolutionScope;

		switch (scope.Kind)
		{
			case HandleKind.TypeReference:
			{
				var (assembly, parent) = ResolveReference(reader, (TypeReferenceHandle)scope);

				return (assembly, parent + "+" + name);
			}

			case HandleKind.AssemblyReference:
			{
				var assemblyReference = reader.GetAssemblyReference((AssemblyReferenceHandle)scope);

				return (reader.GetString(assemblyReference.Name), qualifiedName);
			}

			default:
			{
				return (_assemblyName, qualifiedName);
			}
		}
	}

	public ImmutableArray<string> GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind)
	{
		return reader.GetTypeSpecification(handle).DecodeSignature(this, context);
	}

	public ImmutableArray<string> GetGenericInstantiation(ImmutableArray<string> genericType, ImmutableArray<ImmutableArray<string>> typeArguments)
	{
		var builder = ImmutableArray.CreateBuilder<string>();
		builder.AddRange(genericType);
		foreach (var argument in typeArguments)
		{
			builder.AddRange(argument);
		}

		return builder.ToImmutable();
	}

	public ImmutableArray<string> GetFunctionPointerType(MethodSignature<ImmutableArray<string>> signature)
	{
		var builder = ImmutableArray.CreateBuilder<string>();
		builder.AddRange(signature.ReturnType);
		foreach (var parameter in signature.ParameterTypes)
		{
			builder.AddRange(parameter);
		}

		return builder.ToImmutable();
	}

	public ImmutableArray<string> GetPrimitiveType(PrimitiveTypeCode typeCode)
	{
		return None;
	}

	public ImmutableArray<string> GetSZArrayType(ImmutableArray<string> elementType)
	{
		return elementType;
	}

	public ImmutableArray<string> GetArrayType(ImmutableArray<string> elementType, ArrayShape shape)
	{
		return elementType;
	}

	public ImmutableArray<string> GetByReferenceType(ImmutableArray<string> elementType)
	{
		return elementType;
	}

	public ImmutableArray<string> GetPointerType(ImmutableArray<string> elementType)
	{
		return elementType;
	}

	public ImmutableArray<string> GetPinnedType(ImmutableArray<string> elementType)
	{
		return elementType;
	}

	public ImmutableArray<string> GetModifiedType(ImmutableArray<string> modifier, ImmutableArray<string> unmodifiedType, bool isRequired)
	{
		return unmodifiedType;
	}

	public ImmutableArray<string> GetGenericMethodParameter(object? genericContext, int index)
	{
		return None;
	}

	public ImmutableArray<string> GetGenericTypeParameter(object? genericContext, int index)
	{
		return None;
	}
}
