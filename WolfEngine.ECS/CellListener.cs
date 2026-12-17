namespace WolfEngine.ECS;

/// <summary>A streamed entity and the persistent id its scene saved it under.</summary>
public readonly record struct StreamedEntity(Guid Id, Entity Entity);

/// <summary>A spatial cell that is loaded: where it is in its scene and the entities it loaded.</summary>
/// <param name="Entities">
/// Parents before their children. Entities gameplay destroyed since the cell loaded are still listed; check
/// <see cref="World.IsAlive"/>.
/// </param>
public sealed record LoadedCell(Guid SceneId, Guid CellId, int X, int Y, IReadOnlyList<StreamedEntity> Entities);

/// <summary>
/// A system that hears when a streamed cell comes and goes, such as one that remembers which chests were opened. A cell
/// always loads as it was authored, so state that must survive is stored when the cell unloads and applied when it loads,
/// keyed by <see cref="StreamedEntity.Id"/> or an id of the game's own.
/// </summary>
/// <remarks>
/// Only cells of a streaming scene are reported. The global cell is not, and neither are the cells still loaded when
/// the world itself goes away; save those from <c>IGameplayModule.OnUnloading</c>.
/// </remarks>
public interface ICellListener : ISystem
{
	/// <summary>Every entity of the cell exists and is enabled. Called once per load.</summary>
	void OnCellLoaded(World world, LoadedCell cell);

	/// <summary>The cell's entities are about to be destroyed. Called only for a cell that had finished loading.</summary>
	void OnCellUnloading(World world, LoadedCell cell);
}
