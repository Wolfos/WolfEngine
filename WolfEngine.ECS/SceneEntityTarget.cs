namespace WolfEngine.ECS;

/// <summary>
/// Marks an entity that other scenes may refer to with a <c>SceneEntityRef</c>, such as a dungeon exit, a fast-travel
/// destination or an AI marker.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Id"/> is the entity's own persistent scene GUID. It is never an authored value: the cooker writes it,
/// editor Play mode fills it from the scene's entity ids, and the inspector shows it read-only. Duplicating a marked
/// entity or placing a marked prefab therefore gives the copy its own id, and two targets can't collide.
/// </para>
/// <para>
/// Loading a scene registers its targets with the world, so a <c>SceneEntityRef</c> to one resolves while its cell is
/// loaded. Entities spawned at runtime have no scene GUID and can't be targets.
/// </para>
/// </remarks>
[DefaultIcon("location")]
public struct SceneEntityTarget : IEntityComponent
{
	/// <summary>The entity's persistent scene GUID, filled in when the scene is cooked or enters Play mode.</summary>
	public Guid Id;
}

/// <summary>A registered target: the entity, and the scene and cell that loaded it.</summary>
internal readonly record struct SceneEntityTargetEntry(Entity Entity, Guid SceneId, Guid CellId);

/// <summary>
/// A world's index from scene GUID to loaded <see cref="SceneEntityTarget"/> entity. Only marked entities are indexed,
/// so it holds a few hundred entries rather than every tree and wall.
/// </summary>
/// <remarks>
/// The scene loader adds each target as its cell loads, and a cell streamer calls <see cref="RemoveCell"/> when a cell
/// unloads. The ECS has no component add or remove callbacks, so every lookup checks that the entity is still alive,
/// still has the component and still has the same id, and drops the entry if not. A target destroyed by gameplay
/// therefore stops resolving without anyone telling the index.
/// </remarks>
internal sealed class SceneEntityTargetIndex
{
	private readonly World _world;
	private readonly Dictionary<Guid, SceneEntityTargetEntry> _entries = new();
	private readonly List<Guid> _removals = new();

	internal SceneEntityTargetIndex(World world)
	{
		_world = world;
	}

	/// <summary>The number of registered entries, including any that have gone stale but were not looked up since.</summary>
	public int Count => _entries.Count;

	/// <summary>
	/// Registers a loaded target. The entity must have a <see cref="SceneEntityTarget"/> whose id is
	/// <paramref name="id"/>.
	/// </summary>
	/// <exception cref="InvalidOperationException">Another live target already has this id.</exception>
	public void Add(Guid id, Entity entity, Guid sceneId, Guid cellId)
	{
		if (id == Guid.Empty)
		{
			throw new ArgumentException("A scene entity target needs a non-empty id.", nameof(id));
		}

		if (IsCurrent(id, entity) == false)
		{
			throw new ArgumentException(
				$"Entity {entity.Index}:{entity.Generation} is not a live {nameof(SceneEntityTarget)} with id '{id:D}'.",
				nameof(entity));
		}

		if (_entries.TryGetValue(id, out var existing) &&
		    existing.Entity != entity &&
		    IsCurrent(id, existing.Entity))
		{
			throw new InvalidOperationException(
				$"Scene entity target '{id:D}' is already loaded as entity {existing.Entity.Index}:{existing.Entity.Generation}.");
		}

		_entries[id] = new SceneEntityTargetEntry(entity, sceneId, cellId);
	}

	/// <summary>Finds the loaded target with this id. Returns false when it isn't loaded or no longer exists.</summary>
	public bool TryGet(Guid id, out Entity entity)
	{
		if (TryGetEntry(id, out var entry))
		{
			entity = entry.Entity;
			return true;
		}

		entity = default;
		return false;
	}

	/// <summary>Finds the loaded target with this id, with the scene and cell that loaded it.</summary>
	public bool TryGetEntry(Guid id, out SceneEntityTargetEntry entry)
	{
		if (_entries.TryGetValue(id, out entry) == false)
		{
			return false;
		}

		if (IsCurrent(id, entry.Entity))
		{
			return true;
		}

		_entries.Remove(id);
		entry = default;
		return false;
	}

	/// <summary>Forgets every target loaded by this cell. Returns how many entries were removed.</summary>
	internal int RemoveCell(Guid cellId)
	{
		_removals.Clear();
		foreach (var (id, entry) in _entries)
		{
			if (entry.CellId == cellId)
			{
				_removals.Add(id);
			}
		}

		for (var i = 0; i < _removals.Count; i++)
		{
			_entries.Remove(_removals[i]);
		}

		return _removals.Count;
	}

	/// <summary>Copies every live entry into <paramref name="entries"/>, dropping stale ones.</summary>
	public void GetAll(List<(Guid Id, SceneEntityTargetEntry Entry)> entries)
	{
		ArgumentNullException.ThrowIfNull(entries);

		entries.Clear();
		_removals.Clear();
		foreach (var (id, entry) in _entries)
		{
			if (IsCurrent(id, entry.Entity))
			{
				entries.Add((id, entry));
			}
			else
			{
				_removals.Add(id);
			}
		}

		for (var i = 0; i < _removals.Count; i++)
		{
			_entries.Remove(_removals[i]);
		}
	}

	internal void Clear()
	{
		_entries.Clear();
	}

	private bool IsCurrent(Guid id, Entity entity)
	{
		return _world.IsAlive(entity) &&
		       _world.HasComponent<SceneEntityTarget>(entity) &&
		       _world.GetComponent<SceneEntityTarget>(entity).Id == id;
	}
}
