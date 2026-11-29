using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// Turns the scene's <see cref="WaterBody"/> components into what the renderer draws and reads: each body's chunk meshes,
/// built when its points change, and one <see cref="WaterMap"/> per world, built when any of that world's bodies change
/// or move. Nothing is rebuilt on a frame where nothing changed. Game thread only. See docs/water.md.
/// </summary>
internal sealed class WaterRuntimeCache
{
	/// <summary>How many distinct water materials under-water fog tells apart; further ones look like the first.</summary>
	public const int MaxLooks = 8;

	/// <summary>
	/// Syncs after which a world no view gathers is forgotten. Each view syncs only its own worlds, so a world one view
	/// does not show is not gone; one that no view has shown for this long is.
	/// </summary>
	private const int ForgetWorldAfterSyncs = 1024;

	private readonly Dictionary<(int World, Entity Entity), BodyRuntime> _bodies = new();
	private readonly Dictionary<int, WorldWater> _worlds = new();
	private readonly List<Material> _lookMaterials = [];
	private readonly List<(int World, Entity Entity)> _removalScratch = [];
	private int _stamp;

	/// <summary>Bodies drawn in the last sync, across every world.</summary>
	public int BodyCount { get; private set; }

	/// <summary>Chunks drawn in the last sync, across every world.</summary>
	public int ChunkCount { get; private set; }

	public void BeginSync()
	{
		_stamp++;
		BodyCount = 0;
		ChunkCount = 0;
	}

	/// <summary>Touches the draws of one world's water bodies, rebuilding the meshes of any whose points changed.</summary>
	public void Gather(RenderGraph renderGraph, World world, GpuDrawDatabase database)
	{
		ArgumentNullException.ThrowIfNull(renderGraph);
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(database);

		if (_worlds.TryGetValue(world.Id, out var worldWater) == false)
		{
			worldWater = new WorldWater();
			_worlds.Add(world.Id, worldWater);
		}

		worldWater.LastSeen = _stamp;
		foreach (var entry in world.View<WorldTransform, WaterBody>())
		{
			ref var body = ref entry.Second;
			if (world.IsEnabled(entry.Entity) == false || body.IsValid == false)
			{
				continue;
			}

			var material = body.Material.IsValid ? body.Material.Asset : null;
			if (material?.Water is null)
			{
				continue;
			}

			var key = (world.Id, entry.Entity);
			var signature = ComputeSignature(body);
			var localToWorld = entry.First.LocalToWorld;
			if (_bodies.TryGetValue(key, out var runtime) == false)
			{
				runtime = new BodyRuntime();
				_bodies.Add(key, runtime);
			}

			if (runtime.Meshes is null || runtime.Signature != signature)
			{
				runtime.Meshes = BuildMeshes(body);
				runtime.Signature = signature;
				runtime.Shape = null;
			}

			if (runtime.Shape is null || runtime.LocalToWorld != localToWorld || ReferenceEquals(runtime.Material, material) == false)
			{
				runtime.LocalToWorld = localToWorld;
				runtime.Shape = BuildShape(body, localToWorld, GetLook(material));
				worldWater.Dirty = true;
			}

			if (ReferenceEquals(runtime.Material, material) == false)
			{
				renderGraph.EnsureMaterialResources(material);
				runtime.Material = material;
			}

			runtime.LastSeen = _stamp;
			for (var i = 0; i < runtime.Meshes.Count; i++)
			{
				database.TouchWaterChunk(entry.Entity, i, runtime.Meshes[i], material, localToWorld);
			}

			BodyCount++;
			ChunkCount += runtime.Meshes.Count;
		}
	}

