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
	/// <param name="result">
	/// Where the structure is built, in a block that stays in the acceleration-structure state.
	/// </param>
	/// <param name="scratch">
	/// Memory the build works in, kept for rebuilds, in a block that stays in COMMON and is promoted to unordered
	/// access by each build.
	/// </param>
	public D3D12BottomLevelAccelerationStructure(
		in BottomLevelAccelerationStructureDescriptor descriptor,
		D3D12BufferAllocation result,
		D3D12BufferAllocation scratch)
	{
		Descriptor = descriptor;
		Result = result;
		Scratch = scratch;
	}

	public BottomLevelAccelerationStructureDescriptor Descriptor { get; }
	public string? Name => null;
	public D3D12BufferAllocation Result { get; }
	public D3D12BufferAllocation Scratch { get; }

	/// <summary>Frees the structure's memory. Call it only once the GPU no longer uses the structure.</summary>
	public void Dispose()
	{
		Scratch.Free();
		Result.Free();
	}
}

internal sealed unsafe class D3D12TopLevelAccelerationStructure : IGfxTopLevelAccelerationStructure, IDisposable
{
	public D3D12TopLevelAccelerationStructure(
		in TopLevelAccelerationStructureDescriptor descriptor,
		ComPtr<ID3D12Resource> result,
		ComPtr<ID3D12Resource> scratch,
		ComPtr<ID3D12Resource> instanceDescriptions)
	{
		Descriptor = descriptor;
		Result = result;
		Scratch = scratch;
		InstanceDescriptions = instanceDescriptions;
	}

	public TopLevelAccelerationStructureDescriptor Descriptor { get; }
	public string? Name => null;
	public ComPtr<ID3D12Resource> Result { get; private set; }
	public ComPtr<ID3D12Resource> Scratch { get; private set; }
	public ComPtr<ID3D12Resource> InstanceDescriptions { get; private set; }
	internal ResourceStates ResultState { get; set; } = ResourceStates.RaytracingAccelerationStructure;
	internal ResourceStates ScratchState { get; set; } = ResourceStates.Common;

	public void Dispose()
	{
		InstanceDescriptions.Dispose();
		Scratch.Dispose();
		Result.Dispose();
	}
}
