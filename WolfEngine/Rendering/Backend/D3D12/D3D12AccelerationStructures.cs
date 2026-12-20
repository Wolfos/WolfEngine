using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Backend.D3D12;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct D3D12RayTracingInstanceData
{
	public float M11;
	public float M12;
	public float M13;
	public float M14;
	public float M21;
	public float M22;
	public float M23;
	public float M24;
	public float M31;
	public float M32;
	public float M33;
	public float M34;
	public uint InstanceIdAndMask;
	public uint InstanceContributionAndFlags;
	public ulong AccelerationStructure;

	// D3D12_RAYTRACING_INSTANCE_FLAG_FORCE_NON_OPAQUE, which overrides the BLAS geometry's opaque flag.
	private const uint ForceNonOpaqueInstanceFlag = 0x8u;

	public static D3D12RayTracingInstanceData Create(
		in RayTracingInstanceDescription instance,
		ulong accelerationStructureAddress)
	{
		var transform = instance.Transform;
		return new D3D12RayTracingInstanceData
		{
			// D3D12 stores the affine transform as a row-major 3x4 matrix; Matrix4x4
			// uses row-vector transforms, so transpose its 3x4 affine portion here.
			M11 = transform.M11, M12 = transform.M21, M13 = transform.M31, M14 = transform.M41,
			M21 = transform.M12, M22 = transform.M22, M23 = transform.M32, M24 = transform.M42,
			M31 = transform.M13, M32 = transform.M23, M33 = transform.M33, M34 = transform.M43,
			InstanceIdAndMask = (instance.InstanceIndex & 0x00FF_FFFFu) |
				((instance.Active ? instance.Mask : 0u) & 0xFFu) << 24,
			// The hit group contribution occupies the low 24 bits and the instance flags the high 8.
			InstanceContributionAndFlags = (instance.Opaque ? 0u : ForceNonOpaqueInstanceFlag) << 24,
			AccelerationStructure = accelerationStructureAddress
		};
	}
}

internal static class D3D12RayTracingGeometryValidation
{
	public static void Validate(
		in BottomLevelAccelerationStructureDescriptor descriptor,
		D3D12Buffer vertexBuffer,
		D3D12Buffer indexBuffer)
	{
		var vertexBytes = checked((ulong)descriptor.VertexCount * descriptor.VertexStrideBytes);
		var indexBytes = checked((ulong)descriptor.IndexCount * sizeof(uint));
		if (descriptor.VertexBufferOffsetBytes > vertexBuffer.SizeInBytes ||
			vertexBytes > vertexBuffer.SizeInBytes - descriptor.VertexBufferOffsetBytes)
		{
			throw new InvalidOperationException(
				$"DXR BLAS vertex range is outside its buffer: offset={descriptor.VertexBufferOffsetBytes}, " +
				$"bytes={vertexBytes}, bufferSize={vertexBuffer.SizeInBytes}.");
		}
		if (descriptor.IndexBufferOffsetBytes > indexBuffer.SizeInBytes ||
			indexBytes > indexBuffer.SizeInBytes - descriptor.IndexBufferOffsetBytes)
		{
			throw new InvalidOperationException(
				$"DXR BLAS index range is outside its buffer: offset={descriptor.IndexBufferOffsetBytes}, " +
				$"bytes={indexBytes}, bufferSize={indexBuffer.SizeInBytes}.");
		}
	}
}

internal sealed unsafe class D3D12BottomLevelAccelerationStructure : IGfxBottomLevelAccelerationStructure, IDisposable
{
	private readonly Lock _sync = new();
	// Read without the lock when instance descriptions are written; swapped under it. Null until the first build.
	private volatile D3D12BufferAllocation? _result;
	// Counts builds, so a compacted size read back for an earlier build is not taken for the latest one.
	private int _buildGeneration;
	private ulong _compactedSizeInBytes;
	private bool _isCompacted;
	private bool _isDisposed;

