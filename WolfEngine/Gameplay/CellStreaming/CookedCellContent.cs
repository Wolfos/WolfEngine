using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Serialization;

namespace WolfEngine.Gameplay;

/// <summary>Streams a cooked game's cells.</summary>
/// <param name="read">Reads a cooked cell's bytes by its asset id, from any thread.</param>
/// <param name="globalEntities">Finds the entities of the scene's global cell.</param>
/// <param name="loadAssets">
/// Loads the assets a cell uses by the cell's asset id, from any thread, and keeps them loaded until the result is
/// disposed. Without it, they load when the cell's entities are created.
/// </param>
internal sealed class CookedCellSource(
	Func<Guid, byte[]> read,
	IEntityReferenceDecoder globalEntities,
	Func<Guid, IDisposable>? loadAssets = null) : ICellSource
{
	public CellContent Read(StreamingCell cell)
	{
		var content = CookedSceneCell.Read(read(cell.CellId), cell.CellId);

		return new CookedCellContent(content)
		{
			Assets = loadAssets?.Invoke(cell.CellId)
		};
	}

	public Entity ResolveGlobalEntity(Guid id)
	{
		return globalEntities.Decode(id);
	}
}

internal sealed class CookedCellContent(CookedSceneCell cell) : CellContent
{
	public override int EntityCount => cell.Entities.Count;

	public override Guid GetEntityId(int index)
	{
		return cell.Entities[index].EntityId;
	}

	public override Guid? GetParentId(int index)
	{
		return cell.Entities[index].ParentEntityId;
	}

	public override bool IsEnabled(int index)
	{
		return cell.Entities[index].Enabled;
	}

	public override void Initialize(World world, int index, Entity entity)
	{
		CookedSceneCell.InitializeEntity(world, cell.Entities[index], entity);
	}

	public override void AddComponents(World world, int index, Entity entity, IEntityReferenceDecoder references)
	{
		CookedSceneCell.AddComponents(world, cell.Entities[index], entity, references);
	}
}
