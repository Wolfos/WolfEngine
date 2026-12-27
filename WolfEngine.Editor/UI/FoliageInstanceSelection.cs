using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>
/// One selected placed foliage instance. Instances are not entities, so the selection names the terrain entity and the
/// instance's id in that terrain's foliage. An id only holds until its cell is edited, so this also keeps the cell it was
/// made from: cells are immutable, and a terrain that has another one there has been edited since. Held by
/// <see cref="EditorGui"/>, which keeps it and the entity selection exclusive. See docs/foliage.md.
/// </summary>
internal sealed class FoliageInstanceSelection
{
	/// <summary>
	/// How far apart, in metres on the ground, the same instance may read before and after its cell was packed again.
	/// </summary>
	private const float SamePositionTolerance = 0.02f;

	private FoliageInstanceSelection(
		EditorScene scene,
		Entity terrain,
		Guid terrainAssetId,
		FoliageInstanceId id,
		TerrainFoliageCell cell, Guid owner = default)
	{
		SplineOwner = owner;
		Scene = scene;
		Terrain = terrain;
		TerrainAssetId = terrainAssetId;
		Id = id;
		Cell = cell;
	}

	public Guid SplineOwner { get; }

	public EditorScene Scene { get; }

	/// <summary>The entity with the terrain the instance is placed on.</summary>
	public Entity Terrain { get; }

	public Guid TerrainAssetId { get; }

	public FoliageInstanceId Id { get; }

	private TerrainFoliageCell Cell { get; }

	/// <summary>The instance, in the terrain entity's local space.</summary>
	public FoliageInstance Instance => Cell.GetInstance(Id.Index);

	/// <summary>The instance's foliage type, or an unset reference when the terrain no longer lists it.</summary>
	public AssetRef<FoliageType> Type
	{
		get
		{
			var typeIndex = Instance.TypeIndex;

			return TryGetFoliage(Scene, Terrain, SplineOwner != Guid.Empty, out _, out var foliage) && typeIndex < foliage.Types.Count
				? foliage.Types[typeIndex]
				: default;
		}
	}

	/// <summary>Where the terrain entity puts the instance's space: local positions and rotations go through this.</summary>
	public Matrix4x4 TerrainLocalToWorld => Scene.World.GetComponent<WorldTransform>(Terrain).LocalToWorld;

	public static bool TryCreate(
		EditorScene scene,
		Entity terrain,
		FoliageInstanceId id,
		[NotNullWhen(true)] out FoliageInstanceSelection? selection,
		Guid owner = default)
	{
		ArgumentNullException.ThrowIfNull(scene);

		selection = null;
		if (TryGetFoliage(scene, terrain, owner != Guid.Empty, out var terrainAssetId, out var foliage) == false ||
		    foliage.GetCell(id.Cell) is not { } cell ||
		    (uint)id.Index >= (uint)cell.InstanceCount)
		{
			return false;
		}

		selection = new FoliageInstanceSelection(scene, terrain, terrainAssetId, id, cell, owner);

		return true;
	}

	/// <summary>
	/// The same instance as the terrain holds it now. An edit of its cell, such as a brush stroke or a sculpt it
	/// followed, can renumber it or change its height, so it is looked for where it stood; one that was erased is gone.
	/// </summary>
	internal bool TryRefresh(EditorScene scene, [NotNullWhen(true)] out FoliageInstanceSelection? current)
	{
		current = null;
		if (ReferenceEquals(scene, Scene) == false ||
		    TryGetFoliage(scene, Terrain, SplineOwner != Guid.Empty, out var terrainAssetId, out var foliage) == false ||
		    terrainAssetId != TerrainAssetId ||
		    foliage.GetCell(Id.Cell) is not { } cell)
		{
			return false;
		}

		if (ReferenceEquals(cell, Cell))
		{
			current = this;
			return true;
		}

		// Generated slots can be reassigned to another row on rebuild.
		if (SplineOwner != Guid.Empty || TryFindIndex(cell, out var index) == false)
		{
			return false;
		}

		current = new FoliageInstanceSelection(scene, Terrain, terrainAssetId, Id with { Index = index }, cell);

		return true;
	}

	private bool TryFindIndex(TerrainFoliageCell cell, out int index)
	{
		var previous = Instance;
		var closest = SamePositionTolerance;
		index = -1;

		for (var i = 0; i < cell.InstanceCount; i++)
		{
			var candidate = cell.GetInstance(i);
			if (candidate.TypeIndex != previous.TypeIndex) continue;

			var distance = Vector2.Distance(
				new Vector2(candidate.Position.X, candidate.Position.Z),
				new Vector2(previous.Position.X, previous.Position.Z));
			if (distance < closest)
			{
				closest = distance;
				index = i;
			}
		}

		return index >= 0;
	}

	private static bool TryGetFoliage(
		EditorScene scene,
		Entity terrain,
		bool generated,
		out Guid terrainAssetId,
		[NotNullWhen(true)] out TerrainFoliageData? foliage)
	{
		terrainAssetId = default;
		foliage = null;
		var world = scene.World;
		if (world.IsAlive(terrain) == false ||
		    world.HasComponent<TerrainComponent>(terrain) == false ||
		    world.HasComponent<WorldTransform>(terrain) == false)
		{
			return false;
		}

		ref var component = ref world.GetComponent<TerrainComponent>(terrain);
		if ((generated ? component.ModifierPreview : component.TerrainAsset.Asset) is not { } terrainAsset)
		{
			return false;
		}

		terrainAssetId = component.TerrainAsset.NodeId;
		foliage = terrainAsset.Foliage;

		return true;
	}
}
