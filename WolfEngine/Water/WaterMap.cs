using System.Numerics;

namespace WolfEngine;

/// <summary>A water body in world space, as the water map rasterises it.</summary>
/// <param name="Look">
/// Which water the body is, for what reads the map without drawing the body, such as under-water fog: an index the
/// map's owner gives meaning to. See <see cref="WaterFrame.Looks"/>.
/// </param>
public abstract record WaterMapShape(int Look);

/// <summary>A river's world-space centreline samples; see <see cref="WaterRiverPath"/>.</summary>
public sealed record WaterMapRiver(WaterPathSample[] Samples, int Look = 0) : WaterMapShape(Look);

/// <summary>A lake's world-space outline in XZ, with Z as Y, and the height of its surface.</summary>
public sealed record WaterMapLake(Vector2[] Outline, float SurfaceHeight, int Look = 0) : WaterMapShape(Look);

/// <summary>The water surface at one point of the water map.</summary>
/// <param name="Height">World height of the surface.</param>
/// <param name="Flow">How fast the surface moves along X and Z, in metres per second.</param>
/// <param name="Foam">Foam from the body's points, 0 to 1.</param>
/// <param name="Look">The <see cref="WaterMapShape.Look"/> of the body whose surface this is.</param>
public readonly record struct WaterSurfaceSample(float Height, Vector2 Flow, float Foam, int Look = 0);

/// <summary>
/// The water surface seen from above: world-space tiles of surface height, flow and foam, rasterised from water bodies
/// when they change. Underwater rendering reads a window of it around the camera, and the water shader reads flow and
/// foam from it. Built once and then only read, so the render thread can read it while the game thread builds the next.
/// See docs/water.md.
/// </summary>
/// <remarks>
/// Where bodies overlap, the higher surface wins, so a point counts as under water if it is under any of them. Stretches
/// of river steeper than <see cref="MaxRasterisedSlopeDegrees"/> are left out: a waterfall's face is not a surface to be
/// under, and leaving it out keeps the pool below it from reading as submerged under the fall.
/// </remarks>
public sealed class WaterMap
{
	/// <summary>Texels along each side of a tile.</summary>
	public const int TileTexels = 128;

	/// <summary>The width of a texel, in metres.</summary>
	public const float TexelSizeMeters = 0.5f;

	public const float TileSizeMeters = TileTexels * TexelSizeMeters;

	/// <summary>The height stored where there is no water. Far below anything, so a careless read still reads as dry.</summary>
	public const float NoWaterHeight = -1.0e30f;

	/// <summary>Any stored height at or below this means no water.</summary>
	public const float NoWaterThreshold = -1.0e29f;

	public const float MaxRasterisedSlopeDegrees = 45.0f;

	/// <summary>Floats per texel: height, flow X, flow Z, foam and look.</summary>
	public const int TexelStride = 5;

	private readonly Dictionary<(int X, int Z), float[]> _tiles;

	private WaterMap(Dictionary<(int X, int Z), float[]> tiles)
	{
		_tiles = tiles;
	}

	public static WaterMap Empty { get; } = new(new Dictionary<(int X, int Z), float[]>());

	public int TileCount => _tiles.Count;

	public bool IsEmpty => _tiles.Count == 0;

	public static WaterMap Build(IEnumerable<WaterMapShape> shapes)
	{
		ArgumentNullException.ThrowIfNull(shapes);

		var tiles = new Dictionary<(int X, int Z), float[]>();
		foreach (var shape in shapes)
		{
			switch (shape)
			{
				case WaterMapRiver river:
					RasteriseRiver(tiles, river.Samples, river.Look);
					break;

				case WaterMapLake lake:
					RasteriseLake(tiles, lake.Outline, lake.SurfaceHeight, lake.Look);
					break;
			}
		}

		return new WaterMap(tiles);
	}

	/// <summary>
	/// The surface at (<paramref name="x"/>, <paramref name="z"/>), filtered from the four nearest texels that hold
	/// water. False where none of them do.
	/// </summary>
	public bool TrySample(float x, float z, out WaterSurfaceSample sample)
	{
		var fx = (x / TexelSizeMeters) - 0.5f;
		var fz = (z / TexelSizeMeters) - 0.5f;
		var x0 = (int)MathF.Floor(fx);
		var z0 = (int)MathF.Floor(fz);
		var tx = fx - x0;
		var tz = fz - z0;

		var weightSum = 0.0f;
		var height = 0.0f;
		var flow = Vector2.Zero;
		var foam = 0.0f;
		var look = 0;
		var lookWeight = 0.0f;
		for (var dz = 0; dz < 2; dz++)
		{
			for (var dx = 0; dx < 2; dx++)
			{
				var weight = (dx == 0 ? 1.0f - tx : tx) * (dz == 0 ? 1.0f - tz : tz);
				if (weight <= 0.0f || TryGetTexel(x0 + dx, z0 + dz, out var texel) == false)
				{
					continue;
				}

				weightSum += weight;
				height += texel.Height * weight;
				flow += texel.Flow * weight;
				foam += texel.Foam * weight;

				// A look is an index, so it is the nearest texel's rather than a blend.
				if (weight > lookWeight)
				{
					lookWeight = weight;
					look = texel.Look;
				}
			}
		}

		if (weightSum <= 0.0f)
		{
			sample = default;
			return false;
		}

		sample = new WaterSurfaceSample(height / weightSum, flow / weightSum, foam / weightSum, look);
		return true;
	}

