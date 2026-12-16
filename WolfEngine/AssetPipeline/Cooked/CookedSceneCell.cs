using WolfEngine.ECS;
using WolfEngine.Serialization;

namespace WolfEngine.AssetPipeline;

/// <summary>A scene cell cooked to binary: the entities of one cell and their components.</summary>
internal sealed class CookedSceneCell
{
	public const int CurrentVersion = 1;

	private static readonly uint Magic = CookedFileHeader.Tag('W', 'C', 'E', 'L');

	private CookedSceneCell(IReadOnlyList<CookedEntity> entities, Guid cellId)
	{
		Entities = entities;
		CellId = cellId;
	}

	public IReadOnlyList<CookedEntity> Entities { get; }

	/// <summary>The cell's asset id, which the targets it loads are registered under. Empty when the reader didn't say.</summary>
	public Guid CellId { get; }

	public static byte[] Write(IReadOnlyList<CookedEntity> entities)
	{
		ArgumentNullException.ThrowIfNull(entities);

		var writer = new BinaryAssetWriter(4096);
		CookedFileHeader.Write(writer, Magic, CurrentVersion);
		CookedEntityTable.Write(writer, entities);

		return writer.ToArray();
	}

	/// <summary>Reads a cooked cell. Component data refers into <paramref name="data"/>, which must not be modified.</summary>
	/// <param name="cellId">The cell's asset id, so that unloading the cell can forget its targets.</param>
	public static CookedSceneCell Read(byte[] data, Guid cellId = default)
	{
		ArgumentNullException.ThrowIfNull(data);

		var reader = new BinaryAssetReader(data);
		CookedFileHeader.Read(ref reader, Magic, CurrentVersion, "scene cell");
		var entities = CookedEntityTable.Read(ref reader, data);
		if (reader.IsAtEnd == false)
		{
			throw new InvalidDataException($"The cooked scene cell has {reader.Remaining} unexpected bytes after its entities.");
		}

		return new CookedSceneCell(entities, cellId);
	}

	/// <summary>
	/// Creates every entity of <paramref name="cells"/> in <paramref name="world"/>, then adds their components and
	/// parents. Entity references resolve across all the cells, so a reference into another cell of the same scene
	/// finds its target; a reference to an entity that is not loaded becomes the invalid entity.
	/// </summary>
	/// <remarks>
	/// Every <see cref="SceneEntityTarget"/> gets its entity's scene GUID as its id and is registered in
	/// <see cref="World.SceneTargets"/> under <paramref name="sceneId"/> and its cell's <see cref="CellId"/>.
	/// </remarks>
	/// <returns>Finds the created entities by the id they were saved under.</returns>
	public static IEntityReferenceDecoder Instantiate(World world, IReadOnlyList<CookedSceneCell> cells, Guid sceneId = default)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(cells);

		var entities = new SceneEntityReferences();
		for (var cellIndex = 0; cellIndex < cells.Count; cellIndex++)
		{
			var cellEntities = cells[cellIndex].Entities;
			for (var i = 0; i < cellEntities.Count; i++)
			{
				var saved = cellEntities[i];
				var entity = world.CreateEntity();
				InitializeEntity(world, saved, entity);
				world.SetEnabled(entity, saved.Enabled);
				entities.Add(saved.EntityId, entity);
			}
		}

		for (var cellIndex = 0; cellIndex < cells.Count; cellIndex++)
		{
			var cellEntities = cells[cellIndex].Entities;
			for (var i = 0; i < cellEntities.Count; i++)
			{
				var saved = cellEntities[i];
				var entity = entities.Decode(saved.EntityId);
				AddComponents(world, saved, entity, entities);
				if (saved.ParentEntityId is { } parentId)
				{
					var parent = entities.Decode(parentId);
					if (parent.IsValid)
					{
						world.SetParent(entity, parent);
					}
				}

				if (world.HasComponent<SceneEntityTarget>(entity))
				{
					world.GetComponent<SceneEntityTarget>(entity).Id = saved.EntityId;
					world.SceneTargets.Add(saved.EntityId, entity, sceneId, cells[cellIndex].CellId);
				}
			}
		}

		return entities;
	}

	/// <summary>Gives <paramref name="entity"/> the name and transform <paramref name="saved"/> has.</summary>
	internal static void InitializeEntity(World world, CookedEntity saved, Entity entity)
	{
		if (saved.Name is not null)
		{
			world.AddComponent(entity, new NameComponent { Name = saved.Name });
		}

		if (saved.LocalTransform is { } transform)
		{
			world.AddTransform(entity, transform);
		}
	}

	/// <summary>Gives <paramref name="entity"/> the components <paramref name="saved"/> has.</summary>
	internal static void AddComponents(World world, CookedEntity saved, Entity entity, IEntityReferenceDecoder references)
	{
		for (var i = 0; i < saved.Components.Count; i++)
		{
			var component = saved.Components[i];
			var reader = new BinaryAssetReader(component.Data.Span, references);
			component.ReadAndAdd(ref reader, world, entity);
			EnsureFullyRead(ref reader, component, saved.EntityId);
		}
	}

	internal static void EnsureFullyRead(ref BinaryAssetReader reader, CookedComponent component, Guid entityId)
	{
		if (reader.IsAtEnd)
		{
			return;
		}

		throw new InvalidDataException(
			$"Component '{component.Type.Key}' on entity '{entityId}' left {reader.Remaining} bytes unread; " +
			"the cooked data does not match this build's serializer.");
	}

	private sealed class SceneEntityReferences : IEntityReferenceDecoder
	{
		private readonly Dictionary<Guid, Entity> _entities = new();

		public void Add(Guid id, Entity entity)
		{
			if (_entities.TryAdd(id, entity) == false)
			{
				throw new InvalidDataException($"The cooked scene contains entity '{id}' more than once.");
			}
		}

		public Entity Decode(Guid id)
		{
			return _entities.TryGetValue(id, out var entity) ? entity : default;
		}
	}
}
