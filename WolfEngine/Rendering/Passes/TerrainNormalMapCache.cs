using System.Runtime.CompilerServices;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// The terrain tiles' normal maps: one RG16F texture per tile, a texel per heightmap sample holding the height gradient
/// there, written on the GPU by terrain_normal_map.compute.slang from the tile's heightmap and its neighbours'. The
/// terrain g-buffer samples it per pixel instead of deriving a normal at every vertex from the heights around it.
/// </summary>
/// <remarks>
/// A map is written again when the heightmap it was made from, or a neighbour's, changes texture or revision, which covers
/// imports, edits and authoring stroke previews; the gradient leaves out the height scale, so a new scale needs none.
/// Each map belongs to its tile's <see cref="TerrainDrawTile.NormalMapOwner"/> and is retired once the owner is gone.
/// Requests and writes happen within one <see cref="GpuDrawPass.RecordUpdate(RenderGraphContext)"/>, so a map is written
/// before any pass of its frame samples it.
/// </remarks>
internal sealed class TerrainNormalMapCache
{
	private const int NeighborCount = 9;
	private const int SweepIntervalFrames = 120;

	private static readonly string[] NeighborHeightmapFields =
		Enumerable.Range(0, NeighborCount).Select(index => $"neighborHeightmap{index}").ToArray();

	private static readonly string[] NeighborResidentMipFields =
		Enumerable.Range(0, NeighborCount).Select(index => $"neighborResidentMip{index}").ToArray();

	private readonly ComputeKernel _kernel;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly ConditionalWeakTable<object, Entry> _entriesByOwner = new();
	private readonly List<Entry> _entries = new();
	private readonly List<PendingWrite> _pending = new();
	private readonly Source[] _sourceScratch = new Source[NeighborCount];
	private IGfxDevice? _device;
	private int _framesSinceSweep;

