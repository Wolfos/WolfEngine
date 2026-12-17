using System.Numerics;
using System.Runtime.CompilerServices;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// The engine's <see cref="ITerrainQueries"/>: samples each terrain's <see cref="TerrainRuntimeData"/>, the CPU heights
/// and normals that physics and the renderer share, and keeps per world which terrains there are and where they stand.
/// </summary>
/// <remarks>
/// A world's terrains are checked at most once per <see cref="TerrainQuerySystem"/> frame, on the first query after
/// it runs, or on every query in a world no system advances, such as in a test. A check brings each terrain's heights
/// up to date with its asset and component, which looks the asset up and walks its tiles, so between checks a query
/// only samples.
/// </remarks>
internal sealed class TerrainQueries : ITerrainQueries
{
	private readonly ConditionalWeakTable<World, TerrainWorldState> _states = new();

	public bool TrySample(World world, Vector3 position, out TerrainSample sample)
	{
		var terrains = GetState(world).GetTerrains(world);
		var found = false;
		sample = default;
		for (var i = 0; i < terrains.Count; i++)
		{
			var terrain = terrains[i];
			var runtime = terrain.Runtime;
			if (runtime.TrySampleSurface(terrain.LocalToWorld, position, out var point, out var normal) == false)
			{
				continue;
			}

			// Where terrains overlap the highest surface is the ground, as for physics; the first one wins a tie.
			if (found && point.Y <= sample.Point.Y)
			{
				continue;
			}

			found = true;
			sample = new TerrainSample(terrain.Entity, point, normal);
		}

		return found;
	}

	public bool TrySampleHeight(World world, Vector3 position, out float height)
	{
		if (TrySample(world, position, out var sample))
		{
			height = sample.Height;
			return true;
		}

		height = 0.0f;
		return false;
	}

	public int GetVersion(World world)
	{
		var state = GetState(world);
		state.GetTerrains(world);

		return state.Version;
	}

	/// <summary>Starts a new frame for <paramref name="world"/>: its next query checks its terrains again.</summary>
	internal void Advance(World world)
	{
		GetState(world).Frame++;
	}

	/// <summary>
	/// Forgets what <paramref name="world"/>'s queries found, so they no longer hold its terrains' runtimes, such as
	/// when the world is removed.
	/// </summary>
	internal void RemoveWorld(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		_states.Remove(world);
	}

	private TerrainWorldState GetState(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		return _states.GetValue(world, static _ => new TerrainWorldState());
	}

	/// <summary>The terrains a world's queries answer from, as of its last check, and the version they make.</summary>
	private sealed class TerrainWorldState
	{
		private readonly List<TerrainRecord> _terrains = [];
		private long _checkedFrame = -1;

		public long Frame;
		public int Version;

		public List<TerrainRecord> GetTerrains(World world)
		{
			if (Frame == 0 || _checkedFrame != Frame)
			{
				Refresh(world);
				_checkedFrame = Frame;
			}

			return _terrains;
		}

		/// <summary>
		/// Brings every terrain's heights up to date and records where it stands. Any difference from the last check,
		/// in which terrains answer, their order, their placement or their heights, changes <see cref="Version"/>.
		/// </summary>
		private void Refresh(World world)
		{
			var changed = false;
			var count = 0;
			foreach (var entry in world.View<WorldTransform, TerrainComponent>())
			{
				var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(world, entry.Entity);
				if (runtime.EnsureSampling(entry.Second) == false)
				{
					continue;
				}

				// The current matrix: WorldTransform lags a terrain moved since transforms last resolved.
				var localToWorld = world.TryGetCurrentWorldMatrix(entry.Entity, out var current)
					? current
					: entry.First.LocalToWorld;
				var record = new TerrainRecord(entry.Entity, runtime, localToWorld, runtime.RuntimeVersion);
				if (count == _terrains.Count)
				{
					_terrains.Add(record);
					changed = true;
				}
				else if (_terrains[count] != record)
				{
					_terrains[count] = record;
					changed = true;
				}

				count++;
			}

			if (count < _terrains.Count)
			{
				_terrains.RemoveRange(count, _terrains.Count - count);
				changed = true;
			}

			if (changed)
			{
				Version++;
			}
		}
	}

	/// <summary>One terrain as a check found it.</summary>
	/// <param name="RuntimeVersion">The runtime's <see cref="TerrainRuntimeData.RuntimeVersion"/> at the check.</param>
	private readonly record struct TerrainRecord(
		Entity Entity,
		TerrainRuntimeData Runtime,
		Matrix4x4 LocalToWorld,
		int RuntimeVersion);
}
