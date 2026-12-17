using System.Diagnostics;
using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Gameplay;

namespace WolfEngine.Editor.Automation;

/// <param name="Streaming">Whether the Play-mode scene streams its cells.</param>
/// <param name="Sources">World positions of the entities cells load around.</param>
/// <param name="Cells">Every cell that isn't unloaded, as "(x, y) stage, n entities".</param>
/// <param name="WorldEntityCount">Entities in the Play-mode world, the global cell and spawned ones included.</param>
internal sealed record CellStreamingStateResult(
	bool Streaming,
	IReadOnlyList<float[]> Sources,
	int LoadedCellCount,
	int CellCount,
	IReadOnlyList<string> Cells,
	int WorldEntityCount);

/// <param name="LoadMilliseconds">From asking for the cells to having all of them.</param>
internal sealed record CellStreamingTeleportResult(
	string EntityName,
	float[] From,
	float[] To,
	double LoadMilliseconds);

/// <summary>Streamed cells of the Play-mode scene, and travelling between them.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private readonly CellStreamingService _cellStreaming;

	public Task<CellStreamingStateResult> GetCellStreamingStateAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var world = RequireRuntimeWorld();
			var entities = new List<Entity>();
			world.GetAllEntities(entities);
			var sources = new List<float[]>();
			foreach (var entry in world.View<CellStreamingSource>())
			{
				if (world.TryGetCurrentWorldMatrix(entry.Entity, out var matrix))
				{
					sources.Add([matrix.Translation.X, matrix.Translation.Y, matrix.Translation.Z]);
				}
			}

			if (_cellStreaming.TryGetStreamer(world, out var streamer) == false)
			{
				return new CellStreamingStateResult(false, sources, 0, 0, [], entities.Count);
			}

			var state = streamer.GetState();
			var cells = state
				.Where(cell => cell.Stage != CellStreamingStage.Unloaded)
				.Select(cell => $"({cell.Cell.X}, {cell.Cell.Y}) {cell.Stage}, {cell.EntityCount} entities")
				.ToList();
			var loaded = state.Count(cell => cell.Stage == CellStreamingStage.Loaded);

			return new CellStreamingStateResult(true, sources, loaded, state.Count, cells, entities.Count);
		}, cancellationToken);

	/// <summary>Moves the first streaming source the way gameplay teleports: request the cells, wait, then move.</summary>
	public async Task<CellStreamingTeleportResult> TeleportStreamingSourceAsync(
		Vector3 destination,
		CancellationToken cancellationToken)
	{
		var start = Stopwatch.GetTimestamp();
		var (world, source, request) = await Enqueue(() =>
		{
			var world = RequireRuntimeWorld();
			foreach (var entry in world.View<CellStreamingSource>())
			{
				return (world, entry.Entity, _cellStreaming.Request(world, destination));
			}

			throw new InvalidOperationException("No entity of the Play-mode scene has a CellStreamingSource.");
		}, cancellationToken).ConfigureAwait(false);
		try
		{
			await request.Loaded.WaitAsync(cancellationToken).ConfigureAwait(false);
			var loadTime = Stopwatch.GetElapsedTime(start);

			return await Enqueue(() =>
			{
				if (world.IsAlive(source) == false || world.TryGetCurrentWorldMatrix(source, out var matrix) == false)
				{
					throw new InvalidOperationException("The streaming source went away while the cells loaded.");
				}

				world.SetWorldTransform(source, destination);
				var name = world.HasComponent<NameComponent>(source)
					? world.GetComponent<NameComponent>(source).Name ?? string.Empty
					: string.Empty;
				var from = matrix.Translation;

				return new CellStreamingTeleportResult(
					name,
					[from.X, from.Y, from.Z],
					[destination.X, destination.Y, destination.Z],
					loadTime.TotalMilliseconds);
			}, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// Streaming state belongs to the editor's thread.
			await Enqueue(() =>
			{
				request.Dispose();

				return true;
			}, CancellationToken.None).ConfigureAwait(false);
		}
	}

	private World RequireRuntimeWorld()
	{
		return _playSession.RuntimeScene?.World
			?? throw new InvalidOperationException("Cells stream in Play mode; enter Play mode first.");
	}
}
