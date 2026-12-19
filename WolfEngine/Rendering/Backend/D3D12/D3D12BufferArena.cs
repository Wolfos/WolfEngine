using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;

namespace WolfEngine.Rendering.Backend.D3D12;

/// <summary>
/// Hands out ranges of a few large default-heap buffers, for GPU data made in thousands of small pieces, such as a
/// ray-traced scene's acceleration structures.
/// </summary>
/// <remarks>
/// A committed resource each costs about 0.3 ms to create and takes at least 64 KB of video memory. A terrain's
/// thousands of chunk acceleration structures, each a few kilobytes, took seconds to create that way and over a
/// gigabyte of memory. A range of a block costs neither. Ranges are freed when the GPU no longer uses them: free one
/// only from a retirement that waited for the GPU.
/// </remarks>
internal sealed unsafe class D3D12BufferArena : IDisposable
{
	private const ulong DefaultBlockSize = 32UL * 1024 * 1024;

	private readonly ComPtr<ID3D12Device> _device;
	private readonly ResourceStates _initialState;
	private readonly string _name;
	private readonly ulong _blockSize;
	private readonly bool _fillNewestBlockFirst;
	private readonly Lock _sync = new();
	private readonly List<Block> _blocks = [];
	private ulong _allocatedBytes;
	private bool _isDisposed;

	/// <param name="initialState">
	/// The state the blocks are created in and stay in: ranges of one block are used by different command lists at
	/// once, so a block is never transitioned. A buffer in COMMON is promoted to the state its first use needs.
	/// </param>
	/// <param name="fillNewestBlockFirst">
	/// Look for room in the newest block first, for ranges that mostly leave in the order they came, such as
	/// acceleration structures waiting to be compacted: the older blocks then empty and are freed, where filling their
	/// gaps would keep each of them in use.
	/// </param>
	public D3D12BufferArena(
		ComPtr<ID3D12Device> device,
		ResourceStates initialState,
		string name,
		ulong blockSize = DefaultBlockSize,
		bool fillNewestBlockFirst = false)
	{
		_device = device;
		_initialState = initialState;
		_name = name;
		_blockSize = blockSize;
		_fillNewestBlockFirst = fillNewestBlockFirst;
	}

	/// <summary>The bytes of video memory the arena's blocks take, used or not.</summary>
	public ulong ReservedBytes
	{
		get
		{
			lock (_sync)
			{
				var total = 0UL;
				foreach (var block in _blocks)
				{
					total += block.Size;
				}

				return total;
			}
		}
	}

	/// <summary>The bytes of the blocks handed out and not yet freed.</summary>
	public ulong AllocatedBytes
	{
		get
		{
			lock (_sync)
			{
				return _allocatedBytes;
			}
		}
	}

	public D3D12BufferAllocation Allocate(ulong sizeInBytes, ulong alignment)
	{
		ArgumentOutOfRangeException.ThrowIfZero(alignment);
		var size = Align(Math.Max(sizeInBytes, 1UL), alignment);
		lock (_sync)
		{
			ObjectDisposedException.ThrowIf(_isDisposed, this);
			_allocatedBytes += size;
			// A range larger than a quarter block gets a block of its own, freed with it, so one large structure does
			// not leave most of a shared block unused once it goes.
			if (size > _blockSize / 4)
			{
				var dedicated = CreateBlock(size, dedicated: true);
				dedicated.TryAllocate(size, alignment, out var dedicatedOffset);
				return new D3D12BufferAllocation(this, dedicated, dedicatedOffset, size);
			}

			for (var i = 0; i < _blocks.Count; i++)
			{
				var existing = _blocks[_fillNewestBlockFirst ? _blocks.Count - 1 - i : i];
				if (existing.IsDedicated == false && existing.TryAllocate(size, alignment, out var offset))
				{
					return new D3D12BufferAllocation(this, existing, offset, size);
				}
			}

			var block = CreateBlock(_blockSize, dedicated: false);
			block.TryAllocate(size, alignment, out var blockOffset);
			return new D3D12BufferAllocation(this, block, blockOffset, size);
		}
	}

	internal void Free(Block block, ulong offset, ulong size)
	{
		lock (_sync)
		{
			if (_isDisposed)
			{
				return;
			}

			block.Free(offset, size);
			_allocatedBytes -= size;
			// An empty shared block is kept only while it is the one spare: compacting acceleration structures moves
			// them into other blocks, and the blocks they leave would otherwise hold their memory for good.
			if (block.IsEmpty && (block.IsDedicated || HasOtherEmptySharedBlock(block)))
			{
				_blocks.Remove(block);
				block.Dispose();
			}
		}
	}

	private bool HasOtherEmptySharedBlock(Block block)
	{
		foreach (var other in _blocks)
		{
			if (ReferenceEquals(other, block) == false && other.IsDedicated == false && other.IsEmpty)
			{
				return true;
			}
		}

		return false;
	}

