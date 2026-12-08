using WolfEngine.ECS;

namespace WolfEngine.Gameplay;

/// <summary>
/// Marks an entity, usually the player, that a streaming scene keeps the surrounding cells loaded for. A world without
/// one streams around its active cameras instead. See docs/cell-streaming.md.
/// </summary>
public struct CellStreamingSource : IEntityComponent
{
}
