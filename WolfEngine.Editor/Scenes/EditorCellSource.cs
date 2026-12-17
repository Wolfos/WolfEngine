using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Mathematics;
using WolfEngine.Serialization;

namespace WolfEngine.Editor;

/// <summary>
/// Streams Play mode's cells from the captured scene, so unsaved edits are in them. Everything but the cell's hierarchy
/// is worked out as its entities are created, because prefabs and components resolve through editor services that
/// belong to the editor's thread.
/// </summary>
internal sealed class EditorCellSource : ICellSource
{
	private readonly EditorSceneReloadService _reload;
	private readonly EditorScene _scene;
	private readonly IReadOnlyDictionary<Guid, Entity> _globalEntities;
	private readonly Func<SavedEntity, SavedEntity> _mergePrefab;

	public EditorCellSource(
		EditorSceneReloadService reload,
		EditorScene scene,
		IReadOnlyDictionary<Guid, Entity> globalEntities,
		Func<SavedEntity, SavedEntity> mergePrefab)
	{
		_reload = reload;
		_scene = scene;
		_globalEntities = globalEntities;
		_mergePrefab = mergePrefab;
	}

	public CellContent Read(StreamingCell cell)
	{
		return new Content(this, _scene.SpatialCells[new Int2(cell.X, cell.Y)]);
	}

	public Entity ResolveGlobalEntity(Guid id)
	{
		return _globalEntities.TryGetValue(id, out var entity) ? entity : default;
	}

	public void OnEntityCreated(StreamingCell cell, CellContent content, int index, Entity entity)
	{
		var savedEntity = ((Content)content).Cell.Entities[index];
		EditorSceneReloadService.RecordEntity(_scene, entity, savedEntity, SceneCellKey.Spatial(new Int2(cell.X, cell.Y)));
	}

	public void OnEntityDestroyed(Entity entity)
	{
		_scene.EntityIds.Remove(entity);
		_scene.EntityCellKeys.Remove(entity);
		_scene.EntityPrefabSourcePaths.Remove(entity);
		_scene.EntityIcons.Remove(entity);
	}

	private sealed class Content : CellContent
	{
		private readonly EditorCellSource _source;
		private readonly SavedEntity?[] _merged;

		public Content(EditorCellSource source, Cell cell)
		{
			_source = source;
			Cell = cell;
			_merged = new SavedEntity?[cell.Entities.Count];
		}

		public Cell Cell { get; }

		public override int EntityCount => Cell.Entities.Count;

		public override Guid GetEntityId(int index)
		{
			return Cell.Entities[index].EntityId;
		}

		public override Guid? GetParentId(int index)
		{
			return Cell.Entities[index].ParentEntityId;
		}

		public override bool IsEnabled(int index)
		{
			return GetMerged(index).Enabled;
		}

		public override void Initialize(World world, int index, Entity entity)
		{
			EditorSceneReloadService.InitializeEntity(world, entity, GetMerged(index));
		}

		public override void AddComponents(World world, int index, Entity entity, IEntityReferenceDecoder references)
		{
			var components = GetMerged(index).Components;
			for (var i = 0; i < components.Count; i++)
			{
				_source._reload.ApplyComponent(world, entity, components[i], id => Resolve(references, id));
			}
		}

		private SavedEntity GetMerged(int index)
		{
			return _merged[index] ??= _source._mergePrefab(Cell.Entities[index]);
		}

		private static Entity? Resolve(IEntityReferenceDecoder references, Guid id)
		{
			var entity = references.Decode(id);

			return entity.IsValid ? entity : null;
		}
	}
}
