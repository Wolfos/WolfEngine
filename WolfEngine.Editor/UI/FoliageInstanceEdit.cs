using System.Numerics;

namespace WolfEngine.Editor.UI;

/// <summary>
/// One continuous change to one placed foliage instance, such as a gizmo or inspector drag. Every
/// <see cref="Apply"/> shows at once; nothing is recorded until <see cref="Commit"/>, which makes the whole change one
/// undo step. Begun by <see cref="FoliageAuthoringService.BeginInstanceEdit"/>.
/// </summary>
/// <remarks>
/// Each change is made to the cells as they were when the edit began, not to the result of the last one. Replacing a cell
/// packs all of its instances again, so building on the last result would let a long drag wander the neighbours.
/// </remarks>
internal sealed class FoliageInstanceEdit
{
	/// <summary>Half the resolution positions are stored at, so a change below it is none.</summary>
	private const float PositionTolerance = 0.0005f;
	private const float RotationTolerance = 1e-7f;
	private const float ScaleTolerance = 1e-4f;

	/// <summary>Zero is how a packed instance says its width equals its height, so scales stay clear of it.</summary>
	private const float MinScale = 0.01f;
	private const float MaxScale = 1000.0f;

	private readonly TerrainFoliageData _foliage;
	private readonly TerrainTileLayout _layout;
	private readonly FoliageInstanceId _startId;
	private readonly FoliageInstance _start;
	private readonly Action<FoliageInstanceEdit> _commit;
	private readonly Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?> _before = new();
	private readonly Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?> _written = new();
	private int _revision;

	internal FoliageInstanceEdit(
		string description,
		Guid terrainAssetId,
		TerrainFoliageData foliage,
		TerrainTileLayout layout,
		FoliageInstanceId id,
		Action<FoliageInstanceEdit> commit)
	{
		Description = description;
		TerrainAssetId = terrainAssetId;
		_foliage = foliage;
		_layout = layout;
		_startId = id;
		_start = foliage.GetInstance(id);
		_commit = commit;
		_before.Add(id.Cell, foliage.GetCell(id.Cell));
		_revision = foliage.Revision;
		Id = id;
		Current = _start;
	}

	public string Description { get; }

	public Guid TerrainAssetId { get; }

	internal TerrainFoliageData Foliage => _foliage;

	internal FoliageInstanceId StartId => _startId;

	/// <summary>The instance's id now. Moving it into another cell gives it a new one.</summary>
	public FoliageInstanceId Id { get; private set; }

	/// <summary>The instance as last applied, before packing rounded it.</summary>
	public FoliageInstance Current { get; private set; }

	public bool HasEnded { get; private set; }

	/// <summary>The cells the edit has changed, as they were when it began.</summary>
	internal IReadOnlyDictionary<TerrainFoliageCellKey, TerrainFoliageCell?> BeforeCells => _written.Keys
		.Where(key => ReferenceEquals(_before[key], _foliage.GetCell(key)) == false)
		.ToDictionary(key => key, key => _before[key]);

	/// <summary>
	/// Puts the instance where <paramref name="value"/> says, moving it to the tile and cell that position belongs to.
	/// Its type cannot change. Returns false, changing nothing, when a value is not finite or something else edited the
	/// foliage since the edit began, which ends the edit.
	/// </summary>
	public bool Apply(FoliageInstance value)
	{
		if (HasEnded || IsFinite(value) == false) return false;

		if (_foliage.Revision != _revision)
		{
			Abandon();
			return false;
		}

		value = value with
		{
			Rotation = Quaternion.Normalize(value.Rotation),
			HeightScale = Math.Clamp(value.HeightScale, MinScale, MaxScale),
			WidthScale = Math.Clamp(value.WidthScale, MinScale, MaxScale),
			TypeIndex = _start.TypeIndex
		};

		var source = _startId.Cell;
		var target = _foliage.ResolveCell(_layout, new Vector2(value.Position.X, value.Position.Z));
		if (Id.Cell != source && Id.Cell != target)
		{
			Write(Id.Cell, _before[Id.Cell]);
		}

		var sourceInstances = ReadInstances(_before[source]);
		if (target == source)
		{
			sourceInstances[_startId.Index] = value;
			Id = _startId;
		}
		else
		{
			_before.TryAdd(target, _foliage.GetCell(target));
			var targetInstances = ReadInstances(_before[target]);
			targetInstances.Add(value);
			Write(target, CreateCell(target, targetInstances));

			sourceInstances.RemoveAt(_startId.Index);
			Id = new FoliageInstanceId(target.Tile, target.X, target.Z, targetInstances.Count - 1);
		}

		Write(source, CreateCell(source, sourceInstances));
		_foliage.MarkChanged();
		_revision = _foliage.Revision;
		Current = value;

		return true;
	}

