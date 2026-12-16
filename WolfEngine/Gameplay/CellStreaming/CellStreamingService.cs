using System.Numerics;
using System.Runtime.CompilerServices;
using WolfEngine.ECS;
using WolfEngine.Logging;

namespace WolfEngine.Gameplay;

/// <summary>
/// Streams the spatial cells of scenes that ask for it. Put a <see cref="CellStreamingSource"/> on the player and cells
/// load and unload around it; use this service for what that doesn't cover, such as teleporting. Systems that keep state
/// across unloads implement <see cref="ICellListener"/>.
/// </summary>
public interface ICellStreamingService
{
	/// <summary>Whether the world's scene streams its cells. When it doesn't, all of them are always loaded.</summary>
	bool IsStreaming(World world);

	/// <summary>Whether every cell that loads around <paramref name="position"/> is loaded.</summary>
	bool IsLoaded(World world, Vector3 position);

	/// <summary>
	/// Loads the cells around <paramref name="position"/> and keeps them until the request is disposed.
	/// </summary>
	/// <param name="immediate">
	/// Load everything in the streamer's next update, however long that frame takes, instead of a little per frame. For
	/// moments nobody sees, such as placing the player at the start of the game.
	/// </param>
	/// <example>
	/// <code>
	/// // Behind a fade. Dispose after moving the player, whose CellStreamingSource then keeps the cells.
	/// using var cells = streaming.Request(world, destination);
	/// await cells.Loaded;
	/// world.SetLocalPosition(player, destination);
	/// </code>
	/// </example>
	CellStreamingRequest Request(World world, Vector3 position, bool immediate = false);

	/// <summary>
	/// Makes an entity and its children outlive the cell that loaded them, such as a follower who walks along with the
	/// player. The cell loads its own copy again next time, so an <see cref="ICellListener"/> has to remove that copy.
	/// Returns false when no streamed cell owns the entity.
	/// </summary>
	bool Release(World world, Entity entity);
}

/// <summary>Cells being loaded, and kept loaded, around a position. See <see cref="ICellStreamingService.Request"/>.</summary>
public sealed class CellStreamingRequest : IDisposable
{
	private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private Action<CellStreamingRequest>? _release;

	internal CellStreamingRequest(Vector3 position, bool immediate, Action<CellStreamingRequest>? release)
	{
		Position = position;
		Immediate = immediate;
		_release = release;
	}

	public Vector3 Position { get; }

	internal bool Immediate { get; }

	/// <summary>Whether the cells have loaded.</summary>
	public bool IsLoaded => _loaded.Task.IsCompletedSuccessfully;

	/// <summary>Completes when the cells have loaded. Cancelled when the request or the world goes away first.</summary>
	public Task Loaded => _loaded.Task;

	/// <summary>Stops keeping the cells loaded. Call it from the thread that updates the world.</summary>
	public void Dispose()
	{
		_release?.Invoke(this);
		_release = null;
		Cancel();
	}

	internal void Complete()
	{
		_loaded.TrySetResult();
	}

	internal void Cancel()
	{
		_loaded.TrySetCanceled();
	}
}

/// <summary>Holds the <see cref="CellStreamer"/> of every world that has one. Shared by the standalone host and Play mode.</summary>
internal sealed class CellStreamingService : ICellStreamingService, ICellStreamerEvents
{
	// Weak, so a world that was loaded but never shown doesn't stay behind.
	private readonly ConditionalWeakTable<World, CellStreamer> _streamers = new();
	private readonly IWorldManager _worldManager;
	private readonly ILogService? _log;
	private readonly List<Vector3> _positions = [];

	public CellStreamingService(IWorldManager worldManager, ILogService? log = null)
	{
		_worldManager = worldManager ?? throw new ArgumentNullException(nameof(worldManager));
		_log = log;
	}

	/// <summary>Streams <paramref name="world"/> from now on. The scene loader calls it once the global cell is loaded.</summary>
	public void Attach(World world, CellStreamer streamer)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(streamer);

		streamer.Events = this;
		_streamers.Add(world, streamer);
	}

	public bool TryGetStreamer(World world, out CellStreamer streamer)
	{
		ArgumentNullException.ThrowIfNull(world);

		return _streamers.TryGetValue(world, out streamer!);
	}

	public bool IsStreaming(World world)
	{
		return TryGetStreamer(world, out _);
	}

	public bool IsLoaded(World world, Vector3 position)
	{
		return TryGetStreamer(world, out var streamer) == false || streamer.IsLoaded(position);
	}

	public CellStreamingRequest Request(World world, Vector3 position, bool immediate = false)
	{
		if (TryGetStreamer(world, out var streamer))
		{
			return streamer.Request(position, immediate);
		}

		var request = new CellStreamingRequest(position, immediate, null);
		request.Complete();

		return request;
	}

	public bool Release(World world, Entity entity)
	{
		return TryGetStreamer(world, out var streamer) && streamer.Release(entity);
	}

	/// <summary>Streams one frame of <paramref name="world"/>, if it streams.</summary>
	internal void Update(World world)
	{
		if (TryGetStreamer(world, out var streamer) == false)
		{
			return;
		}

		_positions.Clear();
		foreach (var entry in world.View<CellStreamingSource>())
		{
			AddPosition(world, entry.Entity);
		}

		if (_positions.Count == 0)
		{
			foreach (var entry in world.View<Camera>())
			{
				AddPosition(world, entry.Entity);
			}
		}

		streamer.Update(_positions);
	}

	// From the local transforms up: on a world's first frame the world transforms aren't resolved yet.
	private void AddPosition(World world, Entity entity)
	{
		if (world.TryGetCurrentWorldMatrix(entity, out var matrix))
		{
			_positions.Add(matrix.Translation);
		}
	}

	internal void Detach(World world)
	{
		if (TryGetStreamer(world, out var streamer))
		{
			_streamers.Remove(world);
			streamer.Cancel();
		}
	}

	void ICellStreamerEvents.OnCellLoaded(World world, LoadedCell cell)
	{
		_worldManager.OnCellLoaded(world, cell);
	}

	void ICellStreamerEvents.OnCellUnloading(World world, LoadedCell cell)
	{
		_worldManager.OnCellUnloading(world, cell);
	}

	void ICellStreamerEvents.OnCellFailed(StreamingCell cell, Exception exception)
	{
		_log?.Error($"Cell ({cell.X}, {cell.Y}) could not be loaded.", exception);
	}
}

/// <summary>Streams cells every frame, also while the game is paused, so a fade can pause the game and wait for them.</summary>
internal sealed class CellStreamingSystem : IUpdate, IWorldRemovedListener
{
	private readonly CellStreamingService _streaming;

	public CellStreamingSystem(CellStreamingService streaming)
	{
		_streaming = streaming ?? throw new ArgumentNullException(nameof(streaming));
	}

	public WorldTag GetTag() => WorldTag.AnyGame;

	public void Update(float deltaTime, World world)
	{
		_streaming.Update(world);
	}

	public void OnWorldRemoved(World world)
	{
		_streaming.Detach(world);
	}
}
