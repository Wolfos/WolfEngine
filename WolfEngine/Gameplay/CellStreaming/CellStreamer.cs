using System.Diagnostics;
using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Serialization;

namespace WolfEngine.Gameplay;

/// <summary>What a <see cref="CellStreamer"/> tells the outside world.</summary>
internal interface ICellStreamerEvents
{
	void OnCellLoaded(World world, LoadedCell cell);

	void OnCellUnloading(World world, LoadedCell cell);

	void OnCellFailed(StreamingCell cell, Exception exception);
}

internal enum CellStreamingStage
{
	Unloaded,

	/// <summary>Being read on a background thread.</summary>
	Reading,

	/// <summary>Its entities are being created, all still disabled.</summary>
	Creating,

	/// <summary>Its entities are getting their components and parents, all still disabled.</summary>
	Populating,

	/// <summary>Its entities are being enabled, a few objects per frame.</summary>
	Enabling,
	Loaded,

	/// <summary>Its entities are being destroyed, a few per frame.</summary>
	Unloading,

	/// <summary>It couldn't be read or created, and isn't tried again.</summary>
	Failed
}

/// <summary>
/// Loads and unloads one world's spatial cells. Cells are read on background threads; putting their entities into the
/// world and taking them out happens in <see cref="Update"/>, which stops once its time budget is spent.
/// </summary>
internal sealed class CellStreamer
{
	private const int MaxConcurrentReads = 4;

	// Enabling is quick, but physics and the renderer take an entity in afterwards, outside the budget.
	private const int MaxEnabledPerUpdate = 128;

	private readonly World _world;
	private readonly Guid _sceneId;
	private readonly float _cellSize;
	private readonly int _radius;
	private readonly ICellSource _source;
	private readonly CellState[] _cells;
	private readonly List<CellStreamingRequest> _requests = [];
	private readonly List<Vector3> _positions = [];
	private bool _hasStreamed;
	private int _enabledThisUpdate;