	/// <param name="resultMaxSizeInBytes">
	/// How much memory a build writes the structure into. It is taken when the structure is first built, not when it
	/// is created: structures are compacted in the order they are built, so the blocks they leave then empty one after
	/// another, while a scene creates many structures long before it can build them.
	/// </param>
	/// <param name="scratchSizeInBytes">
	/// How much memory a build works in. Builds take it from their command list's scratch rather than keeping their
	/// own, which for a large scene came to over a gigabyte held only for rebuilds.
	/// </param>
	public D3D12BottomLevelAccelerationStructure(
		in BottomLevelAccelerationStructureDescriptor descriptor,
		ulong resultMaxSizeInBytes,
		ulong scratchSizeInBytes,
		ulong updateScratchSizeInBytes = 0)
	{
		Descriptor = descriptor;
		ResultMaxSizeInBytes = resultMaxSizeInBytes;
		ScratchSizeInBytes = scratchSizeInBytes;
		UpdateScratchSizeInBytes = updateScratchSizeInBytes;
	}

	public BottomLevelAccelerationStructureDescriptor Descriptor { get; }
	public string? Name => null;

	/// <summary>
	/// Where the structure is now, null before its first build: compacting it or building it again after that moves it.
	/// </summary>
	public D3D12BufferAllocation? Result => _result;

	/// <summary>The size a build needs, which a compacted structure is given back when it is built again.</summary>
	public ulong ResultMaxSizeInBytes { get; }
	public ulong ScratchSizeInBytes { get; }

	/// <summary>How much memory a refit works in; 0 for a structure not built with AllowUpdate.</summary>
	public ulong UpdateScratchSizeInBytes { get; }

	/// <summary>Whether a build has been recorded, so that there is a tree for a refit to update.</summary>
	public bool IsBuilt => Volatile.Read(ref _buildGeneration) > 0;

	public AccelerationStructureCompactionState CompactionState
	{
		get
		{
			lock (_sync)
			{
				if (_isDisposed || Descriptor.AllowCompaction == false)
				{
					return AccelerationStructureCompactionState.NotCompactable;
				}

				if (_isCompacted)
				{
					return AccelerationStructureCompactionState.Compacted;
				}

				return _compactedSizeInBytes == 0
					? AccelerationStructureCompactionState.Pending
					: AccelerationStructureCompactionState.Ready;
			}
		}
	}

	public ulong CompactedSizeInBytes
	{
		get
		{
			lock (_sync)
			{
				return _isDisposed || _isCompacted ? 0 : _compactedSizeInBytes;
			}
		}
	}

	/// <summary>
	/// Starts a build. A compactable structure is built into new memory of its full size each time, and its old memory
	/// is returned for the caller to free once the GPU is done with it: a compacted structure is too small to be built
	/// into, and one rebuilt where it was would keep the block it was first built in from being freed after the rest
	/// of the block has been compacted.
	/// </summary>
	/// <returns>The build's generation, which names the compacted size the build reports.</returns>
	public int BeginBuild(Func<ulong, D3D12BufferAllocation> allocate, out D3D12BufferAllocation? replaced)
	{
		lock (_sync)
		{
			ObjectDisposedException.ThrowIf(_isDisposed, this);
			replaced = null;
			if (_result is null)
			{
				_result = allocate(ResultMaxSizeInBytes);
			}
			else if (_isCompacted || Descriptor.AllowCompaction)
			{
				replaced = _result;
				_result = allocate(ResultMaxSizeInBytes);
				_isCompacted = false;
			}

			_compactedSizeInBytes = 0;
			return ++_buildGeneration;
		}
	}

	/// <summary>
	/// The structure's memory, taken now if it has never been built, for a TLAS that names a structure before its
	/// first build.
	/// </summary>
	public D3D12BufferAllocation GetOrAllocateResult(Func<ulong, D3D12BufferAllocation> allocate)
	{
		var result = _result;
		if (result is not null)
		{
			return result;
		}

		lock (_sync)
		{
			ObjectDisposedException.ThrowIf(_isDisposed, this);
			return _result ??= allocate(ResultMaxSizeInBytes);
		}
	}

