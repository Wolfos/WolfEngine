using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// Turns one kind of Unity game component (a MonoBehaviour that is not Unity's own) into WolfEngine components on the
/// entity its GameObject became. A game registers one per Unity type in <see cref="UnityComponentConverters"/> and
/// passes them to <see cref="UnitySceneImporter"/> or <see cref="UnityPrefabImporter"/>.
/// </summary>
/// <remarks>
/// <para>
/// A converter runs once per component per entity it lands on:
/// <list type="bullet">
/// <item>on each prefab's entity, with the prefab's values (<see cref="UnityComponentSite.PrefabAsset"/>), so a prefab
/// spawned at runtime carries the result;</item>
/// <item>on a placed prefab instance's entity, with the instance's values, only when the instance overrides or adds that
/// component (<see cref="UnityComponentSite.PrefabInstance"/>). The entity already holds what the prefab's conversion
/// added, so set components with <see cref="UnityComponentConversionContext.Set{T}"/> rather than assume they are
/// absent. Values equal to the prefab's are not saved as overrides;</item>
/// <item>on a scene object's entity (<see cref="UnityComponentSite.SceneObject"/>), for GameObjects that are not part
/// of a prefab, including those added under an instance.</item>
/// </list>
/// Converters run after every entity of the prefab or scene exists, so references to other objects resolve.
/// </para>
/// <para>
/// A converter that throws is reported as a warning and the import goes on. Unity components no converter is registered
/// for are counted per type in the import's report.
/// </para>
/// </remarks>
public interface IUnityComponentConverter
{
	void Convert(UnityComponentConversionContext context);
}

/// <summary>
/// Finds the WolfEngine asset a Unity asset reference stands for, such as a game data asset a game imported from a
/// ScriptableObject under its export key.
/// </summary>
public interface IUnityAssetResolver
{
	/// <returns>False when the reference is not one this resolver knows.</returns>
	bool TryResolve(UnityAssetReference reference, out Guid assetId);
}

/// <summary>
/// A reference to a Unity asset as the exporter writes it, <c>{assetPath, key, type}</c>: the asset's path in the Unity
/// project, its export key (<c>ExportKeys.ForAsset</c>: name, GUID prefix and local id, which a game data export uses
/// too) and its full Unity type name.
/// </summary>
public sealed record UnityAssetReference(string? AssetPath, string? Key, string? Type)
{
	/// <summary>Reads <c>{assetPath, key, type}</c>. False for null, a scene object reference or anything else.</summary>
	public static bool TryRead(JsonElement value, [NotNullWhen(true)] out UnityAssetReference? reference)
	{
		reference = null;
		if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("sceneObject", out _))
		{
			return false;
		}

		var path = ReadString(value, "assetPath");
		var key = ReadString(value, "key");
		if (string.IsNullOrEmpty(path) && string.IsNullOrEmpty(key))
		{
			return false;
		}

		reference = new UnityAssetReference(path, key, ReadString(value, "type"));

		return true;
	}

	private static string? ReadString(JsonElement value, string name)
	{
		return value.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;
	}
}

/// <summary>
/// A reference to a GameObject or component in the same scene or prefab, as the exporter writes it:
/// <c>{sceneObject: id, type, componentIndex}</c>. <see cref="ComponentIndex"/> counts the components of
/// <see cref="Type"/> before the referenced one on its GameObject, and is -1 for the GameObject itself.
/// </summary>
internal sealed record UnitySceneObjectReference(string? NodeId, string? Type, int ComponentIndex)
{
	/// <summary>Reads <c>{sceneObject, type, componentIndex}</c>. False for anything else, including asset references.</summary>
	public static bool TryRead(JsonElement value, [NotNullWhen(true)] out UnitySceneObjectReference? reference)
	{
		reference = null;
		if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("sceneObject", out var id) == false)
		{
			return false;
		}

		var type = value.TryGetProperty("type", out var typeValue) && typeValue.ValueKind == JsonValueKind.String
			? typeValue.GetString()
			: null;
		var index = value.TryGetProperty("componentIndex", out var indexValue) && indexValue.ValueKind == JsonValueKind.Number
			? indexValue.GetInt32()
			: -1;
		reference = new UnitySceneObjectReference(id.ValueKind == JsonValueKind.String ? id.GetString() : null, type, index);

		return true;
	}
}

/// <summary>Where a converted component sits; see <see cref="IUnityComponentConverter"/>.</summary>
public enum UnityComponentSite
{
	PrefabAsset,
	PrefabInstance,
	SceneObject
}

/// <summary>
/// The converters a game registers per Unity type, and the resolver for its own assets. Pass it to the importers; an
/// import without it converts only the built-in components (colliders, lights, fog) and reports every game component.
/// </summary>
public sealed class UnityComponentConverters
{
	private readonly Dictionary<string, IUnityComponentConverter> _converters = new(StringComparer.Ordinal);

	/// <param name="assetResolver">
	/// Consulted first for every asset reference a converter resolves; the import's own prefabs and meshes are the
	/// fallback.
	/// </param>
	public UnityComponentConverters(IUnityAssetResolver? assetResolver = null)
	{
		AssetResolver = assetResolver;
	}

	public IUnityAssetResolver? AssetResolver { get; }

	/// <summary>The Unity type names converters are registered for.</summary>
	public IReadOnlyCollection<string> TypeNames => _converters.Keys;

	/// <summary>Registers <paramref name="converter"/> for the Unity component type with this full name, such as <c>World.Door</c>.</summary>
	/// <returns>This, to chain registrations.</returns>
	public UnityComponentConverters Register(string unityTypeName, IUnityComponentConverter converter)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(unityTypeName);
		ArgumentNullException.ThrowIfNull(converter);