	/// <summary>Ends the edit as one undo step. Returns whether the instance changed.</summary>
	public bool Commit()
	{
		if (HasEnded) return false;

		if (_foliage.Revision != _revision || IsUnchanged())
		{
			Abandon();
			return false;
		}

		HasEnded = true;
		_commit(this);

		return true;
	}

	/// <summary>Ends the edit and puts back every cell it changed, except one something else has changed since.</summary>
	private void Abandon()
	{
		HasEnded = true;
		Id = _startId;
		Current = _start;
		if (_written.Count == 0) return;

		foreach (var (key, written) in _written)
		{
			if (ReferenceEquals(_foliage.GetCell(key), written))
			{
				_foliage.RestoreCell(key, _before[key]);
			}
		}

		_foliage.MarkChanged();
	}

	private bool IsUnchanged()
	{
		return Vector3.Distance(Current.Position, _start.Position) <= PositionTolerance &&
		       1.0f - MathF.Abs(Quaternion.Dot(Current.Rotation, _start.Rotation)) <= RotationTolerance &&
		       MathF.Abs(Current.HeightScale - _start.HeightScale) <= ScaleTolerance &&
		       MathF.Abs(Current.WidthScale - _start.WidthScale) <= ScaleTolerance;
	}

	private void Write(TerrainFoliageCellKey key, TerrainFoliageCell? cell)
	{
		_foliage.RestoreCell(key, cell);
		_written[key] = cell;
	}

	private static TerrainFoliageCell? CreateCell(TerrainFoliageCellKey key, List<FoliageInstance> instances)
	{
		return instances.Count == 0
			? null
			: TerrainFoliageCell.Create(key.X, key.Z, instances);
	}

	private static List<FoliageInstance> ReadInstances(TerrainFoliageCell? cell)
	{
		var instances = new List<FoliageInstance>((cell?.InstanceCount ?? 0) + 1);
		for (var i = 0; i < cell?.InstanceCount; i++)
		{
			instances.Add(cell.GetInstance(i));
		}

		return instances;
	}

	private static bool IsFinite(in FoliageInstance value)
	{
		return float.IsFinite(value.Position.X) &&
		       float.IsFinite(value.Position.Y) &&
		       float.IsFinite(value.Position.Z) &&
		       float.IsFinite(value.Rotation.LengthSquared()) &&
		       value.Rotation.LengthSquared() > 0.0f &&
		       float.IsFinite(value.HeightScale) &&
		       float.IsFinite(value.WidthScale);
	}
}

/// <summary>
/// An undo step of a <see cref="FoliageInstanceEdit"/>. A selection of the instance follows it to the id it has on the
/// other side of the edit, which a selection could not find by itself because the instance is somewhere else.
/// </summary>
internal sealed class FoliageInstanceEditUndoRedoEntry(
	IEditorUndoRedoEntry cells,
	Guid terrainAssetId,
	FoliageInstanceId before,
	FoliageInstanceId after) : IEditorUndoRedoEntry
{
	public string Description => cells.Description;

	public EditorUndoRedoScope Scope => cells.Scope;

	public void Undo(EditorUndoRedoContext context)
	{
		var selected = GetSelected(context, after);
		cells.Undo(context);
		Reselect(selected, before);
	}

	public void Redo(EditorUndoRedoContext context)
	{
		var selected = GetSelected(context, before);
		cells.Redo(context);
		Reselect(selected, after);
	}

	private FoliageInstanceSelection? GetSelected(EditorUndoRedoContext context, FoliageInstanceId id)
	{
		return EditorGui.TryGetSelectedFoliage(context.SceneWorkspace.CurrentScene, out var selected) &&
		       selected.TerrainAssetId == terrainAssetId &&
		       selected.Id == id
			? selected
			: null;
	}

	private static void Reselect(FoliageInstanceSelection? selected, FoliageInstanceId id)
	{
		if (selected is not null &&
		    FoliageInstanceSelection.TryCreate(selected.Scene, selected.Terrain, id, out var current))
		{
			EditorGui.SelectFoliageInstance(current);
		}
	}
}
