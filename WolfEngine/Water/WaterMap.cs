using System.Numerics;

namespace WolfEngine;

/// <summary>A water body in world space, as the water map rasterises it.</summary>
/// <param name="Look">
/// Which water the body is, for what reads the map without drawing the body, such as under-water fog: an index the
/// map's owner gives meaning to. See <see cref="WaterFrame.Looks"/>.
/// </param>
internal abstract record WaterMapShape(int Look);

/// <summary>A river's world-space centreline samples; see <see cref="WaterRiverPath"/>.</summary>
internal sealed record WaterMapRiver(WaterPathSample[] Samples, int Look = 0) : WaterMapShape(Look);

/// <summary>A lake's world-space outline in XZ, with Z as Y, and the height of its surface.</summary>
internal sealed record WaterMapLake(Vector2[] Outline, float SurfaceHeight, int Look = 0) : WaterMapShape(Look);

/// <summary>The water surface at one point of the water map.</summary>
/// <param name="Height">World height of the surface.</param>
/// <param name="Flow">How fast the surface moves along X and Z, in metres per second.</param>
/// <param name="Foam">Foam from the body's points, 0 to 1.</param>
/// <param name="Look">The <see cref="WaterMapShape.Look"/> of the body whose surface this is.</param>
internal readonly record struct WaterSurfaceSample(float Height, Vector2 Flow, float Foam, int Look = 0);