		if (_converters.TryAdd(unityTypeName, converter) == false)
		{
			throw new InvalidOperationException($"A converter for '{unityTypeName}' is already registered.");
		}

		return this;
	}

	/// <summary>Registers a converter written as a method.</summary>
	public UnityComponentConverters Register(string unityTypeName, Action<UnityComponentConversionContext> convert)
	{
		ArgumentNullException.ThrowIfNull(convert);

		return Register(unityTypeName, new DelegateConverter(convert));
	}

	public bool TryGet(string unityTypeName, [NotNullWhen(true)] out IUnityComponentConverter? converter)
	{
		return _converters.TryGetValue(unityTypeName, out converter);
	}

	private sealed class DelegateConverter(Action<UnityComponentConversionContext> convert) : IUnityComponentConverter
	{
		public void Convert(UnityComponentConversionContext context)
		{
			convert(context);
		}
	}
}

/// <summary>
/// One Unity component being converted: its exported fields, the entity its GameObject became, and resolvers for the
/// objects and assets its fields refer to.
/// </summary>
public sealed class UnityComponentConversionContext
{
	private readonly IUnityReferenceResolver _resolver;
	private readonly ICollection<string> _warnings;

	internal UnityComponentConversionContext(
		UnityGameComponentExport component,
		UnityNodeExport node,
		UnityComponentSite site,
		World world,
		Entity entity,
		IUnityReferenceResolver resolver,
		ICollection<string> warnings)
	{
		Component = component;
		Node = node;
		Site = site;
		World = world;
		Entity = entity;
		_resolver = resolver;
		_warnings = warnings;
	}

	/// <summary>The exported component: <c>type</c>, <c>enabled</c>, the override flags and <c>fields</c>.</summary>
	public UnityGameComponentExport Component { get; }

	/// <summary>The component's full Unity type name.</summary>
	public string TypeName => Component.Type;

	/// <summary>Whether the MonoBehaviour is enabled in Unity.</summary>
	public bool Enabled => Component.Enabled;

	/// <summary>Its serialized fields, by Unity's field names; see <see cref="UnityGameComponentExport"/>.</summary>
	public JsonElement Fields => Component.Fields;

	/// <summary>The node it sits on, with its name, tag, layer and the other components there.</summary>
	public UnityNodeExport Node { get; }
	public UnityComponentSite Site { get; }

	/// <summary>The world being written: a prefab's while converting a prefab, the scene's otherwise.</summary>
	public World World { get; }

	/// <summary>The entity the component's GameObject became.</summary>
	public Entity Entity { get; }

	/// <summary>A serialized field by its Unity name, or false when the component has none of that name.</summary>
	public bool TryGetField(string name, out JsonElement value)
	{
		if (Fields.ValueKind != JsonValueKind.Object)
		{
			value = default;
			return false;
		}

		return Fields.TryGetProperty(name, out value);
	}

	/// <summary>
	/// The entity a <c>{sceneObject}</c> reference points at: the GameObject's entity, or for a collider the entity that
	/// collider was put on. False for a null reference or one outside the prefab or scene being converted.
	/// </summary>
	public bool TryResolveEntity(JsonElement reference, out Entity entity)
	{
		entity = default;
		if (UnitySceneObjectReference.TryRead(reference, out var sceneObject) == false || sceneObject.NodeId is null)
		{
			return false;
		}

		return _resolver.TryResolveEntity(sceneObject, out entity);
	}

	/// <summary>
	/// <see cref="TryResolveEntity"/>, reporting a reference that does not resolve. Returns the default entity then.
	/// </summary>
	public Entity ResolveEntity(JsonElement reference)
	{
		if (TryResolveEntity(reference, out var entity))
		{
			return entity;
		}

		if (UnitySceneObjectReference.TryRead(reference, out var sceneObject) && sceneObject.NodeId is not null)
		{
			Warn($"its reference to scene object '{sceneObject.NodeId}' did not resolve");
		}

		return default;
	}

	/// <summary>
	/// The WolfEngine asset an <c>{assetPath, key, type}</c> reference stands for: from the game's
	/// <see cref="UnityComponentConverters.AssetResolver"/>, else a prefab or mesh this import converted.
	/// </summary>
	public bool TryResolveAsset(JsonElement reference, out Guid assetId)
	{
		assetId = Guid.Empty;

		return UnityAssetReference.TryRead(reference, out var asset) && _resolver.TryResolveAsset(asset, out assetId);
	}

	/// <summary>
	/// <see cref="TryResolveAsset"/> as an asset reference, reporting a non-null reference that does not resolve. Returns
	/// an empty reference then.
	/// </summary>
	public AssetRef<T> ResolveAsset<T>(JsonElement reference)
	{
		if (TryResolveAsset(reference, out var assetId))
		{
			return new AssetRef<T> { NodeId = assetId };
		}

		if (UnityAssetReference.TryRead(reference, out var asset))
		{
			Warn($"its reference to '{asset.AssetPath ?? asset.Key}' did not resolve");
		}

		return default;
	}

	/// <summary>Adds <paramref name="component"/> to <see cref="Entity"/>, replacing one of its type that is there.</summary>
	public void Set<T>(in T component) where T : struct, IEntityComponent
	{
		World.AddComponent(Entity, component);
	}

	/// <summary>Adds a line to the import's warnings, naming this component and its node.</summary>
	public void Warn(string message)
	{
		_warnings.Add($"{TypeName} on '{Node.Name}' ({Node.Id}): {message}.");
	}
}

/// <summary>Resolves the references of one prefab's or scene's components.</summary>
internal interface IUnityReferenceResolver
{
	bool TryResolveEntity(UnitySceneObjectReference reference, out Entity entity);

	bool TryResolveAsset(UnityAssetReference reference, out Guid assetId);
}
