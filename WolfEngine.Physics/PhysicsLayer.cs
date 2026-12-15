using System.Numerics;
using System.Reflection;

namespace WolfEngine.Physics;

/// <summary>
/// One of the 32 physics layers a collider can be on, by index and name. A game declares its layers once, as static
/// readonly fields, and builds masks from them instead of writing bits:
/// <code>
/// public static class Layers
/// {
///     public static readonly PhysicsLayer Interactable = new(6, "Interactable");
///     public static readonly PhysicsLayer Player = new(9, "Player");
/// }
///
/// var mask = Layers.Interactable | Layers.Npc;
/// </code>
/// The editor finds these fields in the gameplay assembly and shows the names wherever a field is marked
/// <see cref="PhysicsLayerAttribute"/> or <see cref="PhysicsLayerMaskAttribute"/>, as <see cref="CollisionFilter"/>'s are.
/// </summary>
public readonly struct PhysicsLayer : IEquatable<PhysicsLayer>
{
	/// <summary>How many layers there are, and so the highest index plus one.</summary>
	public const int Count = (int)CollisionFilter.MaxLayer + 1;

	/// <summary>Layer 0, where every collider is until its <see cref="CollisionFilter"/> says otherwise.</summary>
	public static readonly PhysicsLayer Default = new(0, "Default");

	/// <summary>The layer stored at <paramref name="index"/>, from 0 to 31, called <paramref name="name"/>.</summary>
	public PhysicsLayer(int index, string name)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(index);
		ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);

		Index = index;
		Name = name;
	}

	public int Index { get; }

	public string Name { get; }

	/// <summary>The value <see cref="CollisionFilter.Layer"/> holds for this layer.</summary>
	public uint Value => (uint)Index;

	/// <summary>A mask holding only this layer.</summary>
	public PhysicsLayerMask Mask => new(1u << Index);

	public bool Equals(PhysicsLayer other) => Index == other.Index;

	public override bool Equals(object? obj) => obj is PhysicsLayer other && Equals(other);

	public override int GetHashCode() => Index;

	public override string ToString() => Name is null ? $"Layer {Index}" : Name;

	public static implicit operator PhysicsLayerMask(PhysicsLayer layer) => layer.Mask;

	public static PhysicsLayerMask operator |(PhysicsLayer left, PhysicsLayer right) => left.Mask | right.Mask;

	public static bool operator ==(PhysicsLayer left, PhysicsLayer right) => left.Equals(right);

	public static bool operator !=(PhysicsLayer left, PhysicsLayer right) => left.Equals(right) == false;
}

/// <summary>
/// A set of <see cref="PhysicsLayer"/>s, as a query's layer mask or <see cref="CollisionFilter.CollidesWith"/> holds
/// one. It converts to the <see cref="uint"/> those take, so a mask built from layers passes straight to a raycast.
/// </summary>
public readonly record struct PhysicsLayerMask(uint Value)
{
	public static PhysicsLayerMask Everything => new(uint.MaxValue);

	public static PhysicsLayerMask Nothing => new(0);

	public bool Contains(PhysicsLayer layer) => (Value & (1u << layer.Index)) != 0;

	/// <summary>This mask without the layers in <paramref name="excluded"/>.</summary>
	public PhysicsLayerMask Except(PhysicsLayerMask excluded) => new(Value & ~excluded.Value);

	public int Count => BitOperations.PopCount(Value);

	public static implicit operator uint(PhysicsLayerMask mask) => mask.Value;

	public static PhysicsLayerMask operator |(PhysicsLayerMask left, PhysicsLayerMask right) => new(left.Value | right.Value);

	public static PhysicsLayerMask operator &(PhysicsLayerMask left, PhysicsLayerMask right) => new(left.Value & right.Value);
}

/// <summary>Marks a <see cref="uint"/> field that holds a <see cref="PhysicsLayer"/> index, so the editor picks it by name.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class PhysicsLayerAttribute : Attribute;

/// <summary>Marks a <see cref="uint"/> field that holds a <see cref="PhysicsLayerMask"/>, so the editor ticks layers by name.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class PhysicsLayerMaskAttribute : Attribute;

