using System.Numerics;
using System.Runtime.CompilerServices;
using WolfEngine.ECS;

namespace WolfEngine;

/// <summary>
/// Asks a world where its water is: surface height, current and normal at a point, for swimming, floating props and
/// anything pushed by a river. Answers come from the world's <see cref="WaterBody"/> components, whether or not they
/// are drawn, and the ocean's waves at the world's water clock, which <see cref="WaterSystem"/> advances in game time.
/// Cheap enough to call many times a frame: a few map lookups, plus a short wave search when there is an ocean. Game
/// thread only; take <see cref="GetSurface"/> to read from other threads. See docs/water.md.
/// </summary>
public static class WaterQuery
{
	private static readonly ConditionalWeakTable<World, WaterWorldState> States = new();

	/// <summary>The water above or below <paramref name="position"/> now, or false where there is none.</summary>
	public static bool TrySample(World world, Vector3 position, out WaterSample sample)
	{
		var state = GetState(world);

		return state.GetSurface(world).TrySample(position, state.TimeSeconds, out sample);
	}

	/// <summary>
	/// The water above or below <paramref name="position"/> at <paramref name="timeSeconds"/> on the world's water clock,
	/// or false where there is none.
	/// </summary>
	public static bool TrySample(World world, Vector3 position, double timeSeconds, out WaterSample sample)
	{
		return GetState(world).GetSurface(world).TrySample(position, timeSeconds, out sample);
	}

	/// <summary>
	/// The world's water as it stands, to sample many points or to read from another thread. It does not follow later
	/// changes to the world's water bodies; take it again for those.
	/// </summary>
	public static WaterSurface GetSurface(World world)
	{
		return GetState(world).GetSurface(world);
	}

	/// <summary>
	/// The world's water clock, in seconds: game time since the world started, which stops while the world is paused.
	/// The ocean's waves are drawn at this time.
	/// </summary>
	public static double GetTimeSeconds(World world)
	{
		return GetState(world).TimeSeconds;
	}

	/// <summary>
	/// Sets the world's water clock, such as when loading a saved game. With <paramref name="hold"/>, the clock stays
	/// there until set again without it, so the waves stand still, such as for captures and tests.
	/// </summary>
	public static void SetTimeSeconds(World world, double timeSeconds, bool hold = false)
	{
		if (double.IsFinite(timeSeconds) == false)
		{
			throw new ArgumentOutOfRangeException(nameof(timeSeconds), timeSeconds, "The water clock needs a finite time.");
		}

		var state = GetState(world);
		state.TimeSeconds = timeSeconds;
		state.ClockHeld = hold;
	}

	/// <summary>
	/// The world's rivers and lakes rasterised, checked against its water bodies now, for the renderer to draw from the
	/// same map gameplay reads rather than build its own. Each texel's look is its body's index in
	/// <paramref name="bodies"/>; translate them with <see cref="WaterMap.WithLooks"/>. An index whose body is gone holds
	/// a default entity.
	/// </summary>
	internal static WaterMap GetBodyMap(World world, out IReadOnlyList<Entity> bodies)
	{
		var state = GetState(world);
		state.RefreshNow(world);
		bodies = state.MapBodies;

		return state.BodyMap;
	}

	/// <summary>Advances the world's water clock by a frame, and has the next query look for changed water bodies.</summary>
	internal static void Advance(World world, float deltaTime)
	{
		var state = GetState(world);
		state.Frame++;
		if (state.ClockHeld || float.IsFinite(deltaTime) == false || deltaTime <= 0.0f)
		{
			return;
		}

		state.TimeSeconds += deltaTime;
	}

	private static WaterWorldState GetState(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		return States.GetValue(world, static _ => new WaterWorldState());
	}

	/// <summary>
	/// A world's water clock and the surface built from its bodies. The surface is checked against the bodies at most
	/// once per <see cref="WaterSystem"/> frame, or on every query in a world no system advances, and rebuilt only when
	/// a body was added, removed, changed or moved.
	/// </summary>
	/// <remarks>
	/// The map is built once, with each body's index as its texels' look, so the renderer can share it and give each
	/// body its material's look; gameplay reads it with every look as 0.
	/// </remarks>
	private sealed class WaterWorldState
	{
		private static readonly int[] NoLooks = [];

		private readonly Dictionary<Entity, BodyRecord> _bodies = new();
		private readonly List<Entity> _removalScratch = [];
		private readonly Stack<int> _freeIndices = new();
		private List<WaterMapShape> _mapShapes = [];
		private Entity[] _mapBodies = [];
		private WaterMap _bodyMap = WaterMap.Empty;
		private WaterSurface _surface = WaterSurface.Empty;
		private long _checkedFrame = -1;
		private int _stamp;
		private int _nextIndex;