	/// <summary>The texel at a global texel coordinate, whose centre is at ((x + 0.5), (z + 0.5)) texels.</summary>
	public bool TryGetTexel(int x, int z, out WaterSurfaceSample texel)
	{
		var tileKey = (FloorDiv(x, TileTexels), FloorDiv(z, TileTexels));
		if (_tiles.TryGetValue(tileKey, out var tile) == false)
		{
			texel = default;
			return false;
		}

		var offset = TexelOffset(x - (tileKey.Item1 * TileTexels), z - (tileKey.Item2 * TileTexels));
		if (tile[offset] <= NoWaterThreshold)
		{
			texel = default;
			return false;
		}

		texel = new WaterSurfaceSample(
			tile[offset],
			new Vector2(tile[offset + 1], tile[offset + 2]),
			tile[offset + 3],
			(int)tile[offset + 4]);
		return true;
	}

	/// <summary>
	/// Copies a square window of texels starting at a global texel coordinate into <paramref name="destination"/>, rows
	/// along X, <see cref="TexelStride"/> floats per texel, keeping the higher surface where a texel already holds water.
	/// Fill the window with <see cref="NoWaterHeight"/> first; texels this map has no water in are left alone.
	/// </summary>
	public void MergeWindow(int originX, int originZ, int size, Span<float> destination)
	{
		if (destination.Length < size * size * TexelStride)
		{
			throw new ArgumentException("The destination is smaller than the window.", nameof(destination));
		}

		foreach (var (key, tile) in _tiles)
		{
			var tileOriginX = key.X * TileTexels;
			var tileOriginZ = key.Z * TileTexels;
			var startX = Math.Max(originX, tileOriginX);
			var startZ = Math.Max(originZ, tileOriginZ);
			var endX = Math.Min(originX + size, tileOriginX + TileTexels);
			var endZ = Math.Min(originZ + size, tileOriginZ + TileTexels);
			for (var z = startZ; z < endZ; z++)
			{
				for (var x = startX; x < endX; x++)
				{
					var source = TexelOffset(x - tileOriginX, z - tileOriginZ);
					if (tile[source] <= NoWaterThreshold)
					{
						continue;
					}

					var target = (((z - originZ) * size) + (x - originX)) * TexelStride;
					if (tile[source] <= destination[target])
					{
						continue;
					}

					tile.AsSpan(source, TexelStride).CopyTo(destination.Slice(target, TexelStride));
				}
			}
		}
	}