	public TerrainNormalMapCache(ShaderSource shaderSource, BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);
		_kernel = new ComputeKernel(shaderSource, EngineShaderPrograms.TerrainNormalMap, "TerrainNormalMapCS");
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
	}

	/// <summary>Normal maps alive, for tests and diagnostics.</summary>
	internal int MapCount => _entries.Count;

	/// <summary>
	/// The shader resource handle of a tile's normal map, queueing a write when its heightmaps changed since the last one.
	/// False while any heightmap it reads is not resident yet, or when the map cannot be created; the shaders then take
	/// normals from the heights.
	/// </summary>
	/// <param name="heightmapHandle">The bindless handle of a heightmap, as the indirection table holds it.</param>
	public bool TryResolve(
		IGfxDevice device,
		TerrainDrawTileSet tileSet,
		int tileIndex,
		Func<Texture?, uint> heightmapHandle,
		uint errorTextureHandle,
		out uint normalMapHandle)
	{
		normalMapHandle = 0;
		var tile = tileSet.Tiles[tileIndex];
		var layout = tileSet.Layout;
		var width = layout.HeightmapWidth;
		var height = layout.HeightmapHeight;
		if (tile.Heightmap is null || width < 2 || height < 2)
		{
			return false;
		}

		EnsureDevice(device);
		var sources = _sourceScratch;
		var presentMask = 0u;
		for (var neighbor = 0; neighbor < NeighborCount; neighbor++)
		{
			sources[neighbor] = default;
			var offsetX = neighbor % 3 - 1;
			var offsetY = neighbor / 3 - 1;
			if (tileSet.TryGetTile(tile.Coordinate.Offset(offsetX, offsetY), out var neighborTile) == false ||
			    neighborTile.Heightmap is null)
			{
				continue;
			}

			var handle = heightmapHandle(neighborTile.Heightmap);
			if (handle == errorTextureHandle)
			{
				// Written from a heightmap that is not there yet, the map would be flat, and nothing would write it again.
				return false;
			}

			sources[neighbor] = new Source(
				neighborTile.Heightmap,
				neighborTile.HeightmapResourceRevision,
				neighborTile.ResidentMip,
				handle);
			presentMask |= 1u << neighbor;
		}

		var owner = ResolveOwner(tile);
		if (_entriesByOwner.TryGetValue(owner, out var entry) == false)
		{
			entry = new Entry(new WeakReference<object>(owner));
			_entriesByOwner.Add(owner, entry);
			_entries.Add(entry);
		}

		if (entry.Texture is null ||
		    entry.Texture.Descriptor.Width != width ||
		    entry.Texture.Descriptor.Height != height)
		{
			Retire(entry);
			try
			{
				entry.Texture = device.CreateTexture(new TextureDescriptor(
					width,
					height,
					TextureFormat.Rg16Float,
					TextureUsage.ShaderResource | TextureUsage.UnorderedAccess));
			}
			catch (Exception exception) when (exception is not OutOfMemoryException)
			{
				Console.WriteLine($"Terrain normal map {width}x{height} could not be created: {exception.Message}");
				return false;
			}

			entry.State = ResourceState.UnorderedAccess;
			entry.Written = false;
		}

		if (entry.Written == false || entry.HasSameSources(sources) == false)
		{
			var outputHandle = _bindlessRegistry.RegisterRwTexture(entry.Texture);
			if (outputHandle.IsValid == false || outputHandle.Value == _bindlessRegistry.ErrorRwTextureHandle.Value)
			{
				return false;
			}

			entry.SetSources(sources);
			entry.Written = true;
			_pending.Add(new PendingWrite(entry, (Source[])sources.Clone(), presentMask, width, height, outputHandle.Value));
		}

		var shaderResource = _bindlessRegistry.RegisterTexture(entry.Texture);
		if (shaderResource.IsValid == false || shaderResource.Value == _bindlessRegistry.ErrorTextureHandle.Value)
		{
			return false;
		}

		normalMapHandle = shaderResource.Value;
		return true;
	}

	/// <summary>
	/// Writes the maps queued this frame and leaves every map readable by shaders. Retires, now and then, the maps of tiles
	/// that are gone.
	/// </summary>
	public void RecordPendingWrites(IGfxCommandList commandList, IGfxDevice device)
	{
		if (_pending.Count > 0)
		{
			_kernel.Bind(commandList, device);
			var writer = _kernel.Writer("TerrainNormalMapParams");
			for (var i = 0; i < _pending.Count; i++)
			{
				var write = _pending[i];
				var texture = write.Entry.Texture;
				if (texture is null)
				{
					continue;
				}

				if (write.Entry.State != ResourceState.UnorderedAccess)
				{
					commandList.Barrier(new ResourceBarrierDescription(texture, write.Entry.State, ResourceState.UnorderedAccess));
					write.Entry.State = ResourceState.UnorderedAccess;
				}

				writer.Clear();
				for (var neighbor = 0; neighbor < NeighborCount; neighbor++)
				{
					writer.SetUInt(NeighborHeightmapFields[neighbor], write.Sources[neighbor].Handle);
					writer.SetUInt(NeighborResidentMipFields[neighbor], (uint)write.Sources[neighbor].ResidentMip);
				}

				writer.SetUInt("neighborPresentMask", write.PresentMask);
				writer.SetUInt("heightmapWidth", (uint)write.Width);
				writer.SetUInt("heightmapHeight", (uint)write.Height);
				writer.SetUInt("outputHandle", write.OutputHandle);
				commandList.SetComputeConstants(writer.RegisterIndex, writer.AsBytes());
				_kernel.Dispatch(commandList, write.Width, write.Height);
				commandList.Barrier(new ResourceBarrierDescription(texture, ResourceState.UnorderedAccess, ResourceState.ShaderResource));
				write.Entry.State = ResourceState.ShaderResource;
			}

			_pending.Clear();
		}

		if (++_framesSinceSweep >= SweepIntervalFrames)
		{
			_framesSinceSweep = 0;
			RetireOrphans();
		}
	}

	private static object ResolveOwner(in TerrainDrawTile tile)
	{
		if (tile.NormalMapOwner is { } reference && reference.TryGetTarget(out var owner))
		{
			return owner;
		}

		return tile.Heightmap!;
	}

	private void EnsureDevice(IGfxDevice device)
	{
		if (ReferenceEquals(_device, device))
		{
			return;
		}

		for (var i = 0; i < _entries.Count; i++)
		{
			Retire(_entries[i]);
		}

		_entries.Clear();
		_entriesByOwner.Clear();
		_pending.Clear();
		_device = device;
	}

	private void RetireOrphans()
	{
		for (var i = _entries.Count - 1; i >= 0; i--)
		{
			var entry = _entries[i];
			if (entry.Owner.TryGetTarget(out _))
			{
				continue;
			}

			Retire(entry);
			_entries.RemoveAt(i);
		}
	}

	private void Retire(Entry entry)
	{
		if (entry.Texture is null)
		{
			return;
		}

		for (var i = _pending.Count - 1; i >= 0; i--)
		{
			if (ReferenceEquals(_pending[i].Entry, entry))
			{
				_pending.RemoveAt(i);
			}
		}

		TemporalResourceRetirement.RetireTexture(_device, entry.Texture, entry.State);
		entry.Texture = null;
		entry.Written = false;
	}

	/// <summary>A heightmap a map was written from: the texture and revision, and the handle the write read it through.</summary>
	private readonly record struct Source(Texture? Heightmap, int Revision, int ResidentMip, uint Handle)
	{
		public bool IsSameHeightmap(in Source other)
		{
			return ReferenceEquals(Heightmap, other.Heightmap) &&
			       Revision == other.Revision &&
			       ResidentMip == other.ResidentMip &&
			       Handle == other.Handle;
		}
	}

	private sealed class Entry
	{
		private readonly Source[] _sources = new Source[NeighborCount];

		public Entry(WeakReference<object> owner)
		{
			Owner = owner;
		}

		public WeakReference<object> Owner { get; }
		public IGfxTexture? Texture { get; set; }
		public ResourceState State { get; set; }

		/// <summary>Whether a write of the texture has been queued since it was created.</summary>
		public bool Written { get; set; }

		public bool HasSameSources(Source[] sources)
		{
			for (var i = 0; i < NeighborCount; i++)
			{
				if (_sources[i].IsSameHeightmap(sources[i]) == false)
				{
					return false;
				}
			}

			return true;
		}

		public void SetSources(Source[] sources)
		{
			sources.AsSpan().CopyTo(_sources);
		}
	}

	private readonly record struct PendingWrite(
		Entry Entry,
		Source[] Sources,
		uint PresentMask,
		int Width,
		int Height,
		uint OutputHandle);
}
