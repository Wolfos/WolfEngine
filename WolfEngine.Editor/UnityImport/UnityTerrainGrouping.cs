using System.Numerics;

namespace WolfEngine.Editor.UnityImport;

/// <summary>One Unity terrain as a tile of a <see cref="UnityTerrainGroup"/>.</summary>
internal sealed record UnityTerrainGroupTile(UnityTerrainExport Terrain, TerrainTileCoordinate Coordinate);

/// <summary>
/// Unity terrains that import as one tiled WolfEngine terrain: they share a size and a heightmap resolution, and sit on
/// one grid of that size. A terrain that matches no other is a group of one.
/// </summary>
internal sealed class UnityTerrainGroup
{
	internal UnityTerrainGroup(
		string name,
		IReadOnlyList<UnityTerrainGroupTile> tiles,
		Vector2 tileSizeMeters,
		int heightmapResolution,
		int alphamapResolution,
		Vector3 originCorner,
		float baseHeight,
		float heightScaleMeters,
		bool reencodesHeights)
	{
		Name = name;
		Tiles = tiles;
		TileSizeMeters = tileSizeMeters;
		HeightmapResolution = heightmapResolution;
		AlphamapResolution = alphamapResolution;
		OriginCorner = originCorner;
		BaseHeight = baseHeight;
		HeightScaleMeters = heightScaleMeters;
		ReencodesHeights = reencodesHeights;
	}

	/// <summary>The terrain's name: the Unity terrain's for a group of one, else what the Unity names share.</summary>
	public string Name { get; }

	/// <summary>The Unity terrains in export order, each with its tile coordinate.</summary>
	public IReadOnlyList<UnityTerrainGroupTile> Tiles { get; }

	public Vector2 TileSizeMeters { get; }

	/// <summary>Height samples per tile side, shared by every tile.</summary>
	public int HeightmapResolution { get; }

	/// <summary>Layer map texels per tile side: the largest of the Unity terrains'. Smaller alphamaps are resampled to it.</summary>
	public int AlphamapResolution { get; }

	/// <summary>The Unity position of tile (0, 0)'s corner, the corner a Unity terrain's position names.</summary>
	public Vector3 OriginCorner { get; }

	/// <summary>The world height a heightmap value of zero stands for, which is the entity's height.</summary>
	public float BaseHeight { get; }

	/// <summary>The height a heightmap value of 65535 stands for, above <see cref="BaseHeight"/>.</summary>
	public float HeightScaleMeters { get; }

	/// <summary>
	/// Whether the Unity terrains differ in height or height range, so their heights are re-encoded into the group's
	/// range; otherwise they carry over sample for sample.
	/// </summary>
	public bool ReencodesHeights { get; }

	/// <summary>
	/// Where the terrain entity goes: tile (0, 0) is centred on it, so it sits half a tile in from the corner a Unity
	/// position names, at the group's base height.
	/// </summary>
	public Vector3 EntityPosition => new(
		OriginCorner.X + (TileSizeMeters.X * 0.5f),
		BaseHeight,
		OriginCorner.Z + (TileSizeMeters.Y * 0.5f));
}

/// <summary>
/// Groups exported Unity terrains into tiled WolfEngine terrains and converts their heights into one height range.
/// Free of the project and the asset pipeline, so it can be tested on its own.
/// </summary>
/// <remarks>
/// <para>
/// Unity splits a large world into terrains of one size placed edge to edge, each with its own heightmap whose edge
/// samples repeat its neighbour's. A WolfEngine tiled terrain stores the same thing: tiles on a grid, vertex-centred
/// heights, both neighbours storing their shared edge (see docs/terrain.md). So terrains that share a size and a
/// heightmap resolution, and sit on one grid, become tiles of one terrain. Alphamap resolution need not match: smaller
/// ones are resampled to the largest. A terrain off the grid, or of another size, becomes a terrain of its own.
/// </para>
/// <para>
/// Tile (0, 0) is the grid cell nearest the middle of the group's bounding rectangle, so the entity sits among its
/// tiles rather than at a far corner.
/// </para>
/// </remarks>
internal static class UnityTerrainGrouping
{
	/// <summary>How far, in metres, a terrain may sit off its group's grid, or its size differ, and still join it.</summary>
	public const float PositionToleranceMeters = 0.05f;