	/// <summary>
	/// Forgets the bodies of this sync's worlds that it did not gather, rebuilds the water map of every world whose water
	/// changed, and returns the frame's water, or null when none of <paramref name="worlds"/> has any.
	/// </summary>
	public WaterFrame? EndSync(IReadOnlyList<World>? worlds)
	{
		_removalScratch.Clear();
		foreach (var (key, runtime) in _bodies)
		{
			if (runtime.LastSeen == _stamp || _worlds.TryGetValue(key.World, out var bodyWorld) == false)
			{
				continue;
			}

			if (bodyWorld.LastSeen == _stamp || _stamp - bodyWorld.LastSeen > ForgetWorldAfterSyncs)
			{
				_removalScratch.Add(key);
			}
		}

		for (var i = 0; i < _removalScratch.Count; i++)
		{
			_bodies.Remove(_removalScratch[i]);
			if (_worlds.TryGetValue(_removalScratch[i].World, out var removedFrom))
			{
				removedFrom.Dirty = true;
			}
		}

		var forgottenWorlds = _worlds
			.Where(pair => _stamp - pair.Value.LastSeen > ForgetWorldAfterSyncs)
			.Select(pair => pair.Key)
			.ToArray();
		for (var i = 0; i < forgottenWorlds.Length; i++)
		{
			_worlds.Remove(forgottenWorlds[i]);
		}

		var maps = new List<WaterMap>();
		for (var i = 0; i < (worlds?.Count ?? 0); i++)
		{
			var world = worlds![i];
			if (world is null || _worlds.TryGetValue(world.Id, out var worldWater) == false || worldWater.LastSeen != _stamp)
			{
				continue;
			}

			if (worldWater.Dirty)
			{
				worldWater.Map = WaterMap.Build(CollectShapes(world.Id));
				worldWater.Dirty = false;
			}

			if (worldWater.Map.IsEmpty == false)
			{
				maps.Add(worldWater.Map);
			}
		}

		if (maps.Count == 0)
		{
			return null;
		}

		var looks = new WaterLook[_lookMaterials.Count];
		for (var i = 0; i < looks.Length; i++)
		{
			var material = _lookMaterials[i];
			var water = material.Water ?? default;
			looks[i] = new WaterLook(
				water.AbsorptionPerMeter,
				new Vector3(material.Color.R, material.Color.G, material.Color.B));
		}

		return new WaterFrame(maps, looks);
	}

	private IEnumerable<WaterMapShape> CollectShapes(int worldId)
	{
		foreach (var (key, runtime) in _bodies)
		{
			if (key.World == worldId && runtime.Shape is not null)
			{
				yield return runtime.Shape;
			}
		}
	}

	/// <summary>The look index of a material, kept for as long as the cache lives so maps already built stay valid.</summary>
	private int GetLook(Material material)
	{
		for (var i = 0; i < _lookMaterials.Count; i++)
		{
			if (ReferenceEquals(_lookMaterials[i], material))
			{
				return i;
			}
		}

		if (_lookMaterials.Count >= MaxLooks)
		{
			return 0;
		}

		_lookMaterials.Add(material);
		return _lookMaterials.Count - 1;
	}

	private static IReadOnlyList<Mesh> BuildMeshes(in WaterBody body)
	{
		return body.Kind == WaterBodyKind.Lake
			? WaterMeshBuilder.BuildLake(body.Points)
			: WaterMeshBuilder.BuildRiver(WaterRiverPath.Sample(body.Points));
	}

	internal static WaterMapShape BuildShape(in WaterBody body, in Matrix4x4 localToWorld, int look)
	{
		if (body.Kind == WaterBodyKind.Lake)
		{
			var outline = new Vector2[body.Points.Length];
			var surfaceHeight = Vector3.Transform(Vector3.Zero, localToWorld).Y;
			for (var i = 0; i < body.Points.Length; i++)
			{
				var local = body.Points[i].Position;
				var world = Vector3.Transform(new Vector3(local.X, 0.0f, local.Z), localToWorld);
				outline[i] = new Vector2(world.X, world.Z);
			}

			return new WaterMapLake(outline, surfaceHeight, look);
		}

		var samples = WaterRiverPath.Sample(body.Points);
		var worldSamples = new WaterPathSample[samples.Length];
		for (var i = 0; i < samples.Length; i++)
		{
			var sample = samples[i];
			var right = Vector3.TransformNormal(sample.Right, localToWorld);
			var widthScale = right.Length();
			worldSamples[i] = sample with
			{
				Position = Vector3.Transform(sample.Position, localToWorld),
				Tangent = SafeNormalize(Vector3.TransformNormal(sample.Tangent, localToWorld)),
				Right = SafeNormalize(right),
				Width = sample.Width * widthScale
			};
		}

		return new WaterMapRiver(worldSamples, look);
	}

	private static int ComputeSignature(in WaterBody body)
	{
		var hash = new HashCode();
		hash.Add(body.Kind);
		hash.Add(body.Points.Length);
		for (var i = 0; i < body.Points.Length; i++)
		{
			var point = body.Points[i];
			hash.Add(point.Position);
			hash.Add(point.Width);
			hash.Add(point.FlowSpeed);
			hash.Add(point.Foam);
		}

		return hash.ToHashCode();
	}

	private static Vector3 SafeNormalize(Vector3 value)
	{
		var lengthSquared = value.LengthSquared();

		return lengthSquared > 1e-12f ? value / MathF.Sqrt(lengthSquared) : Vector3.UnitX;
	}

	private sealed class BodyRuntime
	{
		public int Signature;
		public IReadOnlyList<Mesh>? Meshes;
		public WaterMapShape? Shape;
		public Matrix4x4 LocalToWorld;
		public Material? Material;
		public int LastSeen;
	}

	private sealed class WorldWater
	{
		public WaterMap Map = WaterMap.Empty;
		public bool Dirty = true;
		public int LastSeen;
	}
}