		public double TimeSeconds;
		public bool ClockHeld;
		public long Frame;

		public WaterMap BodyMap => _bodyMap;

		public IReadOnlyList<Entity> MapBodies => _mapBodies;

		public WaterSurface GetSurface(World world)
		{
			if (Frame == 0 || _checkedFrame != Frame)
			{
				RefreshNow(world);
			}

			return _surface;
		}

		/// <summary>Checks the surface against the bodies now, whether or not this frame already did.</summary>
		public void RefreshNow(World world)
		{
			Refresh(world);
			_checkedFrame = Frame;
		}

		private void Refresh(World world)
		{
			_stamp++;
			var changed = false;
			Entity oceanEntity = default;
			var hasOcean = false;
			foreach (var entry in world.View<WorldTransform, WaterBody>())
			{
				ref var body = ref entry.Second;
				var spline = WaterBody.GetSpline(world, entry.Entity);
				if (body.IsValidWith(spline) == false)
				{
					continue;
				}

				// One ocean per world: the first one met.
				if (body.Kind == WaterBodyKind.Ocean)
				{
					if (hasOcean)
					{
						continue;
					}

					hasOcean = true;
					oceanEntity = entry.Entity;
				}

				var signature = WaterRuntimeCache.ComputeSignature(body, spline);
				var localToWorld = entry.First.LocalToWorld;
				if (_bodies.TryGetValue(entry.Entity, out var record) == false)
				{
					record = new BodyRecord
					{
						Index = _freeIndices.Count > 0 ? _freeIndices.Pop() : _nextIndex++
					};
					_bodies.Add(entry.Entity, record);
				}

				record.Stamp = _stamp;
				if (record.Signature == signature &&
				    record.LocalToWorld == localToWorld &&
				    record.HasShape)
				{
					continue;
				}

				record.Signature = signature;
				record.LocalToWorld = localToWorld;
				record.HasShape = true;
				record.Shape = body.Kind == WaterBodyKind.Ocean
					? null
					: WaterRuntimeCache.BuildShape(body, spline, localToWorld, record.Index);
				record.Ocean = body.Kind == WaterBodyKind.Ocean
					? new WaterOcean(localToWorld.Translation.Y, WaterOceanWaves.Build(body.Ocean))
					: null;
				changed = true;
			}

			_removalScratch.Clear();
			foreach (var (entity, record) in _bodies)
			{
				if (record.Stamp != _stamp)
				{
					_removalScratch.Add(entity);
				}
			}

			for (var i = 0; i < _removalScratch.Count; i++)
			{
				_freeIndices.Push(_bodies[_removalScratch[i]].Index);
				_bodies.Remove(_removalScratch[i]);
				changed = true;
			}

			if (changed == false && _surface.Ocean == GetOcean(oceanEntity, hasOcean))
			{
				return;
			}

			var shapes = new List<WaterMapShape>(_bodies.Count);
			foreach (var record in _bodies.Values)
			{
				if (record.Shape is not null)
				{
					shapes.Add(record.Shape);
				}
			}

			// The map is rebuilt only when a river or lake changed, so moving the ocean does not rasterise them again.
			var map = _surface.Map;
			if (MapChanged(shapes))
			{
				_bodyMap = WaterMap.Build(shapes);
				map = _bodyMap.WithLooks(NoLooks);
				_mapShapes = shapes;
				_mapBodies = new Entity[_nextIndex];
				foreach (var (entity, record) in _bodies)
				{
					_mapBodies[record.Index] = entity;
				}
			}

			_surface = new WaterSurface(map, GetOcean(oceanEntity, hasOcean));
		}

		private bool MapChanged(List<WaterMapShape> shapes)
		{
			if (shapes.Count != _mapShapes.Count)
			{
				return true;
			}

			for (var i = 0; i < shapes.Count; i++)
			{
				if (ReferenceEquals(shapes[i], _mapShapes[i]) == false)
				{
					return true;
				}
			}

			return false;
		}

		private WaterOcean? GetOcean(Entity entity, bool hasOcean)
		{
			if (hasOcean == false)
			{
				return null;
			}

			return _bodies.TryGetValue(entity, out var record) ? record.Ocean : null;
		}
	}

	private sealed class BodyRecord
	{
		/// <summary>The look this body's texels are built with in the shared map: its slot, reused once it is gone.</summary>
		public int Index;
		public int Signature;
		public Matrix4x4 LocalToWorld;
		public bool HasShape;
		public WaterMapShape? Shape;
		public WaterOcean? Ocean;
		public int Stamp;
	}
}