	public void Dispose()
	{
		lock (_sync)
		{
			if (_isDisposed)
			{
				return;
			}

			_isDisposed = true;
			foreach (var block in _blocks)
			{
				block.Dispose();
			}

			_blocks.Clear();
		}
	}

	private Block CreateBlock(ulong size, bool dedicated)
	{
		var desc = new ResourceDesc
		{
			Dimension = ResourceDimension.Buffer,
			Alignment = 0,
			Width = Align(size, 65536UL),
			Height = 1,
			DepthOrArraySize = 1,
			MipLevels = 1,
			Format = Format.FormatUnknown,
			SampleDesc = new SampleDesc(1, 0),
			Layout = TextureLayout.LayoutRowMajor,
			Flags = ResourceFlags.AllowUnorderedAccess
		};
		var heap = new HeapProperties(HeapType.Default);
		SilkMarshal.ThrowHResult(_device.CreateCommittedResource(&heap, HeapFlags.None, in desc, _initialState, null, out ComPtr<ID3D12Resource> resource));
		_ = resource.SetName($"{_name} block {_blocks.Count}");
		var block = new Block(resource, desc.Width, dedicated);
		_blocks.Add(block);
		return block;
	}

	private static ulong Align(ulong value, ulong alignment)
	{
		return (value + alignment - 1) / alignment * alignment;
	}

	/// <summary>One buffer, with its free ranges in offset order. Guarded by the arena's lock.</summary>
	internal sealed class Block : IDisposable
	{
		// Free ranges by offset, adjacent ones merged.
		private readonly List<(ulong Offset, ulong Size)> _free;
		private ComPtr<ID3D12Resource> _resource;

		public Block(ComPtr<ID3D12Resource> resource, ulong size, bool dedicated)
		{
			_resource = resource;
			Size = size;
			IsDedicated = dedicated;
			GpuAddress = resource.GetGPUVirtualAddress();
			_free = [(0UL, size)];
		}

		public ID3D12Resource* Resource => _resource.Handle;
		public ulong GpuAddress { get; }
		public ulong Size { get; }
		public bool IsDedicated { get; }
		public bool IsEmpty => _free.Count == 1 && _free[0].Size == Size;

		public bool TryAllocate(ulong size, ulong alignment, out ulong offset)
		{
			for (var i = 0; i < _free.Count; i++)
			{
				var (freeOffset, freeSize) = _free[i];
				var aligned = Align(freeOffset, alignment);
				var padding = aligned - freeOffset;
				if (padding + size > freeSize)
				{
					continue;
				}

				// Keep the alignment padding before the range and what is left after it as free ranges.
				var after = freeSize - padding - size;
				_free.RemoveAt(i);
				if (after > 0)
				{
					_free.Insert(i, (aligned + size, after));
				}

				if (padding > 0)
				{
					_free.Insert(i, (freeOffset, padding));
				}

				offset = aligned;
				return true;
			}

			offset = 0;
			return false;
		}

		public void Free(ulong offset, ulong size)
		{
			var index = 0;
			while (index < _free.Count && _free[index].Offset < offset)
			{
				index++;
			}

			_free.Insert(index, (offset, size));
			if (index + 1 < _free.Count && _free[index].Offset + _free[index].Size == _free[index + 1].Offset)
			{
				_free[index] = (_free[index].Offset, _free[index].Size + _free[index + 1].Size);
				_free.RemoveAt(index + 1);
			}

			if (index > 0 && _free[index - 1].Offset + _free[index - 1].Size == _free[index].Offset)
			{
				_free[index - 1] = (_free[index - 1].Offset, _free[index - 1].Size + _free[index].Size);
				_free.RemoveAt(index);
			}
		}

		public void Dispose()
		{
			_resource.Dispose();
			_resource = default;
		}
	}
}

/// <summary>A range of a <see cref="D3D12BufferArena"/> block, freed with <see cref="Free"/> once the GPU is done with it.</summary>
internal sealed unsafe class D3D12BufferAllocation
{
	private readonly D3D12BufferArena _arena;
	private readonly D3D12BufferArena.Block _block;
	private int _freed;

	internal D3D12BufferAllocation(D3D12BufferArena arena, D3D12BufferArena.Block block, ulong offset, ulong size)
	{
		_arena = arena;
		_block = block;
		Offset = offset;
		Size = size;
	}

	/// <summary>The block's buffer, which other allocations share: barriers on it cover them too.</summary>
	public ID3D12Resource* Resource => _block.Resource;

	public ulong Offset { get; }
	public ulong Size { get; }
	public ulong GpuAddress => _block.GpuAddress + Offset;

	public void Free()
	{
		if (Interlocked.Exchange(ref _freed, 1) == 0)
		{
			_arena.Free(_block, Offset, Size);
		}
	}
}