	private static void RasteriseRiver(Dictionary<(int X, int Z), float[]> tiles, WaterPathSample[] samples, int look)
	{
		var maxSlope = MathF.Tan(MaxRasterisedSlopeDegrees * MathF.PI / 180.0f);
		var halfTexel = TexelSizeMeters * 0.5f;

		// The best segment per texel for this river, so a bend's overlapping segments don't fight over a texel.
		var best = new Dictionary<(int X, int Z), (float Score, WaterSurfaceSample Surface)>();
		for (var i = 0; i < samples.Length - 1; i++)
		{
			var a = samples[i];
			var b = samples[i + 1];
			var a2 = new Vector2(a.Position.X, a.Position.Z);
			var b2 = new Vector2(b.Position.X, b.Position.Z);
			var direction = b2 - a2;
			var lengthSquared = direction.LengthSquared();
			if (lengthSquared < 1e-8f)
			{
				continue;
			}

			var length = MathF.Sqrt(lengthSquared);
			if (MathF.Abs(b.Position.Y - a.Position.Y) / length > maxSlope)
			{
				continue;
			}

			var flowDirection = direction / length;
			var reach = (Math.Max(a.Width, b.Width) * 0.5f) + TexelSizeMeters;
			var minX = (int)MathF.Floor((Math.Min(a2.X, b2.X) - reach) / TexelSizeMeters);
			var maxX = (int)MathF.Floor((Math.Max(a2.X, b2.X) + reach) / TexelSizeMeters);
			var minZ = (int)MathF.Floor((Math.Min(a2.Y, b2.Y) - reach) / TexelSizeMeters);
			var maxZ = (int)MathF.Floor((Math.Max(a2.Y, b2.Y) + reach) / TexelSizeMeters);
			for (var z = minZ; z <= maxZ; z++)
			{
				for (var x = minX; x <= maxX; x++)
				{
					var centre = new Vector2((x + 0.5f) * TexelSizeMeters, (z + 0.5f) * TexelSizeMeters);
					var t = Math.Clamp(Vector2.Dot(centre - a2, direction) / lengthSquared, 0.0f, 1.0f);
					var distance = Vector2.Distance(centre, a2 + (direction * t));
					var halfWidth = (a.Width + ((b.Width - a.Width) * t)) * 0.5f;

					// Half a texel of slack, so a bank-to-bank texel row is not lost to where its centre falls.
					if (distance > halfWidth + halfTexel)
					{
						continue;
					}

					var score = distance / Math.Max(halfWidth, 1e-3f);
					var key = (x, z);
					if (best.TryGetValue(key, out var existing) && existing.Score <= score)
					{
						continue;
					}

					var speed = a.FlowSpeed + ((b.FlowSpeed - a.FlowSpeed) * t);
					var surface = new WaterSurfaceSample(
						a.Position.Y + ((b.Position.Y - a.Position.Y) * t),
						flowDirection * speed,
						a.Foam + ((b.Foam - a.Foam) * t),
						look);
					best[key] = (score, surface);
				}
			}
		}

		foreach (var (key, value) in best)
		{
			WriteTexel(tiles, key.X, key.Z, value.Surface);
		}
	}

	private static void RasteriseLake(
		Dictionary<(int X, int Z), float[]> tiles,
		Vector2[] outline,
		float surfaceHeight,
		int look)
	{
		if (outline.Length < 3)
		{
			return;
		}

		var min = new Vector2(float.MaxValue);
		var max = new Vector2(float.MinValue);
		for (var i = 0; i < outline.Length; i++)
		{
			min = Vector2.Min(min, outline[i]);
			max = Vector2.Max(max, outline[i]);
		}

		var minX = (int)MathF.Floor(min.X / TexelSizeMeters);
		var maxX = (int)MathF.Floor(max.X / TexelSizeMeters);
		var minZ = (int)MathF.Floor(min.Y / TexelSizeMeters);
		var maxZ = (int)MathF.Floor(max.Y / TexelSizeMeters);
		var surface = new WaterSurfaceSample(surfaceHeight, Vector2.Zero, 0.0f, look);
		for (var z = minZ; z <= maxZ; z++)
		{
			for (var x = minX; x <= maxX; x++)
			{
				var centre = new Vector2((x + 0.5f) * TexelSizeMeters, (z + 0.5f) * TexelSizeMeters);
				if (WaterPolygon.Contains(outline, centre))
				{
					WriteTexel(tiles, x, z, surface);
				}
			}
		}
	}

	/// <summary>Writes a texel unless a higher surface is already there.</summary>
	private static void WriteTexel(Dictionary<(int X, int Z), float[]> tiles, int x, int z, WaterSurfaceSample surface)
	{
		var key = (FloorDiv(x, TileTexels), FloorDiv(z, TileTexels));
		if (tiles.TryGetValue(key, out var tile) == false)
		{
			tile = CreateEmptyTile();
			tiles.Add(key, tile);
		}

		var offset = TexelOffset(x - (key.Item1 * TileTexels), z - (key.Item2 * TileTexels));
		if (tile[offset] > NoWaterThreshold && tile[offset] >= surface.Height)
		{
			return;
		}

		tile[offset] = surface.Height;
		tile[offset + 1] = surface.Flow.X;
		tile[offset + 2] = surface.Flow.Y;
		tile[offset + 3] = surface.Foam;
		tile[offset + 4] = surface.Look;
	}

	private static float[] CreateEmptyTile()
	{
		var tile = new float[TileTexels * TileTexels * TexelStride];
		for (var i = 0; i < tile.Length; i += TexelStride)
		{
			tile[i] = NoWaterHeight;
		}

		return tile;
	}

	private static int TexelOffset(int localX, int localZ)
	{
		return ((localZ * TileTexels) + localX) * TexelStride;
	}

	private static int FloorDiv(int value, int divisor)
	{
		var quotient = value / divisor;
		if ((value % divisor) != 0 && (value < 0) != (divisor < 0))
		{
			quotient--;
		}

		return quotient;
	}
}
