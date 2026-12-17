namespace WolfEngine.AssetPipeline;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RuntimeAssetAttribute : Attribute
{
	public RuntimeAssetAttribute(AssetType assetType, Type authoringType, Type resolverType)
	{
		AssetType = assetType;
		AuthoringType = authoringType ?? throw new ArgumentNullException(nameof(authoringType));
		ResolverType = resolverType ?? throw new ArgumentNullException(nameof(resolverType));
	}

	public AssetType AssetType { get; }
	public Type AuthoringType { get; }
	public Type ResolverType { get; }
}

internal readonly record struct RuntimeAssetResolveContext(
	Guid AssetId,
	AssetDatabaseEntry Asset,
	Type RuntimeType,
	IAssetMount Mount,
	Func<Guid, Type, object?> ResolveAsset)
{
	public RuntimeAssetResolveContext(
		Guid assetId,
		AssetDatabaseEntry asset,
		Type runtimeType,
		string projectRootPath,
		Func<Guid, Type, object?> resolveAsset)
		: this(assetId, asset, runtimeType,
			new DirectoryAssetMount("project", "Project", projectRootPath, false,
				new AssetDatabase { Assets = [asset] }), resolveAsset)
	{
	}

	public string GetAbsolutePath(string relativePath)
	{
		if (string.IsNullOrWhiteSpace(relativePath))
		{
			throw new ArgumentException("Relative path cannot be null or empty.", nameof(relativePath));
		}

		var normalizedPath = relativePath.Replace('/', Path.DirectorySeparatorChar);
		return Mount.GetAbsolutePath(normalizedPath);
	}
}

public interface IRuntimeAssetResolver
{
	internal object? Resolve(RuntimeAssetResolveContext context);
}

public interface IDataAssetRuntimeResolver : IRuntimeAssetResolver
{
}

internal interface ITerrainAssetRuntimeResolver : IRuntimeAssetResolver
{
}

internal interface IMaterialRuntimeAssetResolver : IRuntimeAssetResolver
{
}

internal interface ITextureRuntimeAssetResolver : IRuntimeAssetResolver
{
}

internal interface IMeshRuntimeAssetResolver : IRuntimeAssetResolver
{
}

internal interface ISkeletonRuntimeAssetResolver : IRuntimeAssetResolver
{
}

internal interface IAnimationClipRuntimeAssetResolver : IRuntimeAssetResolver
{
}

internal interface IColorLookupTableRuntimeResolver : IRuntimeAssetResolver
{
}

internal interface IComputeShaderRuntimeResolver : IRuntimeAssetResolver
{
}

internal interface IPrefabRuntimeAssetResolver : IRuntimeAssetResolver
{
}

internal interface IRuntimeArtifactTargetProvider
{
	string CurrentTarget { get; }
}

internal sealed class RuntimeArtifactTargetProvider : IRuntimeArtifactTargetProvider
{
	public string CurrentTarget =>
		OperatingSystem.IsMacOS() ? "metal" :
		OperatingSystem.IsWindows() ? "d3d12" :
		"generic";
}

internal static class RuntimeAssetDescriptor
{
	// A null value memoizes "this type has no RuntimeAssetAttribute" so the reflection lookup runs once.
	private static readonly Dictionary<Type, RuntimeAssetAttribute?> Cache = new();
	private static readonly object Sync = new();

	public static RuntimeAssetAttribute Get(Type runtimeType)
	{
		ArgumentNullException.ThrowIfNull(runtimeType);

		lock (Sync)
		{
			if (Cache.TryGetValue(runtimeType, out var descriptor))
			{
				return descriptor
					?? throw new InvalidOperationException($"Runtime asset type '{runtimeType.FullName}' is missing a RuntimeAssetAttribute.");
			}

			descriptor = runtimeType.GetCustomAttributes(typeof(RuntimeAssetAttribute), inherit: false)
				.OfType<RuntimeAssetAttribute>()
				.SingleOrDefault();
			Cache[runtimeType] = descriptor;

			return descriptor
				?? throw new InvalidOperationException($"Runtime asset type '{runtimeType.FullName}' is missing a RuntimeAssetAttribute.");
		}
	}

	public static void ClearCache()
	{
		lock (Sync)
		{
			Cache.Clear();
		}
	}
}

internal interface IAnimationAssetRuntimeResolver : IRuntimeAssetResolver { }