	/// <param name="cellSize">The side of a cell in metres.</param>
	/// <param name="radius">How many cells to load in each direction around the cell a source is in; 2 loads a 5 × 5 block.</param>
	public CellStreamer(
		World world,
		Guid sceneId,
		IReadOnlyList<StreamingCell> cells,
		float cellSize,
		int radius,
		ICellSource source)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(cells);
		ArgumentNullException.ThrowIfNull(source);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellSize);
		ArgumentOutOfRangeException.ThrowIfNegative(radius);

		_world = world;
		_sceneId = sceneId;
		_cellSize = cellSize;
		_radius = radius;
		_source = source;
		_cells = new CellState[cells.Count];
		for (var i = 0; i < _cells.Length; i++)
		{
			_cells[i] = new CellState(cells[i]);
		}
	}

	/// <summary>How long one <see cref="Update"/> may work on entities.</summary>
	public TimeSpan Budget { get; set; } = TimeSpan.FromMilliseconds(2);

	internal ICellStreamerEvents? Events { get; set; }

	internal CellStreamingRequest Request(Vector3 position, bool immediate)
	{
		var request = new CellStreamingRequest(position, immediate, request => _requests.Remove(request));
		if (IsLoaded(position))
		{
			request.Complete();
		}

		_requests.Add(request);

		return request;
	}

	/// <summary>Whether every cell that loads around <paramref name="position"/> is loaded.</summary>
	public bool IsLoaded(Vector3 position)
	{
		for (var i = 0; i < _cells.Length; i++)
		{
			var cell = _cells[i];
			if (GetDistance(cell, position) <= _radius && cell.IsSettled == false)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>Every cell with its stage and entity count, for diagnostics.</summary>
	public List<CellStreamingState> GetState()
	{
		var state = new List<CellStreamingState>(_cells.Length);
		for (var i = 0; i < _cells.Length; i++)
		{
			var cell = _cells[i];
			state.Add(new CellStreamingState(cell.Cell, cell.Stage, cell.Entities.Length));
		}

		return state;
	}

	/// <summary>
	/// Streams towards having the cells around <paramref name="sourcePositions"/> and around every request loaded. Without
	/// any, loaded cells stay. The first update with a position loads everything around it before returning, so a scene
	/// starts complete.
	/// </summary>
	public void Update(IReadOnlyList<Vector3> sourcePositions)
	{
		ArgumentNullException.ThrowIfNull(sourcePositions);

		var start = Stopwatch.GetTimestamp();
		_enabledThisUpdate = 0;
		_positions.Clear();
		for (var i = 0; i < sourcePositions.Count; i++)
		{
			_positions.Add(sourcePositions[i]);
		}

		for (var i = 0; i < _requests.Count; i++)
		{
			_positions.Add(_requests[i].Position);
		}

		if (_positions.Count > 0)
		{
			UpdateDistances();
			UnloadFarCells();
			LoadImmediately();
			StartReads();
		}

		while (TryGetNextCell(out var cell))
		{
			bool isOutOfTime;
			do
			{
				Step(cell);
				isOutOfTime =
					Stopwatch.GetElapsedTime(start) >= Budget ||
					_enabledThisUpdate >= MaxEnabledPerUpdate;
			}
			while (isOutOfTime == false && cell.IsBusy);

			if (isOutOfTime)
			{
				break;
			}
		}

		CompleteRequests();
	}

	/// <summary>
	/// Takes an entity and its children away from the cell that loaded them, so they outlive it. Returns false when no
	/// cell owns the entity.
	/// </summary>
	public bool Release(Entity entity)
	{
		if (_world.IsAlive(entity) == false)
		{
			return false;
		}

		var subtree = new HashSet<Entity>();
		CollectSubtree(entity, subtree);
		var parent = _world.HasComponent<Parent>(entity) ? _world.GetComponent<Parent>(entity).Value : default;
		var released = false;
		var parentIsStreamed = false;
		for (var i = 0; i < _cells.Length; i++)
		{
			var entities = _cells[i].Entities;
			for (var entityIndex = 0; entityIndex < entities.Length; entityIndex++)
			{
				if (parent.IsValid && entities[entityIndex] == parent)
				{
					parentIsStreamed = true;
				}

				if (entities[entityIndex].IsValid && subtree.Contains(entities[entityIndex]))
				{
					entities[entityIndex] = default;
					released = true;
				}
			}
		}

		// Destroying the parent with its cell would take the entity along.
		if (released && parentIsStreamed)
		{
			Detach(entity);
		}

		return released;
	}

	/// <summary>The world is going away: nothing more will load, so nobody should wait for it.</summary>
	internal void Cancel()
	{
		for (var i = 0; i < _cells.Length; i++)
		{
			_cells[i].ReleaseAssets();
		}

		for (var i = 0; i < _requests.Count; i++)
		{
			_requests[i].Cancel();
		}

		_requests.Clear();
	}

	private void UpdateDistances()
	{
		for (var i = 0; i < _cells.Length; i++)
		{
			var cell = _cells[i];
			cell.Distance = int.MaxValue;
			for (var positionIndex = 0; positionIndex < _positions.Count; positionIndex++)
			{
				cell.Distance = Math.Min(cell.Distance, GetDistance(cell, _positions[positionIndex]));
			}
		}
	}

	// Cells stay until they are one further out than where they load, so walking along a border doesn't reload them.
	private void UnloadFarCells()
	{
		for (var i = 0; i < _cells.Length; i++)
		{
			var cell = _cells[i];
			if (cell.Distance <= _radius + 1)
			{
				continue;
			}

			if (cell.Stage == CellStreamingStage.Reading)
			{
				cell.Reset();
			}
			else if (cell.IsInWorld)
			{
				BeginUnload(cell);
			}
		}
	}

	private void LoadImmediately()
	{
		if (_hasStreamed == false)
		{
			_hasStreamed = true;
			for (var i = 0; i < _positions.Count; i++)
			{
				LoadAround(_positions[i]);
			}
		}

		for (var i = 0; i < _requests.Count; i++)
		{
			var request = _requests[i];
			if (request.Immediate && request.IsLoaded == false)
			{
				LoadAround(request.Position);
			}
		}
	}

	private void LoadAround(Vector3 position)
	{
		// All reads first, so they run side by side.
		for (var i = 0; i < _cells.Length; i++)
		{
			var cell = _cells[i];
			if (GetDistance(cell, position) <= _radius && cell.Stage == CellStreamingStage.Unloaded)
			{
				BeginRead(cell);
			}
		}

		for (var i = 0; i < _cells.Length; i++)
		{
			var cell = _cells[i];
			if (GetDistance(cell, position) > _radius)
			{
				continue;
			}

			while (cell.IsSettled == false)
			{
				Step(cell);
			}
		}
	}

	private void StartReads()
	{
		var reading = 0;
		for (var i = 0; i < _cells.Length; i++)
		{
			if (_cells[i].Stage == CellStreamingStage.Reading)
			{
				reading++;
			}
		}

		while (reading < MaxConcurrentReads)
		{
			CellState? nearest = null;
			for (var i = 0; i < _cells.Length; i++)
			{
				var cell = _cells[i];
				if (cell.Stage == CellStreamingStage.Unloaded &&
				    cell.Distance <= _radius &&
				    (nearest is null || cell.Distance < nearest.Distance))
				{
					nearest = cell;
				}
			}

			if (nearest is null)
			{
				return;
			}

			BeginRead(nearest);
			reading++;
		}
	}

	// Finishes the cell being put in, then starts the nearest one that has been read, then unloads.
	private bool TryGetNextCell(out CellState next)
	{
		CellState? best = null;
		var bestRank = int.MaxValue;
		for (var i = 0; i < _cells.Length; i++)
		{
			var cell = _cells[i];
			var rank = cell.Stage switch
			{
				CellStreamingStage.Creating or CellStreamingStage.Populating or CellStreamingStage.Enabling => 0,
				CellStreamingStage.Reading when cell.Read!.IsCompleted => 1,
				CellStreamingStage.Unloading => 2,
				_ => int.MaxValue
			};
			if (rank == int.MaxValue)
			{
				continue;
			}

			if (best is null || rank < bestRank || (rank == bestRank && cell.Distance < best.Distance))
			{
				best = cell;
				bestRank = rank;
			}
		}

		next = best!;

		return best is not null;
	}

	/// <summary>Does the smallest piece of work that moves the cell along: usually one entity.</summary>
	private void Step(CellState cell)
	{
		if (cell.Stage == CellStreamingStage.Unloading)
		{
			StepUnload(cell);

			return;
		}

		try
		{
			switch (cell.Stage)
			{
				case CellStreamingStage.Unloaded:
					BeginRead(cell);
					break;

				case CellStreamingStage.Reading:
					BeginCreate(cell);
					break;

				case CellStreamingStage.Creating:
					StepCreate(cell);
					break;

				case CellStreamingStage.Populating:
					StepPopulate(cell);
					break;

				case CellStreamingStage.Enabling:
					StepEnable(cell);
					break;
			}
		}
		catch (Exception exception)
		{
			cell.HasFailed = true;
			Events?.OnCellFailed(cell.Cell, exception);
			BeginUnload(cell);

			return;
		}

		// Outside the try: a listener that throws hasn't broken the cell.
		if (cell.Stage == CellStreamingStage.Enabling && cell.Next >= cell.Order!.Indices.Length)
		{
			FinishLoad(cell);
		}
	}

	private void BeginRead(CellState cell)
	{
		var description = cell.Cell;
		cell.Stage = CellStreamingStage.Reading;
		cell.Read = Task.Run(() =>
		{
			var content = _source.Read(description);
			try
			{
				return (content, CellEntityOrder.Build(content));
			}
			catch
			{
				content.Assets?.Dispose();
				throw;
			}
		});
	}

	private static void BeginCreate(CellState cell)
	{
		var (content, order) = cell.Read!.GetAwaiter().GetResult();
		cell.Read = null;
		cell.Content = content;
		cell.Assets = content.Assets;
		cell.Order = order;
		cell.Entities = new Entity[content.EntityCount];
		cell.Next = 0;
		cell.Stage = CellStreamingStage.Creating;
	}

	private void StepCreate(CellState cell)
	{
		var content = cell.Content!;
		if (cell.Next >= content.EntityCount)
		{
			cell.Next = 0;
			cell.Stage = CellStreamingStage.Populating;

			return;
		}

		var index = cell.Next++;

		// Disabled before it has a transform, so the renderer isn't told to forget an entity it never saw.
		var entity = _world.CreateEntity();
		_world.SetEnabled(entity, false);
		cell.Entities[index] = entity;
		cell.EntitiesById.Add(content.GetEntityId(index), entity);
		content.Initialize(_world, index, entity);
		_source.OnEntityCreated(cell.Cell, content, index, entity);
	}

	private void StepPopulate(CellState cell)
	{
		var content = cell.Content!;
		if (cell.Next >= content.EntityCount)
		{
			cell.Next = 0;
			cell.Stage = CellStreamingStage.Enabling;

			return;
		}

		var index = cell.Next++;
		var entity = cell.Entities[index];
		if (_world.IsAlive(entity) == false)
		{
			return;
		}

		content.AddComponents(_world, index, entity, new References(cell.EntitiesById, _source));
		if (content.GetParentId(index) is { } parentId)
		{
			var parent = cell.EntitiesById.TryGetValue(parentId, out var cellParent)
				? cellParent
				: _source.ResolveGlobalEntity(parentId);
			if (_world.IsAlive(parent))
			{
				_world.SetParent(entity, parent);
			}
		}

		if (_world.HasComponent<SceneEntityTarget>(entity))
		{
			var id = content.GetEntityId(index);
			_world.GetComponent<SceneEntityTarget>(entity).Id = id;
			_world.SceneTargets.Add(id, entity, _sceneId, cell.Cell.CellId);
		}
	}

	private void StepEnable(CellState cell)
	{
		var order = cell.Order!;
		while (cell.Next < order.Indices.Length)
		{
			var position = cell.Next++;
			var index = order.Indices[position];
			var entity = cell.Entities[index];
			if (_world.IsAlive(entity) && cell.Content!.IsEnabled(index))
			{
				_world.SetEnabled(entity, true);
				_enabledThisUpdate++;
			}

			if (order.EndsObject[position])
			{
				return;
			}
		}
	}

	private void FinishLoad(CellState cell)
	{
		cell.Stage = CellStreamingStage.Loaded;
		var indices = cell.Order!.Indices;
		var ids = new Guid[indices.Length];
		for (var i = 0; i < ids.Length; i++)
		{
			ids[i] = cell.Content!.GetEntityId(i);
		}

		cell.EntityIds = ids;
		cell.Content = null;
		cell.EntitiesById.Clear();
		Events?.OnCellLoaded(_world, CreateLoadedCell(cell));
	}

	private void BeginUnload(CellState cell)
	{
		var wasLoaded = cell.Stage == CellStreamingStage.Loaded;
		cell.Stage = CellStreamingStage.Unloading;
		cell.Next = cell.Entities.Length - 1;
		cell.Content = null;
		if (wasLoaded)
		{
			Events?.OnCellUnloading(_world, CreateLoadedCell(cell));
		}

		_world.SceneTargets.RemoveCell(cell.Cell.CellId);
	}

	private void StepUnload(CellState cell)
	{
		if (cell.Next < 0)
		{
			cell.Reset();

			return;
		}

		// Children first, so that no one entity takes everything below it along in a single frame.
		var entity = cell.Entities[cell.Order!.Indices[cell.Next--]];
		if (entity.IsValid == false)
		{
			return;
		}

		_world.DestroyEntity(entity);
		_source.OnEntityDestroyed(entity);
	}

	private LoadedCell CreateLoadedCell(CellState cell)
	{
		var indices = cell.Order!.Indices;
		var entities = new List<StreamedEntity>(indices.Length);
		for (var i = 0; i < indices.Length; i++)
		{
			var entity = cell.Entities[indices[i]];
			if (entity.IsValid)
			{
				entities.Add(new StreamedEntity(cell.EntityIds[indices[i]], entity));
			}
		}

		return new LoadedCell(_sceneId, cell.Cell.CellId, cell.Cell.X, cell.Cell.Y, entities);
	}

	private void CompleteRequests()
	{
		for (var i = 0; i < _requests.Count; i++)
		{
			if (_requests[i].IsLoaded == false && IsLoaded(_requests[i].Position))
			{
				_requests[i].Complete();
			}
		}
	}

	private int GetDistance(CellState cell, Vector3 position)
	{
		var x = (int)MathF.Floor(position.X / _cellSize);
		var y = (int)MathF.Floor(position.Z / _cellSize);

		return Math.Max(Math.Abs(cell.Cell.X - x), Math.Abs(cell.Cell.Y - y));
	}

	private void CollectSubtree(Entity entity, HashSet<Entity> subtree)
	{
		subtree.Add(entity);
		if (_world.HasComponent<Children>(entity) == false)
		{
			return;
		}

		var child = _world.GetComponent<Children>(entity).First;
		while (child.IsValid)
		{
			CollectSubtree(child, subtree);
			child = _world.HasComponent<Sibling>(child) ? _world.GetComponent<Sibling>(child).Next : default;
		}
	}

	private void Detach(Entity entity)
	{
		var hasWorldMatrix = _world.TryGetCurrentWorldMatrix(entity, out var worldMatrix);
		_world.RemoveParent(entity);
		if (hasWorldMatrix && Matrix4x4.Decompose(worldMatrix, out var scale, out var rotation, out var position))
		{
			_world.SetWorldTransform(entity, position, rotation, scale);
		}
	}

	private sealed class References(Dictionary<Guid, Entity> entities, ICellSource source) : IEntityReferenceDecoder
	{
		public Entity Decode(Guid id)
		{
			return entities.TryGetValue(id, out var entity) ? entity : source.ResolveGlobalEntity(id);
		}
	}

	private sealed class CellState(StreamingCell cell)
	{
		public StreamingCell Cell { get; } = cell;
		public CellStreamingStage Stage { get; set; }

		/// <summary>How many cells away the nearest source or request is.</summary>
		public int Distance { get; set; } = int.MaxValue;

		public Task<(CellContent Content, CellEntityOrder Order)>? Read { get; set; }
		public CellContent? Content { get; set; }
		public IDisposable? Assets { get; set; }
		public CellEntityOrder? Order { get; set; }
		public Entity[] Entities { get; set; } = [];
		public Guid[] EntityIds { get; set; } = [];
		public Dictionary<Guid, Entity> EntitiesById { get; } = new();

		/// <summary>Where the current stage continues.</summary>
		public int Next { get; set; }

		public bool HasFailed { get; set; }

		public bool IsSettled => Stage is CellStreamingStage.Loaded or CellStreamingStage.Failed;

		public bool IsInWorld => Stage is
			CellStreamingStage.Creating or
			CellStreamingStage.Populating or
			CellStreamingStage.Enabling or
			CellStreamingStage.Loaded;

		/// <summary>Whether the cell's next step is ready to run.</summary>
		public bool IsBusy => Stage is
			CellStreamingStage.Creating or
			CellStreamingStage.Populating or
			CellStreamingStage.Enabling or
			CellStreamingStage.Unloading;

		public void ReleaseAssets()
		{
			Assets?.Dispose();
			Assets = null;

			// A read that nobody waits for any more still loads the cell's assets.
			Read?.ContinueWith(
				read => read.Result.Content.Assets?.Dispose(),
				CancellationToken.None,
				TaskContinuationOptions.OnlyOnRanToCompletion,
				TaskScheduler.Default);
		}

		public void Reset()
		{
			ReleaseAssets();
			Stage = HasFailed ? CellStreamingStage.Failed : CellStreamingStage.Unloaded;
			Read = null;
			Content = null;
			Order = null;
			Entities = [];
			EntityIds = [];
			EntitiesById.Clear();
			Next = 0;
		}
	}
}

/// <summary>One cell of a <see cref="CellStreamer"/>. The entity count is 0 until its entities are being created.</summary>
internal readonly record struct CellStreamingState(StreamingCell Cell, CellStreamingStage Stage, int EntityCount);
