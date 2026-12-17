using WolfEngine.ECS;
using WolfEngine.Serialization;

namespace WolfEngine.Gameplay;

/// <summary>One spatial cell of a streaming scene.</summary>
internal readonly record struct StreamingCell(int X, int Y, Guid CellId);

/// <summary>Where a <see cref="CellStreamer"/> gets its cells: a cooked game's packs, or the editor's captured scene.</summary>
internal interface ICellSource
{
	/// <summary>Reads a cell and loads what it uses. Called from a background thread, for several cells at once.</summary>
	CellContent Read(StreamingCell cell);

	/// <summary>The entity that isn't part of any streamed cell, such as one of the global cell, saved as <paramref name="id"/>.</summary>
	Entity ResolveGlobalEntity(Guid id);

	/// <summary>The streamer created an entity of <paramref name="cell"/>; it has no components yet.</summary>
	void OnEntityCreated(StreamingCell cell, CellContent content, int index, Entity entity)
	{
	}

	/// <summary>The streamer destroyed an entity it created.</summary>
	void OnEntityDestroyed(Entity entity)
	{
	}
}

/// <summary>
/// A cell that has been read and can be put into a world one entity at a time. All but the constructor is called from
/// the thread that updates the world.
/// </summary>
internal abstract class CellContent
{
	/// <summary>Keeps the cell's assets loaded. Disposed when the cell unloads, from any thread.</summary>
	public IDisposable? Assets { get; init; }

	public abstract int EntityCount { get; }

	public abstract Guid GetEntityId(int index);

	public abstract Guid? GetParentId(int index);

	/// <summary>Whether the entity was saved enabled.</summary>
	public abstract bool IsEnabled(int index);

	/// <summary>Gives the entity its name and transform.</summary>
	public abstract void Initialize(World world, int index, Entity entity);

	/// <summary>Adds the entity's components. Every entity of the cell exists by now, so references resolve.</summary>
	public abstract void AddComponents(World world, int index, Entity entity, IEntityReferenceDecoder references);
}
