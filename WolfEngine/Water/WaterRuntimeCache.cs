using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// Turns the scene's <see cref="WaterBody"/> components into what the renderer draws and reads: each body's chunk meshes,
/// built when its <see cref="Spline"/> changes, and one <see cref="WaterMap"/> per world. The map is the one
/// <see cref="WaterQuery"/> builds for gameplay, with each body's texels given its material's look, so a world's
/// rivers and lakes are rasterised once for both. An ocean is drawn with the <see cref="WaterOceanGrid"/> around each
/// view's camera, and its waves are handed to the frame at the world's water clock. Nothing is rebuilt on a frame where
/// nothing changed. Game thread only. See docs/water.md.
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

	/// <summary>
	/// Touches the draws of one world's water bodies, rebuilding the meshes of any whose spline changed. The ocean's
	/// grid is placed around <paramref name="cameraOrigin"/>.
	/// </summary>
	public void Gather(RenderGraph renderGraph, World world, GpuDrawDatabase database, Vector3 cameraOrigin)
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
		worldWater.Ocean = null;
		foreach (var entry in world.View<WorldTransform, WaterBody>())
		{
			ref var body = ref entry.Second;
			var spline = WaterBody.GetSpline(world, entry.Entity);
			if (body.IsValidWith(spline) == false)
			{
				continue;
			}

			// One ocean per world: the first one met.
			if (body.Kind == WaterBodyKind.Ocean && worldWater.Ocean is not null)
			{
				continue;
			}

			var material = body.Material.IsValid ? body.Material.Asset : null;
			if (material?.Water is null)
			{
				continue;
			}

			var key = (world.Id, entry.Entity);
			var signature = ComputeSignature(body, spline);
			var localToWorld = entry.First.LocalToWorld;
			if (_bodies.TryGetValue(key, out var runtime) == false)
			{
				runtime = new BodyRuntime();
				_bodies.Add(key, runtime);
			}

			if (body.Kind == WaterBodyKind.Ocean)
			{
				GatherOcean(
					renderGraph,
					database,
					entry.Entity,
					body,
					runtime,
					signature,
					localToWorld,
					material,
					cameraOrigin);
				worldWater.Ocean = runtime.Ocean;
				continue;
			}

			if (runtime.Meshes is null || runtime.Signature != signature)
			{
				runtime.Meshes = BuildMeshes(body, spline);
				runtime.Signature = signature;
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
	/// Forgets the bodies of this sync's worlds that it did not gather, takes each world's water map from
	/// <see cref="WaterQuery"/>, and returns the frame's water, or null when none of <paramref name="worlds"/> has any.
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
		WaterFrameOcean? ocean = null;
		for (var i = 0; i < (worlds?.Count ?? 0); i++)
		{
			var world = worlds![i];
			if (world is null || _worlds.TryGetValue(world.Id, out var worldWater) == false || worldWater.LastSeen != _stamp)
			{
				continue;
			}

			if (ocean is null && worldWater.Ocean is not null)
			{
				var phases = new float[WaterOceanWaves.WaveCount];
				worldWater.Ocean.Waves.GetPhases(WaterQuery.GetTimeSeconds(world), phases);
				ocean = new WaterFrameOcean(worldWater.Ocean.SeaLevel, worldWater.Ocean.Waves, worldWater.Ocean.Look, phases);
			}

			UpdateMap(world, worldWater);
			if (worldWater.Map.IsEmpty == false)
			{
				maps.Add(worldWater.Map);
			}
		}

		if (maps.Count == 0 && ocean is null)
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

		return new WaterFrame(maps, looks, ocean);
	}

	/// <summary>
	/// Touches the ocean grid's pieces around the camera, rebuilding them when the waves' height changed, and keeps the
	/// ocean for this sync's frame.
	/// </summary>
	private void GatherOcean(
		RenderGraph renderGraph,
		GpuDrawDatabase database,
		Entity entity,
		in WaterBody body,
		BodyRuntime runtime,
		int signature,
		in Matrix4x4 localToWorld,
		Material material,
		Vector3 cameraOrigin)
	{
		var look = GetLook(material);
		if (runtime.OceanPieces is null || runtime.Signature != signature)
		{
			var waves = WaterOceanWaves.Build(body.Ocean);
			runtime.OceanPieces = WaterOceanGrid.Build(waves.MaxHeight);
			runtime.Ocean = new WaterOcean(localToWorld.Translation.Y, waves, look);
			runtime.Signature = signature;
		}

		var seaLevel = localToWorld.Translation.Y;
		if (runtime.Ocean is null || runtime.Ocean.SeaLevel != seaLevel || runtime.Ocean.Look != look)
		{
			runtime.Ocean = new WaterOcean(seaLevel, runtime.Ocean?.Waves ?? WaterOceanWaves.Build(body.Ocean), look);
		}

		if (ReferenceEquals(runtime.Material, material) == false)
		{
			renderGraph.EnsureMaterialResources(material);
			runtime.Material = material;
		}

		runtime.LastSeen = _stamp;
		for (var i = 0; i < runtime.OceanPieces.Count; i++)
		{
			var piece = runtime.OceanPieces[i];
			var transform = WaterOceanGrid.GetPieceTransform(piece.Ring, cameraOrigin, seaLevel);
			database.TouchWaterChunk(entity, i, piece.Mesh, material, transform);
		}

		BodyCount++;
		ChunkCount += runtime.OceanPieces.Count;
	}

	/// <summary>
	/// Points the world at <see cref="WaterQuery"/>'s map, with each body's texels showing its material's look. A body
	/// this cache doesn't draw, such as one without a water material, reads as the first look. Only the small table of
	/// looks is made again when the map or a material changes; the tiles are shared.
	/// </summary>
	private void UpdateMap(World world, WorldWater worldWater)
	{
		var bodyMap = WaterQuery.GetBodyMap(world, out var bodies);
		var looks = worldWater.LooksScratch;
		looks.Clear();
		for (var i = 0; i < bodies.Count; i++)
		{
			var drawn = _bodies.TryGetValue((world.Id, bodies[i]), out var runtime) &&
			            runtime.Material is not null;
			looks.Add(drawn ? GetLook(runtime!.Material!) : 0);
		}

		if (ReferenceEquals(bodyMap, worldWater.BodyMap) &&
		    looks.SequenceEqual(worldWater.Looks))
		{
			return;
		}

		worldWater.BodyMap = bodyMap;
		worldWater.Looks = looks.ToArray();
		worldWater.Map = bodyMap.WithLooks(worldWater.Looks);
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

	private static IReadOnlyList<Mesh> BuildMeshes(in WaterBody body, in Spline spline)
	{
		return body.Kind == WaterBodyKind.Lake
			? WaterMeshBuilder.BuildLake(WaterBody.GetLakeOutline(spline))
			: WaterMeshBuilder.BuildRiver(WaterRiverPath.Sample(spline));
	}

	internal static WaterMapShape BuildShape(in WaterBody body, in Spline spline, in Matrix4x4 localToWorld, int look)
	{
		if (body.Kind == WaterBodyKind.Lake)
		{
			var points = WaterBody.GetLakeOutline(spline);
			var outline = new Vector2[points.Length];
			var surfaceHeight = Vector3.Transform(Vector3.Zero, localToWorld).Y;
			for (var i = 0; i < points.Length; i++)
			{
				var local = points[i];
				var world = Vector3.Transform(new Vector3(local.X, 0.0f, local.Z), localToWorld);
				outline[i] = new Vector2(world.X, world.Z);
			}

			return new WaterMapLake(outline, surfaceHeight, look);
		}

		var samples = WaterRiverPath.Sample(spline);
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

	internal static int ComputeSignature(in WaterBody body, in Spline spline)
	{
		var hash = new HashCode();
		hash.Add(body.Kind);
		if (body.Kind == WaterBodyKind.Ocean)
		{
			hash.Add(body.Ocean.WaveHeight);
			hash.Add(body.Ocean.Wavelength);
			hash.Add(body.Ocean.DirectionDegrees);
			hash.Add(body.Ocean.DirectionSpreadDegrees);
			hash.Add(body.Ocean.Choppiness);

			return hash.ToHashCode();
		}

		hash.Add(spline.ComputeSignature());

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
		public Material? Material;
		public int LastSeen;
		public IReadOnlyList<WaterOceanGridPiece>? OceanPieces;
		public WaterOcean? Ocean;
	}

	private sealed class WorldWater
	{
		/// <summary>The map drawn: <see cref="BodyMap"/> with <see cref="Looks"/>.</summary>
		public WaterMap Map = WaterMap.Empty;

		/// <summary>The map <see cref="WaterQuery"/> built, whose looks are body indices.</summary>
		public WaterMap? BodyMap;

		/// <summary>The look of each body index in <see cref="BodyMap"/>.</summary>
		public int[] Looks = [];

		public readonly List<int> LooksScratch = [];
		public int LastSeen;

		/// <summary>The ocean gathered in this sync, if the world has one.</summary>
		public WaterOcean? Ocean;
	}
}
