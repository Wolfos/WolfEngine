using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Gameplay;

/// <summary>
/// A field that refers to a <see cref="SceneEntityTarget"/> entity in any scene, such as the overworld exit a dungeon
/// door leads to. It holds the target's scene and its persistent scene GUID.
/// </summary>
/// <remarks>
/// <para>
/// The reference resolves only while the target's scene and cell are loaded; see <see cref="TryResolve"/>. To go to a
/// target that isn't loaded, look it up in <see cref="ISceneEntityTargetDirectory"/>, which knows every target's
/// cell, pose and name without loading anything, then load its scene with <see cref="ISceneLoadService"/>.
/// </para>
/// <para>The editor's picker lists the marked entities of every scene in the project.</para>
/// </remarks>
public struct SceneEntityRef : IEquatable<SceneEntityRef>
{
	/// <summary>The scene the target is saved in.</summary>
	public AssetRef<SceneAsset> Scene;

	/// <summary>The target entity's persistent scene GUID.</summary>
	public Guid Target;

	public SceneEntityRef(Guid sceneId, Guid target)
	{
		Scene = new AssetRef<SceneAsset>
		{
			NodeId = sceneId
		};
		Target = target;
	}

	/// <summary>Whether both the scene and the target are set. It says nothing about whether the target exists.</summary>
	[JsonIgnore]
	public readonly bool IsSet => Scene.IsValid && Target != Guid.Empty;

	/// <summary>
	/// Finds the target in <paramref name="world"/>. Returns false when the reference is unset, or when the target's
	/// scene or cell isn't loaded in this world, or the target was destroyed or lost its <see cref="SceneEntityTarget"/>.
	/// </summary>
	public readonly bool TryResolve(World world, out Entity entity)
	{
		ArgumentNullException.ThrowIfNull(world);

		entity = default;
		if (IsSet == false)
		{
			return false;
		}

		if (world.SceneTargets.TryGetEntry(Target, out var entry) == false)
		{
			return false;
		}

		// A world loaded without scene ids, such as a test fixture, can't tell scenes apart; the GUID alone decides.
		if (entry.SceneId != Guid.Empty && entry.SceneId != Scene.NodeId)
		{
			return false;
		}

		entity = entry.Entity;
		return true;
	}

	public readonly bool Equals(SceneEntityRef other)
	{
		return Scene.NodeId == other.Scene.NodeId && Target == other.Target;
	}

	public readonly override bool Equals(object? obj)
	{
		return obj is SceneEntityRef other && Equals(other);
	}

	public readonly override int GetHashCode()
	{
		return HashCode.Combine(Scene.NodeId, Target);
	}

	public readonly override string ToString()
	{
		return IsSet
			? $"{Scene.NodeId:D}/{Target:D}"
			: "None";
	}

	public static bool operator ==(SceneEntityRef left, SceneEntityRef right) => left.Equals(right);

	public static bool operator !=(SceneEntityRef left, SceneEntityRef right) => left.Equals(right) == false;
}

/// <summary>
/// A target as its scene's cooked target table describes it: where it is and what it's called, known without loading
/// the scene.
/// </summary>
/// <param name="CellId">The scene cell that holds the target. Load it before resolving a reference to the target.</param>
/// <param name="Position">World-space position as saved in the scene.</param>
/// <param name="Rotation">World-space rotation as saved in the scene.</param>
public readonly record struct SceneEntityTargetInfo(
	Guid SceneId,
	Guid EntityId,
	Guid CellId,
	string Name,
	Vector3 Position,
	Quaternion Rotation)
{
	public SceneEntityRef ToReference() => new(SceneId, EntityId);
}

/// <summary>
/// Every scene's target table, for gameplay that needs a target before its scene is loaded: placing the player at a
/// target while its cell loads, choosing the cell to load, or listing fast-travel destinations.
/// </summary>
/// <remarks>
/// The standalone runtime reads the tables the build cooked into each scene manifest. Editor Play mode reads the
/// authored scenes, with the open scene's unsaved changes, so both give the same answers. Resolve it from the service
/// provider passed to <see cref="IGameplayModule.CreateSystems"/>.
/// </remarks>
public interface ISceneEntityTargetDirectory
{
	/// <summary>The targets of one scene, or an empty list when the scene has none or doesn't exist.</summary>
	IReadOnlyList<SceneEntityTargetInfo> GetTargets(AssetRef<SceneAsset> scene);

	/// <summary>Looks up the target a reference points to. Returns false when it is unset or the target is missing.</summary>
	bool TryGetTarget(SceneEntityRef reference, out SceneEntityTargetInfo target);
}