	/// <summary>Below this, in metres, terrains' heights and height ranges count as equal and carry over unchanged.</summary>
	public const float HeightToleranceMeters = 0.01f;

	public static IReadOnlyList<UnityTerrainGroup> Group(IReadOnlyList<UnityTerrainExport> terrains)
	{
		ArgumentNullException.ThrowIfNull(terrains);

		var builders = new List<GroupBuilder>();
		foreach (var terrain in terrains)
		{
			var joined = false;
			foreach (var builder in builders)
			{
				if (builder.TryAdd(terrain))
				{
					joined = true;
					break;
				}
			}

			if (joined == false)
			{
				builders.Add(new GroupBuilder(terrain));
			}
		}

		return builders.Select(builder => builder.Build()).ToList();
	}

	/// <summary>
	/// A Unity terrain's heights as the group's heightmap values: unchanged when the group does not re-encode, otherwise
	/// moved into the group's base height and range.
	/// </summary>
	/// <param name="heights">The exported heights, little-endian 16-bit values, rows along +Z.</param>
	public static ushort[] ConvertHeights(UnityTerrainGroup group, UnityTerrainExport terrain, ReadOnlySpan<byte> heights)
	{
		ArgumentNullException.ThrowIfNull(group);
		ArgumentNullException.ThrowIfNull(terrain);

		var count = heights.Length / 2;
		var values = new ushort[count];
		for (var i = 0; i < count; i++)
		{
			values[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(heights.Slice(i * 2, 2));
		}

		if (group.ReencodesHeights == false)
		{
			return values;
		}

		var offset = terrain.GetPosition().Y - group.BaseHeight;
		var range = terrain.GetSize().Y;
		for (var i = 0; i < count; i++)
		{
			var meters = offset + (values[i] / 65535.0f * range);
			values[i] = (ushort)Math.Clamp((int)MathF.Round(meters / group.HeightScaleMeters * 65535.0f), 0, ushort.MaxValue);
		}

		return values;
	}

	/// <summary>
	/// Makes every sample that tiles share equal in all of them, as their mean. Unity terrains stitched to their
	/// neighbours already agree; a few differ where an edge was sculpted on one side only, which would otherwise leave a
	/// step along the edge.
	/// </summary>
	/// <param name="heights">Each tile's heights, <paramref name="resolution"/> squared, rows along +Z.</param>
	/// <returns>The largest difference found between tiles sharing a sample, in heightmap values.</returns>
	public static int JoinSharedEdges(IReadOnlyDictionary<TerrainTileCoordinate, ushort[]> heights, int resolution)
	{
		ArgumentNullException.ThrowIfNull(heights);

		var step = resolution - 1;
		var shared = new Dictionary<(long X, long Y), List<(ushort[] Tile, int Index)>>();
		foreach (var (coordinate, tile) in heights)
		{
			for (var y = 0; y < resolution; y++)
			{
				for (var x = 0; x < resolution; x++)
				{
					var onEdge = x == 0 ||
						y == 0 ||
						x == step ||
						y == step;
					if (onEdge == false)
					{
						continue;
					}

					var key = (((long)coordinate.X * step) + x, ((long)coordinate.Y * step) + y);
					if (shared.TryGetValue(key, out var holders) == false)
					{
						holders = [];
						shared.Add(key, holders);
					}

					holders.Add((tile, (y * resolution) + x));
				}
			}
		}

		var largestDifference = 0;
		foreach (var holders in shared.Values)
		{
			if (holders.Count < 2)
			{
				continue;
			}

			var sum = 0;
			var lowest = int.MaxValue;
			var highest = int.MinValue;
			foreach (var (tile, index) in holders)
			{
				var value = tile[index];
				sum += value;
				lowest = Math.Min(lowest, value);
				highest = Math.Max(highest, value);
			}

			largestDifference = Math.Max(largestDifference, highest - lowest);
			if (highest == lowest)
			{
				continue;
			}

			var mean = (ushort)((sum + (holders.Count / 2)) / holders.Count);
			foreach (var (tile, index) in holders)
			{
				tile[index] = mean;
			}
		}

		return largestDifference;
	}

	/// <summary>
	/// Sizes the terrain's chunks to divide a tile evenly and to start on a height sample, near the component's 64 m
	/// default. The nearest level is drawn at the heightmap's spacing, as Unity does close up; ray tracing gets half.
	/// </summary>
	/// <remarks>
	/// A chunk spans a power-of-two number of sample spacings, at least <see cref="MinimumChunkQuads"/>, so a coarse
	/// terrain such as a distant background gets fewer, larger chunks instead of thousands of nearly empty ones.
	/// </remarks>
	public static void ApplyTo(ref TerrainComponent component, UnityTerrainGroup group)
	{
		ArgumentNullException.ThrowIfNull(group);

		component.WorldSizeMeters = group.TileSizeMeters;
		component.HeightScaleMeters = group.HeightScaleMeters;

		var spacings = Math.Max(group.HeightmapResolution - 1, 1);
		var sampleSpacing = group.TileSizeMeters.X / spacings;
		if (sampleSpacing <= 0.0f)
		{
			return;
		}

		var quads = ChooseChunkQuads(spacings, sampleSpacing);
		component.ChunkSizeMeters = quads * sampleSpacing;
		component.Lod0ResolutionInQuads = Math.Clamp(quads, 2, 1024);
		component.RayTracingResolutionInQuads = Math.Clamp(quads / 2, 1, 256);
	}

	/// <summary>The fewest sample spacings a chunk spans.</summary>
	public const int MinimumChunkQuads = 32;

	private const float TargetChunkSizeMeters = 64.0f;

	/// <summary>
	/// The power-of-two count of sample spacings per chunk closest to <see cref="TargetChunkSizeMeters"/>, at least
	/// <see cref="MinimumChunkQuads"/> and at most a whole tile. When the tile's spacing count is a power of two, as
	/// Unity's always is, the chunks divide the tile exactly.
	/// </summary>
	private static int ChooseChunkQuads(int spacings, float sampleSpacing)
	{
		var ideal = TargetChunkSizeMeters / sampleSpacing;
		var quads = 1;
		while (quads * 2 <= spacings && MathF.Abs(MathF.Log2(quads * 2 / ideal)) < MathF.Abs(MathF.Log2(quads / ideal)))
		{
			quads *= 2;
		}

		while (quads < MinimumChunkQuads && quads * 2 <= spacings)
		{
			quads *= 2;
		}

		return quads;
	}

	/// <summary>A Unity terrain tree as a placed foliage instance in the group terrain entity's local space.</summary>
	public static FoliageInstance CreateTreeInstance(UnityTerrainGroup group, UnityTerrainGroupTile tile, UnityTreeExport tree, int typeIndex)
	{
		ArgumentNullException.ThrowIfNull(group);
		ArgumentNullException.ThrowIfNull(tile);
		ArgumentNullException.ThrowIfNull(tree);

		var size = tile.Terrain.GetSize();
		var instance = UnityTerrainConversion.CreateTreeInstance(tree, size, typeIndex);
		var tileCentre = new Vector3(
			tile.Coordinate.X * group.TileSizeMeters.X,
			tile.Terrain.GetPosition().Y - group.BaseHeight,
			tile.Coordinate.Y * group.TileSizeMeters.Y);

		return instance with { Position = instance.Position + tileCentre };
	}

	/// <summary>
	/// The name of a group of several terrains: what their names start with, without trailing separators, or
	/// <c>Terrain</c> when they share nothing useful.
	/// </summary>
	public static string GetGroupName(IReadOnlyList<string> names)
	{
		ArgumentNullException.ThrowIfNull(names);

		if (names.Count == 0) return "Terrain";
		if (names.Count == 1) return string.IsNullOrWhiteSpace(names[0]) ? "Terrain" : names[0];

		var prefix = names[0];
		foreach (var name in names)
		{
			var length = 0;
			while (length < prefix.Length && length < name.Length && prefix[length] == name[length])
			{
				length++;
			}

			prefix = prefix[..length];
		}

		prefix = prefix.TrimEnd(' ', '_', '-', '(', '.', ',');

		return prefix.Length >= 3 ? prefix : "Terrain";
	}

	private sealed class GroupBuilder
	{
		private readonly List<(UnityTerrainExport Terrain, int X, int Y)> _members = [];
		private readonly HashSet<(int X, int Y)> _cells = [];
		private readonly Vector3 _anchor;
		private readonly Vector3 _size;
		private readonly int _heightmapResolution;

		public GroupBuilder(UnityTerrainExport first)
		{
			_anchor = first.GetPosition();
			_size = first.GetSize();
			_heightmapResolution = first.HeightmapResolution;
			_members.Add((first, 0, 0));
			_cells.Add((0, 0));
		}

		public bool TryAdd(UnityTerrainExport terrain)
		{
			if (terrain.HeightmapResolution != _heightmapResolution)
			{
				return false;
			}

			var size = terrain.GetSize();
			if (MathF.Abs(size.X - _size.X) > PositionToleranceMeters ||
			    MathF.Abs(size.Z - _size.Z) > PositionToleranceMeters ||
			    _size.X <= 0.0f ||
			    _size.Z <= 0.0f)
			{
				return false;
			}

			var offset = terrain.GetPosition() - _anchor;
			var cellX = MathF.Round(offset.X / _size.X);
			var cellY = MathF.Round(offset.Z / _size.Z);
			if (MathF.Abs(offset.X - (cellX * _size.X)) > PositionToleranceMeters ||
			    MathF.Abs(offset.Z - (cellY * _size.Z)) > PositionToleranceMeters)
			{
				return false;
			}

			var cell = ((int)cellX, (int)cellY);
			if (_cells.Add(cell) == false)
			{
				return false;
			}

			_members.Add((terrain, cell.Item1, cell.Item2));

			return true;
		}

		public UnityTerrainGroup Build()
		{
			// The anchor's cell on the grid through the world origin, so tiles count whole tiles from there.
			var anchorX = _size.X > 0.0f ? (int)MathF.Round(_anchor.X / _size.X) : 0;
			var anchorY = _size.Z > 0.0f ? (int)MathF.Round(_anchor.Z / _size.Z) : 0;
			var originX = -anchorX;
			var originY = -anchorY;

			var tiles = _members
				.Select(member => new UnityTerrainGroupTile(member.Terrain, new TerrainTileCoordinate(member.X - originX, member.Y - originY)))
				.ToList();

			var first = _members[0].Terrain;
			var firstBase = first.GetPosition().Y;
			var firstRange = first.GetSize().Y;
			var sameHeights = _members.All(member =>
				MathF.Abs(member.Terrain.GetPosition().Y - firstBase) <= HeightToleranceMeters &&
				MathF.Abs(member.Terrain.GetSize().Y - firstRange) <= HeightToleranceMeters);
			var baseHeight = firstBase;
			var heightScale = firstRange;
			if (sameHeights == false)
			{
				baseHeight = _members.Min(member => member.Terrain.GetPosition().Y);
				var top = _members.Max(member => member.Terrain.GetPosition().Y + member.Terrain.GetSize().Y);
				heightScale = MathF.Max(top - baseHeight, 0.01f);
			}

			var originCorner = new Vector3(
				_anchor.X + (originX * _size.X),
				_anchor.Y,
				_anchor.Z + (originY * _size.Z));
			var name = GetGroupName(_members.Select(member => member.Terrain.Name).ToList());

			return new UnityTerrainGroup(
				name,
				tiles,
				new Vector2(_size.X, _size.Z),
				_heightmapResolution,
				_members.Max(member => member.Terrain.AlphamapResolution),
				originCorner,
				baseHeight,
				heightScale,
				sameHeights == false);
		}
	}
}
