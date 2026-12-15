using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using WolfEngine.Mathematics;

namespace WolfEngine.Editor;

public sealed class Cell
{
	public const int CurrentVersion = 1;
	public const string FileExtension = ".cell.json";

	public int Version { get; set; } = CurrentVersion;
	public List<SavedEntity> Entities { get; set; } = [];
}

public sealed class SavedEntity
{
	public Guid EntityId { get; set; }
	public Guid? ParentEntityId { get; set; }
	public bool HasName { get; set; }
	public string Name { get; set; } = string.Empty;
	public bool Enabled { get; set; } = true;
	public string Icon { get; set; } = string.Empty;
	public Matrix4x4? LocalTransform { get; set; }
	public List<SavedPrefabLink> PrefabSourcePath { get; set; } = [];
	public SavedPrefabOverrides PrefabOverrides { get; set; } = new();
	public List<SavedComponent> Components { get; set; } = [];
}

public sealed class SavedComponent
{
	public string Type { get; set; } = string.Empty;
	public string TypeId { get; set; } = string.Empty;

	/// <summary>The component's own enabled setting (see <c>World.SetEnabled&lt;T&gt;</c>).</summary>
	[JsonIgnore]
	public bool Enabled { get; set; } = true;

	/// <summary>Writes <see cref="Enabled"/> only when it is false, so files of enabled components stay as they were.</summary>
	[JsonPropertyName(nameof(Enabled))]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? SerializedEnabled
	{
		get => Enabled ? null : false;
		set => Enabled = value ?? true;
	}

	public JsonElement Data { get; set; }
}

public sealed class SavedPrefabLink
{
	public Guid PrefabAssetId { get; set; }
	public Guid PrefabEntityId { get; set; }
}

public sealed class SavedPrefabOverrides
{
	public bool Name { get; set; }
	public bool Enabled { get; set; }
	public bool LocalTransform { get; set; }
	public List<string> ComponentTypeIds { get; set; } = [];

	/// <summary>
	/// The components whose own enabled setting the instance overrides, apart from their data. Null when there are none,
	/// so files without such overrides stay as they were.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public List<string>? EnabledComponentTypeIds { get; set; }

	public bool HasComponentOverride(string componentTypeId)
	{
		return Contains(ComponentTypeIds, componentTypeId);
	}

	public bool HasComponentEnabledOverride(string componentTypeId)
	{
		return EnabledComponentTypeIds is not null && Contains(EnabledComponentTypeIds, componentTypeId);
	}

	private static bool Contains(List<string> typeIds, string componentTypeId)
	{
		for (var i = 0; i < typeIds.Count; i++)
		{
			if (string.Equals(typeIds[i], componentTypeId, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}
}

public readonly struct SceneCellKey : IEquatable<SceneCellKey>
{
	public SceneCellKey(bool isGlobal, Int2 coordinates)
	{
		IsGlobal = isGlobal;
		Coordinates = coordinates;
	}

	public bool IsGlobal { get; }
	public Int2 Coordinates { get; }

	public static SceneCellKey Global => new(true, Int2.Zero);
	public static SceneCellKey Spatial(Int2 coordinates) => new(false, coordinates);

	public bool Equals(SceneCellKey other) => IsGlobal == other.IsGlobal && Coordinates.Equals(other.Coordinates);

	public override bool Equals(object? obj) => obj is SceneCellKey other && Equals(other);

	public override int GetHashCode() => HashCode.Combine(IsGlobal, Coordinates);

	public static bool operator ==(SceneCellKey left, SceneCellKey right) => left.Equals(right);
	public static bool operator !=(SceneCellKey left, SceneCellKey right) => left.Equals(right) == false;
}