/// <summary>
/// The water surface seen from above: world-space tiles of surface height, flow and foam, rasterised from water bodies
/// when they change. Underwater rendering reads a window of it around the camera, and the water shader reads flow and
/// foam from it. Built once and then only read, so the render thread can read it while the game thread builds the next.
/// See docs/water.md.
/// </summary>
/// <remarks>
/// <para>
/// Where bodies overlap, the higher surface wins, so a point counts as under water if it is under any of them. Stretches
/// of river steeper than <see cref="MaxRasterisedSlopeDegrees"/> are left out: a waterfall's face is not a surface to be
/// under, and leaving it out keeps the pool below it from reading as submerged under the fall.
/// </para>
/// <para>
/// A river covers the quads its render mesh is built from: between consecutive centreline samples, out to half the width
/// along each sample's <see cref="WaterPathSample.Right"/>, plus half a texel. Each quad is filled by scanline, so a
/// texel is visited about once however wide the river is. Where a tight bend folds quads over each other, the texel
/// takes the segment it is relatively nearest to.
/// </para>
/// </remarks>
internal sealed class WaterMap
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

	/// <summary>The look each stored look reads as, or null to read them as stored. See <see cref="WithLooks"/>.</summary>
	private readonly int[]? _looks;

	private WaterMap(Dictionary<(int X, int Z), float[]> tiles, int[]? looks = null)
	{
		_tiles = tiles;
		_looks = looks;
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
	/// The same surface with its looks translated: a texel built with look <c>n</c> reads as <c>looks[n]</c>, and as 0
	/// where <paramref name="looks"/> has no entry <c>n</c>. The tiles are shared rather than copied, so this is cheap
	/// enough to do whenever the looks change. Looks translate from how the map was built, not from an earlier
	/// translation.
	/// </summary>
	public WaterMap WithLooks(IReadOnlyList<int> looks)
	{
		ArgumentNullException.ThrowIfNull(looks);

		return new WaterMap(_tiles, looks.ToArray());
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
			TranslateLook(tile[offset + 4]));
		return true;
	}

	/// <summary>
	/// Copies a square window of texels starting at a global texel coordinate into <paramref name="destination"/>, rows
	/// along X, <see cref="TexelStride"/> floats per texel, keeping the higher surface where a texel already holds water.
	/// Fill the window with <see cref="NoWaterHeight"/> first; texels this map has no water in are left alone.
	/// </summary>
	public void MergeWindow(int originX, int originZ, int size, Span<float> destination) =>
		MergeRegion(originX, originZ, size, size, destination);

	/// <summary>
	/// <see cref="MergeWindow"/> for a rectangle of <paramref name="width"/> by <paramref name="height"/> texels, rows of
	/// <paramref name="width"/> along X.
	/// </summary>
	public void MergeRegion(int originX, int originZ, int width, int height, Span<float> destination)
	{
		if (destination.Length < width * height * TexelStride)
		{
			throw new ArgumentException("The destination is smaller than the region.", nameof(destination));
		}

		foreach (var (key, tile) in _tiles)
		{
			var tileOriginX = key.X * TileTexels;
			var tileOriginZ = key.Z * TileTexels;
			var startX = Math.Max(originX, tileOriginX);
			var startZ = Math.Max(originZ, tileOriginZ);
			var endX = Math.Min(originX + width, tileOriginX + TileTexels);
			var endZ = Math.Min(originZ + height, tileOriginZ + TileTexels);
			for (var z = startZ; z < endZ; z++)
			{
				for (var x = startX; x < endX; x++)
				{
					var source = TexelOffset(x - tileOriginX, z - tileOriginZ);
					if (tile[source] <= NoWaterThreshold)
					{
						continue;
					}

					var target = (((z - originZ) * width) + (x - originX)) * TexelStride;
					if (tile[source] <= destination[target])
					{
						continue;
					}

					tile.AsSpan(source, TexelStride).CopyTo(destination.Slice(target, TexelStride));
					if (_looks is not null)
					{
						destination[target + 4] = TranslateLook(tile[source + 4]);
					}
				}
			}
		}
	}

	private static void RasteriseRiver(Dictionary<(int X, int Z), float[]> tiles, WaterPathSample[] samples, int look)
	{
		if (samples.Length < 2)
		{
			return;
		}

		var maxSlope = MathF.Tan(MaxRasterisedSlopeDegrees * MathF.PI / 180.0f);
		var halfTexel = TexelSizeMeters * 0.5f;

		// Each sample's two bank corners, worked out once so neighbouring quads share their edge exactly and a texel on
		// it is filled by one of them, never both or neither.
		var left = new Vector2[samples.Length];
		var right = new Vector2[samples.Length];
		for (var i = 0; i < samples.Length; i++)
		{
			var sample = samples[i];
			var centre = new Vector2(sample.Position.X, sample.Position.Z);
			var across = new Vector2(sample.Right.X, sample.Right.Z);
			var acrossLength = across.Length();
			across = acrossLength > 1e-6f
				? across / acrossLength
				: new Vector2(sample.Tangent.Z, -sample.Tangent.X);
			var reach = (sample.Width * 0.5f) + halfTexel;
			left[i] = centre - (across * reach);
			right[i] = centre + (across * reach);
		}

		var scratch = new RiverScratch(look);
		Span<float> crossings = stackalloc float[4];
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

			var segment = new RiverSegment(a, b, a2, direction, lengthSquared, direction / length);
			ReadOnlySpan<Vector2> quad = [left[i], left[i + 1], right[i + 1], right[i]];
			FillQuad(quad, crossings, scratch, segment);
		}

		scratch.MergeInto(tiles);
	}

	/// <summary>
	/// Fills the texels whose centres are inside <paramref name="quad"/>, by scanline with the even-odd rule, so a quad a
	/// tight bend twisted into a bow tie fills its two triangles. Rows and columns are half-open, so quads that share an
	/// edge share its texels out between them.
	/// </summary>
	private static void FillQuad(
		ReadOnlySpan<Vector2> quad,
		Span<float> crossings,
		RiverScratch scratch,
		in RiverSegment segment)
	{
		var minZ = float.MaxValue;
		var maxZ = float.MinValue;
		for (var i = 0; i < quad.Length; i++)
		{
			minZ = MathF.Min(minZ, quad[i].Y);
			maxZ = MathF.Max(maxZ, quad[i].Y);
		}

		var firstRow = (int)MathF.Ceiling((minZ / TexelSizeMeters) - 0.5f);
		var lastRow = (int)MathF.Ceiling((maxZ / TexelSizeMeters) - 0.5f) - 1;
		for (var z = firstRow; z <= lastRow; z++)
		{
			var centreZ = (z + 0.5f) * TexelSizeMeters;
			var count = 0;
			for (var i = 0; i < quad.Length; i++)
			{
				var p = quad[i];
				var q = quad[(i + 1) % quad.Length];
				if (p.Y == q.Y)
				{
					continue;
				}

				// From the lower end, so an edge two quads share gives both the same crossing to the last bit.
				var low = p.Y < q.Y ? p : q;
				var high = p.Y < q.Y ? q : p;
				if (centreZ < low.Y || centreZ >= high.Y)
				{
					continue;
				}

				crossings[count] = low.X + ((centreZ - low.Y) * (high.X - low.X) / (high.Y - low.Y));
				count++;
			}

			crossings[..count].Sort();
			for (var i = 0; i + 1 < count; i += 2)
			{
				var firstColumn = (int)MathF.Ceiling((crossings[i] / TexelSizeMeters) - 0.5f);
				var endColumn = (int)MathF.Ceiling((crossings[i + 1] / TexelSizeMeters) - 0.5f);
				for (var x = firstColumn; x < endColumn; x++)
				{
					scratch.Offer(x, z, segment);
				}
			}
		}
	}

	private readonly record struct RiverSegment(
		WaterPathSample A,
		WaterPathSample B,
		Vector2 Start,
		Vector2 Direction,
		float LengthSquared,
		Vector2 FlowDirection);

	/// <summary>
	/// One river's surface before it joins the map: per texel, how near the centreline the best segment so far passed
	/// and that segment's surface. Kept apart from the map so a bend's overlapping quads compare with each other, not
	/// with other bodies, which compare by height when merged.
	/// </summary>
	private sealed class RiverScratch
	{
		/// <summary>Floats per texel: score, height, flow X, flow Z and foam.</summary>
		private const int Stride = 5;

		private readonly Dictionary<(int X, int Z), float[]> _tiles = new();
		private (int X, int Z) _lastKey = (int.MinValue, int.MinValue);
		private readonly int _look;
		private float[]? _lastTile;

		public RiverScratch(int look)
		{
			_look = look;
		}

		public void Offer(int x, int z, in RiverSegment segment)
		{
			var centre = new Vector2((x + 0.5f) * TexelSizeMeters, (z + 0.5f) * TexelSizeMeters);
			var t = Math.Clamp(Vector2.Dot(centre - segment.Start, segment.Direction) / segment.LengthSquared, 0.0f, 1.0f);
			var distance = Vector2.Distance(centre, segment.Start + (segment.Direction * t));
			var a = segment.A;
			var b = segment.B;
			var halfWidth = (a.Width + ((b.Width - a.Width) * t)) * 0.5f;
			var score = distance / Math.Max(halfWidth, 1e-3f);

			var tile = GetTile(x, z, out var tileOriginX, out var tileOriginZ);
			var offset = (((z - tileOriginZ) * TileTexels) + (x - tileOriginX)) * Stride;
			if (tile[offset] <= score)
			{
				return;
			}

			var speed = a.FlowSpeed + ((b.FlowSpeed - a.FlowSpeed) * t);
			tile[offset] = score;
			tile[offset + 1] = a.Position.Y + ((b.Position.Y - a.Position.Y) * t);
			tile[offset + 2] = segment.FlowDirection.X * speed;
			tile[offset + 3] = segment.FlowDirection.Y * speed;
			tile[offset + 4] = a.Foam + ((b.Foam - a.Foam) * t);
		}

		/// <summary>Writes every texel this river reached into the map's tiles, where no higher surface is already.</summary>
		public void MergeInto(Dictionary<(int X, int Z), float[]> tiles)
		{
			foreach (var (key, scratchTile) in _tiles)
			{
				if (tiles.TryGetValue(key, out var tile) == false)
				{
					tile = CreateEmptyTile();
					tiles.Add(key, tile);
				}

				for (var texel = 0; texel < TileTexels * TileTexels; texel++)
				{
					var source = texel * Stride;
					if (float.IsPositiveInfinity(scratchTile[source]))
					{
						continue;
					}

					var target = texel * TexelStride;
					var height = scratchTile[source + 1];
					if (tile[target] > NoWaterThreshold && tile[target] >= height)
					{
						continue;
					}

					tile[target] = height;
					tile[target + 1] = scratchTile[source + 2];
					tile[target + 2] = scratchTile[source + 3];
					tile[target + 3] = scratchTile[source + 4];
					tile[target + 4] = _look;
				}
			}
		}

		private float[] GetTile(int x, int z, out int originX, out int originZ)
		{
			var key = (FloorDiv(x, TileTexels), FloorDiv(z, TileTexels));
			originX = key.Item1 * TileTexels;
			originZ = key.Item2 * TileTexels;
			if (key == _lastKey)
			{
				return _lastTile!;
			}

			if (_tiles.TryGetValue(key, out var tile) == false)
			{
				tile = new float[TileTexels * TileTexels * Stride];
				for (var i = 0; i < tile.Length; i += Stride)
				{
					tile[i] = float.PositiveInfinity;
				}

				_tiles.Add(key, tile);
			}

			_lastKey = key;
			_lastTile = tile;
			return tile;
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
				if (SplineMath.ContainsXZ(outline, centre))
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

	private int TranslateLook(float stored)
	{
		var look = (int)stored;
		if (_looks is null)
		{
			return look;
		}

		return look >= 0 && look < _looks.Length ? _looks[look] : 0;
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