/// <summary>
/// The layers an assembly declares, found as the static readonly <see cref="PhysicsLayer"/> fields of its types, with
/// <see cref="PhysicsLayer.Default"/>. Two names for one index are a mistake the game must fix; the declaration in the
/// type whose full name sorts first wins, so the choice is stable, and the other is reported in <see cref="Conflicts"/>.
/// </summary>
public sealed class PhysicsLayerCatalog
{
	private readonly string?[] _names = new string?[PhysicsLayer.Count];
	private readonly List<string> _conflicts = [];

	public static PhysicsLayerCatalog EngineOnly { get; } = Discover([]);

	private PhysicsLayerCatalog()
	{
		Add(PhysicsLayer.Default, "WolfEngine");
	}

	/// <summary>Messages naming each index two declarations gave different names to.</summary>
	public IReadOnlyList<string> Conflicts => _conflicts;

	/// <summary>The declared name of layer <paramref name="index"/>, or null where nothing declares it.</summary>
	public string? GetName(int index)
	{
		return index is >= 0 and < PhysicsLayer.Count ? _names[index] : null;
	}

	/// <summary>The declared name of layer <paramref name="index"/>, or "Layer N" where nothing declares it.</summary>
	public string GetDisplayName(int index)
	{
		return GetName(index) ?? $"Layer {index}";
	}

	/// <summary>The declared layers, by index.</summary>
	public IEnumerable<PhysicsLayer> Layers
	{
		get
		{
			for (var i = 0; i < PhysicsLayer.Count; i++)
			{
				if (_names[i] is { } name)
				{
					yield return new PhysicsLayer(i, name);
				}
			}
		}
	}

	/// <summary>
	/// Describes <paramref name="mask"/> by name: "Everything", "Nothing", or the layers it holds. Undeclared layers
	/// in it read "Layer N".
	/// </summary>
	public string Describe(uint mask)
	{
		if (mask == uint.MaxValue)
		{
			return "Everything";
		}

		if (mask == 0)
		{
			return "Nothing";
		}

		var names = new List<string>();
		for (var i = 0; i < PhysicsLayer.Count; i++)
		{
			if ((mask & (1u << i)) != 0)
			{
				names.Add(GetDisplayName(i));
			}
		}

		return string.Join(", ", names);
	}

	/// <summary>
	/// Reads the layers declared in <paramref name="assemblies"/>. Running a declaring type's static constructor is
	/// how its fields get their values, so this runs those of the types that declare layers.
	/// </summary>
	public static PhysicsLayerCatalog Discover(IEnumerable<Assembly> assemblies)
	{
		ArgumentNullException.ThrowIfNull(assemblies);

		var catalog = new PhysicsLayerCatalog();
		foreach (var assembly in assemblies)
		{
			foreach (var type in GetLoadableTypes(assembly).OrderBy(type => type.FullName, StringComparer.Ordinal))
			{
				if (type.ContainsGenericParameters)
				{
					continue;
				}

				foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
				{
					if (field.FieldType != typeof(PhysicsLayer) ||
					    field.IsInitOnly == false ||
					    field.DeclaringType != type)
					{
						continue;
					}

					if (field.GetValue(null) is PhysicsLayer layer &&
					    layer.Name is not null)
					{
						catalog.Add(layer, $"{type.FullName}.{field.Name}");
					}
				}
			}
		}

		return catalog;
	}

	private void Add(PhysicsLayer layer, string source)
	{
		var existing = _names[layer.Index];
		if (existing is null)
		{
			_names[layer.Index] = layer.Name;
			return;
		}

		if (string.Equals(existing, layer.Name, StringComparison.Ordinal) == false)
		{
			_conflicts.Add($"Physics layer {layer.Index} is declared as both '{existing}' and '{layer.Name}' ({source}).");
		}
	}

	private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
	{
		try
		{
			return assembly.GetTypes();
		}
		catch (ReflectionTypeLoadException exception)
		{
			return exception.Types.Where(type => type is not null)!;
		}
	}
}