	/// <summary>Takes the compacted size a finished build reported, unless the structure was built again since.</summary>
	public void SetCompactedSize(int buildGeneration, ulong sizeInBytes)
	{
		lock (_sync)
		{
			if (_isDisposed || _isCompacted || buildGeneration != _buildGeneration)
			{
				return;
			}

			// One the build reports as no smaller is still copied, so that it leaves the block it was built in.
			if (_result is null || sizeInBytes == 0)
			{
				_isCompacted = true;
				return;
			}

			_compactedSizeInBytes = sizeInBytes;
		}
	}

	/// <summary>
	/// Moves a Ready structure into compacted memory: the caller records the copy from <paramref name="source"/> to
	/// <paramref name="destination"/>, which the structure now names, and frees the source once the GPU is done with it.
	/// </summary>
	public bool TryBeginCompaction(
		Func<ulong, D3D12BufferAllocation> allocate,
		out D3D12BufferAllocation source,
		out D3D12BufferAllocation destination)
	{
		lock (_sync)
		{
			source = null!;
			destination = null!;
			if (_isDisposed || _isCompacted || _compactedSizeInBytes == 0 || _result is null)
			{
				return false;
			}

			source = _result;

			destination = allocate(_compactedSizeInBytes);
			_result = destination;
			_isCompacted = true;
			_compactedSizeInBytes = 0;
			return true;
		}
	}

	/// <summary>Frees the structure's memory. Call it only once the GPU no longer uses the structure.</summary>
	public void Dispose()
	{
		lock (_sync)
		{
			if (_isDisposed)
			{
				return;
			}

			_isDisposed = true;
			_result?.Free();
		}
	}
}

internal sealed unsafe class D3D12TopLevelAccelerationStructure : IGfxTopLevelAccelerationStructure, IDisposable
{
	public D3D12TopLevelAccelerationStructure(
		in TopLevelAccelerationStructureDescriptor descriptor,
		ComPtr<ID3D12Resource> result,
		ComPtr<ID3D12Resource> scratch)
	{
		Descriptor = descriptor;
		Result = result;
		Scratch = scratch;
	}

	public TopLevelAccelerationStructureDescriptor Descriptor { get; }
	public string? Name => null;
	public ComPtr<ID3D12Resource> Result { get; private set; }
	public ComPtr<ID3D12Resource> Scratch { get; private set; }
	internal ResourceStates ResultState { get; set; } = ResourceStates.RaytracingAccelerationStructure;
	internal ResourceStates ScratchState { get; set; } = ResourceStates.Common;

	/// <summary>The flags of every build; its prebuild sizes, which cover an update too, use the same.</summary>
	internal const RaytracingAccelerationStructureBuildFlags BuildFlags =
		RaytracingAccelerationStructureBuildFlags.PreferFastTrace | RaytracingAccelerationStructureBuildFlags.AllowUpdate;

	/// <summary>
	/// How many updates in a row may follow a build before the next is a build again, which a tree updated as its
	/// instances move fits less and less well.
	/// </summary>
	internal const int MaxUpdatesBetweenBuilds = 120;

	/// <summary>Whether the structure has been built, so that an update has a tree to start from.</summary>
	internal bool IsBuilt { get; set; }

	/// <summary>Updates since the last build.</summary>
	internal int UpdatesSinceBuild { get; set; }

	/// <summary>What an update may not change of each instance the structure was last built or updated from.</summary>
	internal InstanceIdentity[] BuiltInstances { get; set; } = [];

	internal uint BuiltInstanceCount { get; set; }

	internal readonly record struct InstanceIdentity(
		ulong AccelerationStructure,
		uint InstanceIdAndMask,
		uint InstanceContributionAndFlags);

	public void Dispose()
	{
		Scratch.Dispose();
		Result.Dispose();
	}
}
