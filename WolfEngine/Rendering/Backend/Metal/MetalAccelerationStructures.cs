using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpMetal.Foundation;
using SharpMetal.Metal;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Backend.Metal;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct MetalAccelerationStructureInstanceDescriptorData
{
	public float Column0X;
	public float Column0Y;
	public float Column0Z;
	public float Column1X;
	public float Column1Y;
	public float Column1Z;
	public float Column2X;
	public float Column2Y;
	public float Column2Z;
	public float Column3X;
	public float Column3Y;
	public float Column3Z;
	public uint Options;
	public uint Mask;
	public uint IntersectionFunctionTableOffset;
	public uint AccelerationStructureIndex;
}

[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
internal sealed class MetalBottomLevelAccelerationStructure : IGfxBottomLevelAccelerationStructure, IDisposable
{
	public MTLPrimitiveAccelerationStructureDescriptor MetalDescriptor;

	public MetalBottomLevelAccelerationStructure(
		string? name,
		in BottomLevelAccelerationStructureDescriptor descriptor,
		MTLPrimitiveAccelerationStructureDescriptor metalDescriptor,
		MTLAccelerationStructure accelerationStructure,
		MTLBuffer scratchBuffer,
		MTLFence buildFence)
	{
		Name = name;
		Descriptor = descriptor;
		MetalDescriptor = metalDescriptor;
		AccelerationStructure = accelerationStructure;
		ScratchBuffer = scratchBuffer;
		BuildFence = buildFence;
		GpuMemoryCensus.Track(this, "BLAS", accelerationStructure.NativePtr, name);
		GpuMemoryCensus.Track(this, "BLAS scratch", scratchBuffer.NativePtr, name);
	}

	public string? Name { get; }

	public BottomLevelAccelerationStructureDescriptor Descriptor { get; }

	public MTLAccelerationStructure AccelerationStructure { get; }

	public MTLBuffer ScratchBuffer { get; }

	public MTLFence BuildFence { get; }

	/// <summary>How many more TLAS builds wait for this one's last build: those that could overlap it on the GPU.</summary>
	public int PendingFenceWaits { get; set; }

	/// <summary>The last TLAS build that used this structure.</summary>
	public ulong LastTopLevelBuild { get; set; }

	/// <summary>This structure's place among the ones <see cref="LastTopLevelBuild"/> used.</summary>
	public uint TopLevelIndex { get; set; }

	public void Dispose()
	{
		GpuMemoryCensus.Untrack(this);
		if (BuildFence.NativePtr != IntPtr.Zero)
		{
			BuildFence.Dispose();
		}

		if (ScratchBuffer.NativePtr != IntPtr.Zero)
		{
			ScratchBuffer.Dispose();
		}

		if (AccelerationStructure.NativePtr != IntPtr.Zero)
		{
			AccelerationStructure.Dispose();
		}

		if (MetalDescriptor.NativePtr != IntPtr.Zero)
		{
			MetalDescriptor.Dispose();
		}
	}
}

[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
internal sealed class MetalTopLevelAccelerationStructure : IGfxTopLevelAccelerationStructure, IDisposable
{
	public MTLInstanceAccelerationStructureDescriptor MetalDescriptor;
	public NSArray InstancedAccelerationStructures;

	/// <summary>The bottom-level structures the instances use, each once: what <see cref="InstancedAccelerationStructures"/> holds.</summary>
	public IntPtr[] ReferencedAccelerationStructures = [];

	public int ReferencedAccelerationStructureCount;

	private readonly MTLBuffer[] _instanceDescriptorBuffers;
	private int _instanceDescriptorBufferIndex;

	public MetalTopLevelAccelerationStructure(
		string? name,
		in TopLevelAccelerationStructureDescriptor descriptor,
		MTLInstanceAccelerationStructureDescriptor metalDescriptor,
		MTLAccelerationStructure accelerationStructure,
		MTLBuffer[] instanceDescriptorBuffers,
		MTLBuffer scratchBuffer,
		MTLFence buildFence)
	{
		Name = name;
		Descriptor = descriptor;
		MetalDescriptor = metalDescriptor;
		AccelerationStructure = accelerationStructure;
		_instanceDescriptorBuffers = instanceDescriptorBuffers;
		ScratchBuffer = scratchBuffer;
		BuildFence = buildFence;
		GpuMemoryCensus.Track(this, "TLAS", accelerationStructure.NativePtr, name);
		foreach (var instanceDescriptorBuffer in instanceDescriptorBuffers)
		{
			GpuMemoryCensus.Track(this, "TLAS instances", instanceDescriptorBuffer.NativePtr, name);
		}

		GpuMemoryCensus.Track(this, "TLAS scratch", scratchBuffer.NativePtr, name);
	}

	public string? Name { get; }

	public TopLevelAccelerationStructureDescriptor Descriptor { get; }

	public MTLAccelerationStructure AccelerationStructure { get; }

	public MTLBuffer ScratchBuffer { get; }

	public MTLFence BuildFence { get; }

	/// <summary>
	/// The buffer for the next build's instances. There is one per frame in flight, so writing it doesn't change the
	/// instances of a build the GPU hasn't finished.
	/// </summary>
	public MTLBuffer NextInstanceDescriptorBuffer()
	{
		_instanceDescriptorBufferIndex = (_instanceDescriptorBufferIndex + 1) % _instanceDescriptorBuffers.Length;

		return _instanceDescriptorBuffers[_instanceDescriptorBufferIndex];
	}

	public void Dispose()
	{
		GpuMemoryCensus.Untrack(this);
		if (BuildFence.NativePtr != IntPtr.Zero)
		{
			BuildFence.Dispose();
		}

		if (ScratchBuffer.NativePtr != IntPtr.Zero)
		{
			ScratchBuffer.Dispose();
		}

		foreach (var instanceDescriptorBuffer in _instanceDescriptorBuffers)
		{
			instanceDescriptorBuffer.Dispose();
		}

		if (InstancedAccelerationStructures.NativePtr != IntPtr.Zero)
		{
			InstancedAccelerationStructures.Dispose();
		}

		if (AccelerationStructure.NativePtr != IntPtr.Zero)
		{
			AccelerationStructure.Dispose();
		}

		if (MetalDescriptor.NativePtr != IntPtr.Zero)
		{
			MetalDescriptor.Dispose();
		}
	}
}
