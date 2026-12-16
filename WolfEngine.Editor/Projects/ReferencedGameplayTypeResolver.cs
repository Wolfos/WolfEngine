using System.Reflection;

namespace WolfEngine.Editor.Projects;

/// <summary>
/// The project's type resolver for a tool that references the gameplay assembly instead of having the editor build and
/// load it. Gameplay types get the stable id the editor gives them, so the scenes, prefabs and data assets the tool writes
/// with gameplay types load in the editor.
/// </summary>
/// <remarks>
/// The editor loads the gameplay assembly into a load context of its own and names its types
/// <c>gameplay:&lt;full name&gt;</c>. A referenced gameplay assembly is in the default load context, where the engine's
/// resolver would name its types by assembly-qualified name, which the editor can't resolve.
/// </remarks>
internal sealed class ReferencedGameplayTypeResolver : IProjectTypeResolver
{
	private readonly IProjectTypeResolver _engineTypes;
	private readonly Assembly _gameplayAssembly;

	public ReferencedGameplayTypeResolver(IProjectTypeResolver engineTypes, Assembly gameplayAssembly)
	{
		_engineTypes = engineTypes ?? throw new ArgumentNullException(nameof(engineTypes));
		_gameplayAssembly = gameplayAssembly ?? throw new ArgumentNullException(nameof(gameplayAssembly));
	}

	public string GetTypeName(Type type)
	{
		return _engineTypes.GetTypeName(type);
	}

	public string GetStableTypeId(Type type)
	{
		ArgumentNullException.ThrowIfNull(type);

		if (type.Assembly == _gameplayAssembly)
		{
			return ProjectTypeResolverUtility.GameplayTypeIdPrefix + type.FullName;
		}

		return _engineTypes.GetStableTypeId(type);
	}

	public bool TryResolveType(string typeName, out Type type)
	{
		if (_engineTypes.TryResolveType(typeName, out type))
		{
			return true;
		}

		var match = ProjectTypeResolverUtility.GetLoadableTypes(_gameplayAssembly)
			.FirstOrDefault(candidate =>
				candidate.AssemblyQualifiedName == typeName ||
				candidate.FullName == typeName);
		type = match!;

		return match is not null;
	}

	public bool TryResolveStableTypeId(string stableTypeId, out Type type)
	{
		if (ProjectTypeResolverUtility.IsGameplayStableTypeId(stableTypeId))
		{
			var match = _gameplayAssembly.GetType(stableTypeId[ProjectTypeResolverUtility.GameplayTypeIdPrefix.Length..]);
			type = match!;

			return match is not null;
		}

		return _engineTypes.TryResolveStableTypeId(stableTypeId, out type);
	}
}
