using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpMetal.Foundation;
using SharpMetal.Metal;
using SharpMetal.ObjectiveCCore;
using SharpMetal.QuartzCore;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Platform;
using WolfEngine.Profiling;

namespace WolfEngine.Rendering.Backend.Metal;

[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
internal sealed unsafe class MetalCommandList : IGfxCommandList, IDisposable
{
	private readonly MTLCommandQueue _queue;
	private readonly MetalDescriptorTable _descriptorTable;
	private readonly MetalIndirectCompactionKernel _indirectCompactionKernel;
	private readonly MTLCommandBuffer _commandBuffer;
	private MTLRenderCommandEncoder _renderEncoder;
	private MTLComputeCommandEncoder _computeEncoder;
	// The TLAS whose structures _computeEncoder has been told it uses.
	private MetalTopLevelAccelerationStructure? _computeEncoderTopLevel;
	private readonly List<MTLFence> _fencesToWaitFor = new();
	// Counts TLAS builds of every command list, so structures can tell the builds apart.
	private static ulong _topLevelBuildCount;
	private static readonly Selector InitWithObjectsSelector = new("initWithObjects:count:");
	private static readonly Selector UseResourcesSelector = new("useResources:count:usage:");
	private MTLDispatchType _computeEncoderDispatchType;
	private CAMetalDrawable _presentDrawable;
	private PassTargets _currentTargets;
	private bool _hasTargets;
	private Viewport _viewport;
	private readonly MTLClearColor[] _clearColors = new MTLClearColor[8];
	private readonly bool[] _clearColorSet = new bool[8];
	private bool _clearDepthSet;
	private double _clearDepth = 1.0;
	private MTLPrimitiveType _primitiveType = MTLPrimitiveType.Triangle;
	private MTLBuffer _indexBuffer;
	private MTLIndexType _indexType;
	private nuint _indexOffset;
	private MetalPipeline? _currentGraphicsPipeline;
	private MetalPipeline? _currentComputePipeline;
	private bool _bindlessBuffersSetRender;
	private bool _bindlessBuffersSetCompute;
	private uint _lastBindlessVersionRender = uint.MaxValue;
	private uint _lastBindlessVersionCompute = uint.MaxValue;
	private readonly List<MTLBuffer> _indirectReferencedBuffers = new();
	private readonly HashSet<nint> _indirectReferencedPointers = new();
	private bool _disposed;
	private bool _committed;
	private bool _usesBindlessTextures;
	private MetalGpuProfilerBackend? _gpuProfiler;
	private readonly List<GpuPassCaptureRange> _gpuPassCaptures = new();
	private readonly List<MetalGpuProfilerBackend.TimestampBlock> _gpuTimestampBlocks = new();
	private readonly List<GpuTimestampScope> _gpuTimestampScopes = new();
	private bool _gpuProfilingFailed;
	private ulong _gpuFrameIndex;
    private readonly List<string> _eventNames = new();

	public MetalCommandList(
		MTLCommandQueue queue,
		MetalDescriptorTable descriptorTable,
		MetalIndirectCompactionKernel indirectCompactionKernel)
	{
		_queue = queue;
		_descriptorTable = descriptorTable;
		_indirectCompactionKernel = indirectCompactionKernel;
		_commandBuffer = _queue.CommandBuffer();
		TakeOwnership(_commandBuffer.NativePtr);
	}

	public GraphicsBackendKind BackendKind => GraphicsBackendKind.Metal;

	public void BeginEvent(string name)
	{
		ThrowIfDisposed();
		EndActiveEncoders();
        _eventNames.Add(name);
	}

	public void EndEvent()
	{
		ThrowIfDisposed();
        EndActiveEncoders();
        if (_eventNames.Count > 0) _eventNames.RemoveAt(_eventNames.Count - 1);
	}

	public void BeginPass(in PassTargets targets, in Viewport viewport)
	{
		_currentTargets = targets;
		_viewport = new Viewport(viewport.X, viewport.Y, viewport.Width, viewport.Height, viewport.MinDepth, viewport.MaxDepth);
		_hasTargets = true;
		Array.Clear(_clearColorSet, 0, _clearColorSet.Length);
		_clearDepthSet = false;
		_currentGraphicsPipeline = null;
		_bindlessBuffersSetRender = false;
		_lastBindlessVersionRender = uint.MaxValue;
	}

	public void EndPass()
	{
		ThrowIfDisposed();
		if (_renderEncoder.NativePtr != IntPtr.Zero)
		{
			_renderEncoder.EndEncoding();
			_renderEncoder.Dispose();
			_renderEncoder = default;
		}

		_currentGraphicsPipeline = null;
		_bindlessBuffersSetRender = false;
		_lastBindlessVersionRender = uint.MaxValue;
		_hasTargets = false;
	}

	public void BindPipeline(IGfxPipeline pipeline)
	{
		ThrowIfDisposed();
		if (pipeline is not MetalPipeline metalPipeline)
		{
			throw new InvalidOperationException("Pipeline was not created by the Metal backend.");
		}

		if (metalPipeline.Kind == PassKind.Compute)
		{
			EnsureComputeEncoder();
			if (ReferenceEquals(_currentComputePipeline, metalPipeline) == false)
			{
				_descriptorTable.SetArgumentEncoders(metalPipeline.TextureEncoder, metalPipeline.RWTextureEncoder, metalPipeline.SamplerEncoder);
				_bindlessBuffersSetCompute = false;
				_currentComputePipeline = metalPipeline;
				if (metalPipeline.ComputePipelineState.NativePtr == IntPtr.Zero)
				{
					throw new InvalidOperationException("Compute pipeline state was null.");
				}

				_computeEncoder.SetComputePipelineState(metalPipeline.ComputePipelineState);
			}

			ApplyBindlessToComputeEncoder();
			return;
		}

		EnsureRenderEncoder();
		if (ReferenceEquals(_currentGraphicsPipeline, metalPipeline) == false)
		{
			_descriptorTable.SetArgumentEncoders(metalPipeline.TextureEncoder, metalPipeline.RWTextureEncoder, metalPipeline.SamplerEncoder);
			_bindlessBuffersSetRender = false;
			_currentGraphicsPipeline = metalPipeline;
			if (metalPipeline.RenderPipelineState.NativePtr == IntPtr.Zero)
			{
				throw new InvalidOperationException("Render pipeline state was null.");
			}

			_renderEncoder.SetRenderPipelineState(metalPipeline.RenderPipelineState);
			if (metalPipeline.DepthStencilState.NativePtr != IntPtr.Zero)
			{
				_renderEncoder.SetDepthStencilState(metalPipeline.DepthStencilState);
			}

			_renderEncoder.SetCullMode(metalPipeline.RenderState.CullMode switch
			{
				CullMode.None => MTLCullMode.None,
				CullMode.Front => MTLCullMode.Front,
				CullMode.Back => MTLCullMode.Back,
				_ => MTLCullMode.None
			});
			var winding = (metalPipeline.Key.Layout == GraphicsLayoutKind.Skybox) ^ metalPipeline.RenderState.ReverseWinding
				? MTLWinding.CounterClockwise
				: MTLWinding.Clockwise;
			_renderEncoder.SetFrontFacingWinding(winding);
		}

		ApplyBindlessToRenderEncoder();
	}

	internal void AttachGpuProfiler(MetalGpuProfilerBackend profiler, GpuProfilePassCapture passCapture)
	{
		CloseGpuPassCapture();
		if (_gpuProfiler is not null && ReferenceEquals(_gpuProfiler, profiler) == false)
		{
			throw new InvalidOperationException("A command list cannot use multiple GPU profiler backends.");
		}
		if (_gpuPassCaptures.Count > 0 && _gpuFrameIndex != passCapture.FrameIndex)
		{
			throw new InvalidOperationException("A command list cannot capture passes from multiple frames.");
		}
		_gpuProfiler = profiler;
		_gpuFrameIndex = passCapture.FrameIndex;
		_gpuPassCaptures.Add(new(passCapture, _gpuTimestampScopes.Count, -1));
	}

	internal void CompleteGpuProfiling()
	{
		if (_gpuProfiler is null || _gpuPassCaptures.Count == 0)
		{
			return;
		}

		CloseGpuPassCapture();
		try
		{
			if (_gpuProfilingFailed)
			{
				CompleteAllGpuPassCapturesEmpty();
			}
			else
			{
				for (var captureIndex = 0; captureIndex < _gpuPassCaptures.Count; captureIndex++)
				{
					var range = _gpuPassCaptures[captureIndex];
					var scopeCount = range.ScopeEndExclusive - range.ScopeStart;
					if (scopeCount == 0)
					{
						range.Capture.Complete(Array.Empty<GpuProfileScope>());
						continue;
					}

					var scopes = new List<GpuProfileScope>(scopeCount);
					for (var scopeIndex = range.ScopeStart; scopeIndex < range.ScopeEndExclusive; scopeIndex++)
					{
						var scope = _gpuTimestampScopes[scopeIndex];
						var values = scope.Block.ReadPair(scope.StartIndex, scope.EndIndex);
						scopes.Add(GpuProfileScope.FromTimestamps(
							scope.Name,
							values.Start,
							values.End,
							1_000_000_000)); // Metal timestamp counters are in nanoseconds.
					}
					range.Capture.Complete(scopes);
				}
			}
		}
		catch (Exception exception)
		{
			_gpuProfiler.ReportFailure(exception);
			CompleteAllGpuPassCapturesEmpty();
		}
		finally
		{
			_gpuProfiler.ReleaseBlocks(_gpuTimestampBlocks);
			_gpuTimestampScopes.Clear();
			_gpuPassCaptures.Clear();
			_gpuProfiler = null;
		}
	}

	private void CloseGpuPassCapture()
	{
		if (_gpuPassCaptures.Count == 0 || _gpuPassCaptures[^1].ScopeEndExclusive >= 0)
		{
			return;
		}

		var range = _gpuPassCaptures[^1];
		_gpuPassCaptures[^1] = range with { ScopeEndExclusive = _gpuTimestampScopes.Count };
	}

	private void CompleteAllGpuPassCapturesEmpty()
	{
		for (var i = 0; i < _gpuPassCaptures.Count; i++)
		{
			_gpuPassCaptures[i].Capture.Complete(Array.Empty<GpuProfileScope>());
		}
	}

	private void ConfigureRenderStageProfiling(MTLRenderPassDescriptor descriptor)
	{
		if (_gpuProfiler is null || _gpuProfilingFailed)
		{
			return;
		}

		try
		{
			var reservation = ReserveGpuTimestampSamples(4);
			var block = reservation.Block;
			var vertexStart = reservation.StartIndex;
			var vertexEnd = vertexStart + 1;
			var fragmentStart = vertexStart + 2;
			var fragmentEnd = vertexStart + 3;
			var attachment = descriptor.SampleBufferAttachments.Object(0);
			attachment.SampleBuffer = block.SampleBuffer;
			attachment.StartOfVertexSampleIndex = vertexStart;
			attachment.EndOfVertexSampleIndex = vertexEnd;
			attachment.StartOfFragmentSampleIndex = fragmentStart;
			attachment.EndOfFragmentSampleIndex = fragmentEnd;
			_gpuTimestampScopes.Add(new GpuTimestampScope("Vertex stage", block, vertexStart, vertexEnd));
			_gpuTimestampScopes.Add(new GpuTimestampScope("Fragment stage", block, fragmentStart, fragmentEnd));
		}
		catch (Exception exception)
		{
			_gpuProfiler.ReportFailure(exception);
			_gpuProfilingFailed = true;
		}
	}

	private void ConfigureComputeStageProfiling(MTLComputePassDescriptor descriptor)
	{
		if (_gpuProfiler is null || _gpuProfilingFailed)
		{
			return;
		}

		try
		{
			var reservation = ReserveGpuTimestampSamples(2);
			var block = reservation.Block;
			var start = reservation.StartIndex;
			var end = start + 1;
			var attachment = descriptor.SampleBufferAttachments.Object(0);
			attachment.SampleBuffer = block.SampleBuffer;
			attachment.StartOfEncoderSampleIndex = start;
			attachment.EndOfEncoderSampleIndex = end;
			_gpuTimestampScopes.Add(new GpuTimestampScope(_eventNames.Count > 1 ? _eventNames[^1] : "Compute stage", block, start, end));
		}
		catch (Exception exception)
		{
			_gpuProfiler.ReportFailure(exception);
			_gpuProfilingFailed = true;
		}
	}

	private MetalGpuProfilerBackend.SampleReservation ReserveGpuTimestampSamples(ulong requiredSamples)
	{
		var reservation = _gpuProfiler!.ReserveSamples(_gpuFrameIndex, requiredSamples);
		if (!_gpuTimestampBlocks.Contains(reservation.Block))
		{
			_gpuProfiler.RetainBlock(reservation.Block);
			_gpuTimestampBlocks.Add(reservation.Block);
		}
		return reservation;
	}

	private readonly record struct GpuTimestampScope(
		string Name,
		MetalGpuProfilerBackend.TimestampBlock Block,
		ulong StartIndex,
		ulong EndIndex);

	private readonly record struct GpuPassCaptureRange(
		GpuProfilePassCapture Capture,
		int ScopeStart,
		int ScopeEndExclusive);

	public void SetPrimitiveTopology(PrimitiveTopology topology)
	{
		ThrowIfDisposed();
		_primitiveType = topology switch
		{
			PrimitiveTopology.TriangleList => MTLPrimitiveType.Triangle,
			PrimitiveTopology.TriangleStrip => MTLPrimitiveType.TriangleStrip,
			PrimitiveTopology.LineList => MTLPrimitiveType.Line,
			PrimitiveTopology.LineStrip => MTLPrimitiveType.LineStrip,
			PrimitiveTopology.PointList => MTLPrimitiveType.Point,
			_ => MTLPrimitiveType.Triangle
		};
	}

	public void SetScissorRect(in RectInt rect)
	{
		ThrowIfDisposed();
		EnsureRenderEncoder();
		var maxWidth = Math.Max(0, (int)_viewport.Width);
		var maxHeight = Math.Max(0, (int)_viewport.Height);
		var x = Math.Clamp(rect.X, 0, maxWidth);
		var y = Math.Clamp(rect.Y, 0, maxHeight);
		var width = Math.Max(0, Math.Min(rect.Width, maxWidth - x));
		var height = Math.Max(0, Math.Min(rect.Height, maxHeight - y));
		var scissor = new MTLScissorRect
		{
			x = (nuint)x,
			y = (nuint)y,
			width = (nuint)width,
			height = (nuint)height
		};
		_renderEncoder.SetScissorRect(scissor);
	}

	public void ClearColorAttachment(uint index, ColorRGBA color)
	{
		ThrowIfDisposed();
		if (index >= _clearColors.Length)
		{
			return;
		}

		_clearColors[index] = new MTLClearColor
		{
			red = color.R,
			green = color.G,
			blue = color.B,
			alpha = color.A
		};
		_clearColorSet[index] = true;
	}

	public void ClearDepthStencil(float depth)
	{
		ThrowIfDisposed();
		_clearDepth = depth;
		_clearDepthSet = true;
	}

	public void BindGraphicsDescriptorSet(uint slot, IGfxDescriptorSet descriptorSet)
	{
		throw new NotSupportedException("Descriptor sets are not supported in the Metal backend.");
	}

	public void BindComputeDescriptorSet(uint slot, IGfxDescriptorSet descriptorSet)
	{
		throw new NotSupportedException("Descriptor sets are not supported in the Metal backend.");
	}

	public void SetBindlessTable(IGfxDescriptorTable table)
	{
		ThrowIfDisposed();
		if (table is not MetalDescriptorTable)
		{
			throw new InvalidOperationException("Bindless table was not created by the Metal backend.");
		}
	}

	public void BindConstantBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0)
	{
		ThrowIfDisposed();
		if (buffer is not MetalBuffer metalBuffer)
		{
			throw new InvalidOperationException("Buffer was not created by the Metal backend.");
		}

		EnsureRenderEncoder();
		_renderEncoder.SetVertexBuffer(metalBuffer.Buffer, (nuint)offset, slot);
		_renderEncoder.SetFragmentBuffer(metalBuffer.Buffer, (nuint)offset, slot);
	}

	// Metal copies inline constants with setBytes, which aborts the process above this size instead of failing the call.
	private const int MaxInlineConstantBytes = 4096;

	private static void ThrowIfInlineConstantsTooLarge(uint slot, int length)
	{
		if (length <= MaxInlineConstantBytes) return;

		throw new ArgumentOutOfRangeException(
			nameof(length),
			$"Constants for buffer slot {slot} are {length} bytes; Metal accepts at most {MaxInlineConstantBytes} bytes of inline constants. Bind a constant buffer instead.");
	}

	public void SetGraphicsConstants(uint slot, ReadOnlySpan<byte> data)
	{
		ThrowIfDisposed();
		if (data.IsEmpty)
		{
			return;
		}

		ThrowIfInlineConstantsTooLarge(slot, data.Length);

		EnsureRenderEncoder();
		fixed (byte* dataPtr = data)
		{
			_renderEncoder.SetVertexBytes((IntPtr)dataPtr, (nuint)data.Length, slot);
			_renderEncoder.SetFragmentBytes((IntPtr)dataPtr, (nuint)data.Length, slot);
		}
	}

	public void SetComputeConstants(uint slot, ReadOnlySpan<byte> data)
	{
		ThrowIfDisposed();
		if (data.IsEmpty)
		{
			return;
		}

		ThrowIfInlineConstantsTooLarge(slot, data.Length);

		EnsureComputeEncoder();
		fixed (byte* dataPtr = data)
		{
			_computeEncoder.SetBytes((IntPtr)dataPtr, (nuint)data.Length, slot);
		}
	}

	public void SetComputeBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0)
	{
		ThrowIfDisposed();
		if (buffer is not MetalBuffer metalBuffer)
		{
			throw new InvalidOperationException("Buffer was not created by the Metal backend.");
		}

		EnsureComputeEncoder();
		_computeEncoder.SetBuffer(metalBuffer.Buffer, (nuint)offset, slot);
	}

	public void SetComputeReadOnlyBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0)
	{
		SetComputeBuffer(slot, buffer, offset);
	}

	public void PushConstants<T>(in T data) where T : unmanaged
	{
		Span<T> payload = stackalloc T[1];
		payload[0] = data;
		SetGraphicsConstants(0, MemoryMarshal.AsBytes(payload));
	}

	public void SetVertexBuffer(in VertexBufferView vertexBuffer)
	{
		ThrowIfDisposed();
		EnsureRenderEncoder();
		if (vertexBuffer.Buffer is not MetalBuffer metalBuffer)
		{
			throw new InvalidOperationException("Vertex buffer was not created by the Metal backend.");
		}

		_renderEncoder!.SetVertexBuffer(metalBuffer.Buffer, (nuint)vertexBuffer.Offset, 0);
	}

	public void SetVertexBuffers(ReadOnlySpan<VertexBufferView> vertexBuffers)
	{
		ThrowIfDisposed();
		EnsureRenderEncoder();
		for (var i = 0; i < vertexBuffers.Length; i++)
		{
			var view = vertexBuffers[i];
			if (view.Buffer is not MetalBuffer metalBuffer)
			{
				throw new InvalidOperationException("Vertex buffer was not created by the Metal backend.");
			}

			_renderEncoder!.SetVertexBuffer(metalBuffer.Buffer, (nuint)view.Offset, (uint)i);
		}
	}

	public void SetIndexBuffer(in IndexBufferView indexBuffer)
	{
		ThrowIfDisposed();
		if (indexBuffer.Buffer is not MetalBuffer metalBuffer)
		{
			throw new InvalidOperationException("Index buffer was not created by the Metal backend.");
		}

		_indexBuffer = metalBuffer.Buffer;
		_indexOffset = (nuint)indexBuffer.Offset;
		_indexType = indexBuffer.Format == IndexFormat.UInt16 ? MTLIndexType.UInt16 : MTLIndexType.UInt32;
	}

	public void Draw(in DrawArguments arguments)
	{
		ThrowIfDisposed();
		if (_indexBuffer.NativePtr == IntPtr.Zero)
		{
			throw new InvalidOperationException("Index buffer was not bound.");
		}

		EnsureRenderEncoder();
		var indexSize = _indexType == MTLIndexType.UInt16 ? 2u : 4u;
		var startOffset = (nuint)(arguments.StartIndex * indexSize);
		_renderEncoder.DrawIndexedPrimitives(
			_primitiveType,
			arguments.IndexCount,
			_indexType,
			_indexBuffer,
			_indexOffset + startOffset,
			arguments.InstanceCount,
			arguments.BaseVertex,
			arguments.StartInstance);
	}

	public void DrawIndexedIndirect(in IndexBufferView indexBuffer, IGfxBuffer indirectArgsBuffer, ulong indirectArgsOffset)
	{
		ThrowIfDisposed();
		if (indexBuffer.Buffer is not MetalBuffer metalIndexBuffer)
		{
			throw new InvalidOperationException("Index buffer was not created by the Metal backend.");
		}

		if (indirectArgsBuffer is not MetalBuffer metalArgsBuffer)
		{
			throw new InvalidOperationException("Indirect args buffer was not created by the Metal backend.");
		}

		EnsureRenderEncoder();
		var indexType = indexBuffer.Format == IndexFormat.UInt16 ? MTLIndexType.UInt16 : MTLIndexType.UInt32;
		_renderEncoder.DrawIndexedPrimitives(
			_primitiveType,
			indexType,
			metalIndexBuffer.Buffer,
			(nuint)indexBuffer.Offset,
			metalArgsBuffer.Buffer,
			(nuint)indirectArgsOffset);
	}

	public void ExecuteIndirectCommandBuffer(IGfxIndirectCommandBuffer commandBuffer, uint maxCommandCount)
	{
		ThrowIfDisposed();
		if (commandBuffer is not MetalIndirectCommandBuffer metalCommandBuffer)
		{
			throw new InvalidOperationException("Indirect command buffer was not created by the Metal backend.");
		}

		var maxAvailable = Math.Min(maxCommandCount, metalCommandBuffer.Descriptor.MaxCommandCount);
		if (maxAvailable == 0)
		{
			return;
		}
		if (metalCommandBuffer.UsesCurrentBindlessBuffers(_descriptorTable, maxAvailable) == false)
		{
			// An argument buffer grew after this ICB slot was encoded. The growth raised the bindless
			// table's generation, so IndirectDrawRecords re-encodes the slot the next time it is
			// prepared. Skipping one stale execution is preferable to submitting an ICB that
			// contains a dangling Metal buffer binding.
			return;
		}

		EnsureRenderEncoder();
		if (maxAvailable >= metalCommandBuffer.Descriptor.MaxCommandCount)
		{
			var referenced = metalCommandBuffer.GetReferencedBuffers();
			for (var i = 0; i < referenced.Count; i++)
			{
				_renderEncoder.UseResource(referenced[i], MTLResourceUsage.Read);
			}
		}
		else
		{
			metalCommandBuffer.CollectReferencedBuffers(maxAvailable, _indirectReferencedBuffers,
				_indirectReferencedPointers);
			for (var i = 0; i < _indirectReferencedBuffers.Count; i++)
			{
				_renderEncoder.UseResource(_indirectReferencedBuffers[i], MTLResourceUsage.Read);
			}
		}
		_renderEncoder.ExecuteCommandsInBuffer(
			metalCommandBuffer.Buffer,
			new NSRange { location = 0, length = maxAvailable });
	}

	/// <summary>
	/// Executes the commands compaction left in the destination buffer. Metal reads the whole
	/// <c>{ location, length }</c> entry as an execution range, so the count culling produced bounds the
	/// walk without a round trip through the CPU.
	/// </summary>
	public void ExecuteCompactedIndirectCommandBuffer(
		IGfxIndirectCommandBuffer commandBuffer,
		IGfxBuffer executionRangeBuffer,
		ulong executionRangeOffsetBytes)
	{
		ThrowIfDisposed();
		if (commandBuffer is not MetalIndirectCommandBuffer metalCommandBuffer)
		{
			throw new InvalidOperationException("Indirect command buffer was not created by the Metal backend.");
		}

		if (metalCommandBuffer.CompactionKind != IndirectCompactionKind.NativeCommands)
		{
			throw new InvalidOperationException(
				$"Indirect command buffer '{metalCommandBuffer.Name ?? "<unnamed>"}' does not support GPU compaction.");
		}

		if (executionRangeBuffer is not MetalBuffer metalRangeBuffer)
		{
			throw new InvalidOperationException("Command execution range buffer was not created by the Metal backend.");
		}
		if (metalRangeBuffer.IsDisposed)
		{
			return;
		}
		if (metalCommandBuffer.UsesCurrentBindlessBuffers(
			    _descriptorTable,
			    metalCommandBuffer.Descriptor.MaxCommandCount) == false)
		{
			return;
		}

		EnsureRenderEncoder();

		// The compacted commands are copies, so they bind exactly the buffers the encoded commands do and
		// the template's reference list is the right residency set for them.
		var referenced = metalCommandBuffer.GetReferencedBuffers();
		for (var i = 0; i < referenced.Count; i++)
		{
			_renderEncoder.UseResource(referenced[i], MTLResourceUsage.Read);
		}

		_renderEncoder.UseResource(metalRangeBuffer.Buffer, MTLResourceUsage.Read);
		_renderEncoder.ExecuteCommandsInBuffer(
			metalCommandBuffer.CompactedBuffer,
			metalRangeBuffer.Buffer,
			(nuint)executionRangeOffsetBytes);
	}

	/// <summary>
	/// Clears the execution range table with a blit fill, which puts the reset on the same timeline as
	/// the dispatches that follow and, unlike a CPU write into shared storage, cannot land underneath a
	/// frame that has not retired yet.
	/// </summary>
	public void ResetNativeIndirectCompactionRanges(IGfxBuffer executionRangeBuffer)
	{
		ThrowIfDisposed();
		if (executionRangeBuffer is not MetalBuffer metalBuffer)
		{
			throw new InvalidOperationException("Command execution range buffer was not created by the Metal backend.");
		}
		if (metalBuffer.IsDisposed)
		{
			return;
		}

		EndActiveEncoders();
		var blit = _commandBuffer.BlitCommandEncoder();
		TakeOwnership(blit.NativePtr);
		blit.FillBuffer(metalBuffer.Buffer, new NSRange { location = 0, length = metalBuffer.Buffer.Length }, 0);
		blit.EndEncoding();
		if (blit.NativePtr != IntPtr.Zero)
		{
			blit.Dispose();
		}
	}

	/// <summary>
	/// Dispatches the kernel that copies a page's visible commands into its compacted buffer. Metal
	/// commands are opaque objects rather than records in memory, so only the backend can move them.
	/// </summary>
	public void RecordNativeIndirectCompaction(in NativeIndirectCompactionRequest request)
	{
		ThrowIfDisposed();
		if (request.CommandBuffer is not MetalIndirectCommandBuffer metalCommandBuffer)
		{
			throw new InvalidOperationException("Indirect command buffer was not created by the Metal backend.");
		}

		if (metalCommandBuffer.CompactionKind != IndirectCompactionKind.NativeCommands)
		{
			throw new InvalidOperationException(
				$"Indirect command buffer '{metalCommandBuffer.Name ?? "<unnamed>"}' does not support GPU compaction.");
		}

		if (request.ExecutionRangeBuffer is not MetalBuffer executionRangeBuffer ||
		    request.DrawArgsBuffer is not MetalBuffer drawArgsBuffer ||
		    request.BatchBuffer is not MetalBuffer batchBuffer)
		{
			throw new InvalidOperationException("Compaction input buffers were not created by the Metal backend.");
		}

		if (executionRangeBuffer.IsDisposed || drawArgsBuffer.IsDisposed || batchBuffer.IsDisposed)
		{
			return;
		}

		// A page with no encoded commands has nothing to copy, and no index buffer to issue draws from.
		var indexBuffer = metalCommandBuffer.CompactionIndexBuffer;
		if (indexBuffer.NativePtr == IntPtr.Zero)
		{
			return;
		}

		// Pages write disjoint outputs, so they can run concurrently. A serial encoder drains the GPU after
		// every ICB-writing dispatch (~40 us per page).
		EnsureComputeEncoder(MTLDispatchType.Concurrent);

		// This kernel belongs to the backend and has no MetalPipeline wrapper, so setting it directly
		// leaves the cached compute bindings describing state that is no longer bound. Clearing them makes
		// the next BindPipeline re-establish everything rather than trust the cache.
		_computeEncoder.SetComputePipelineState(_indirectCompactionKernel.PipelineState);
		_currentComputePipeline = null;
		_bindlessBuffersSetCompute = false;
		_lastBindlessVersionCompute = uint.MaxValue;

		_computeEncoder.SetBuffer(
			metalCommandBuffer.CompactionArguments,
			0,
			MetalIndirectCompactionKernel.CommandBuffersBufferIndex);
		// The two command buffers are reached through the argument buffer, so residency for them has to be
		// declared here rather than inferred from the bindings.
		_computeEncoder.UseResource(metalCommandBuffer.Buffer, MTLResourceUsage.Read);
		_computeEncoder.UseResource(metalCommandBuffer.CompactedBuffer, MTLResourceUsage.Write);

		_computeEncoder.SetBuffer(
			executionRangeBuffer.Buffer,
			0,
			MetalIndirectCompactionKernel.ExecutionRangeBufferIndex);
		_computeEncoder.SetBuffer(
			drawArgsBuffer.Buffer,
			(nuint)request.DrawArgsBaseOffsetBytes,
			MetalIndirectCompactionKernel.DrawArgsBufferIndex);
		_computeEncoder.SetBuffer(
			batchBuffer.Buffer,
			0,
			MetalIndirectCompactionKernel.BatchesBufferIndex);
		_computeEncoder.SetBuffer(
			metalCommandBuffer.CompactionGeometry,
			0,
			MetalIndirectCompactionKernel.GeometryBufferIndex);
		// Only the address is taken: the draw it issues reads the indices when the compacted commands execute,
		// which is where the commands' own references make the buffer resident.
		_computeEncoder.SetBuffer(
			indexBuffer,
			0,
			MetalIndirectCompactionKernel.IndexBufferIndex);

		var parameters = new MetalIndirectCompactionParams
		{
			PageStartCommandIndex = request.PageStartCommandIndex,
			PageCommandCapacity = request.PageCommandCapacity,
			LaneIndex = request.LaneIndex,
			ExecutionRangeIndex = request.ExecutionRangeIndex,
			ActiveDrawCommandUpperBound = request.ActiveDrawCommandUpperBound
		};
		_computeEncoder.SetBytes(
			(IntPtr)(&parameters),
			(nuint)sizeof(MetalIndirectCompactionParams),
			MetalIndirectCompactionKernel.ParamsBufferIndex);

		var threadsPerThreadgroup = MetalIndirectCompactionKernel.ThreadsPerThreadgroup;
		var threadgroupCount = (request.PageCommandCapacity + threadsPerThreadgroup - 1) / threadsPerThreadgroup;
		_computeEncoder.DispatchThreadgroups(
			new MTLSize { width = threadgroupCount, height = 1, depth = 1 },
			new MTLSize { width = threadsPerThreadgroup, height = 1, depth = 1 });
	}

	public void ExecuteIndirectCommandBufferRange(
		IGfxIndirectCommandBuffer commandBuffer,
		IGfxBuffer commandRangeBuffer,
		ulong commandRangeOffsetBytes)
	{
		ThrowIfDisposed();
		if (commandBuffer is not MetalIndirectCommandBuffer metalCommandBuffer)
		{
			throw new InvalidOperationException("Indirect command buffer was not created by the Metal backend.");
		}

		if (commandRangeBuffer is not MetalBuffer metalRangeBuffer)
		{
			throw new InvalidOperationException("Command count/range buffer was not created by the Metal backend.");
		}
		if (metalRangeBuffer.IsDisposed)
		{
			return;
		}
		if (metalCommandBuffer.UsesCurrentBindlessBuffers(
			    _descriptorTable,
			    metalCommandBuffer.Descriptor.MaxCommandCount) == false)
		{
			return;
		}

		EnsureRenderEncoder();
		var referenced = metalCommandBuffer.GetReferencedBuffers();
		for (var i = 0; i < referenced.Count; i++)
		{
			_renderEncoder.UseResource(referenced[i], MTLResourceUsage.Read);
		}

		// The caller provides a two-uint execution range buffer: { start, length }.
		_renderEncoder.UseResource(metalRangeBuffer.Buffer, MTLResourceUsage.Read);
		_renderEncoder.ExecuteCommandsInBuffer(
			metalCommandBuffer.Buffer,
			metalRangeBuffer.Buffer,
			(nuint)commandRangeOffsetBytes);
	}

	public void BuildBottomLevelAccelerationStructure(IGfxBottomLevelAccelerationStructure accelerationStructure)
	{
		ThrowIfDisposed();
		if (accelerationStructure is not MetalBottomLevelAccelerationStructure blas)
		{
			throw new InvalidOperationException("Bottom-level acceleration structure was not created by the Metal backend.");
		}

		EndActiveEncoders();
		var encoder = _commandBuffer.AccelerationStructureCommandEncoder();
		TakeOwnership(encoder.NativePtr);
		encoder.BuildAccelerationStructure(
			blas.AccelerationStructure,
			blas.MetalDescriptor,
			blas.ScratchBuffer,
			0);
		encoder.UpdateFence(blas.BuildFence);
		blas.PendingFenceWaits = GpuDrawResources.MaxFramesInFlight;
		encoder.EndEncoding();
		encoder.Dispose();
	}

	public unsafe void BuildTopLevelAccelerationStructure(
		IGfxTopLevelAccelerationStructure accelerationStructure,
		ReadOnlySpan<RayTracingInstanceDescription> instances)
	{
		ThrowIfDisposed();
		if (accelerationStructure is not MetalTopLevelAccelerationStructure tlas)
		{
			throw new InvalidOperationException("Top-level acceleration structure was not created by the Metal backend.");
		}

		var instanceCount = (int)Math.Min((uint)instances.Length, tlas.Descriptor.MaxInstanceCount);
		var instanceDescriptorBuffer = tlas.NextInstanceDescriptorBuffer();
		var descriptorSpan = new Span<MetalAccelerationStructureInstanceDescriptorData>(
			instanceDescriptorBuffer.Contents.ToPointer(),
			instanceCount);

		// Large scenes have far more instances than meshes, so each bottom-level structure is listed once. The list rarely
		// changes between builds; the native array is only made again when it does.
		var build = ++_topLevelBuildCount;
		var referenced = tlas.ReferencedAccelerationStructures;
		var referencedCount = 0;
		var referencedChanged = false;
		_fencesToWaitFor.Clear();
		for (var i = 0; i < instanceCount; i++)
		{
			ref readonly var instance = ref instances[i];
			if (instance.AccelerationStructure is not MetalBottomLevelAccelerationStructure blas)
			{
				throw new InvalidOperationException("TLAS instance references a BLAS not created by the Metal backend.");
			}

			if (blas.LastTopLevelBuild != build)
			{
				blas.LastTopLevelBuild = build;
				blas.TopLevelIndex = (uint)referencedCount;
				if (referencedCount == referenced.Length)
				{
					Array.Resize(ref referenced, Math.Max(256, referenced.Length * 2));
				}

				var native = (IntPtr)blas.AccelerationStructure;
				if (referenced[referencedCount] != native)
				{
					referenced[referencedCount] = native;
					referencedChanged = true;
				}

				referencedCount++;
				if (blas.PendingFenceWaits > 0)
				{
					blas.PendingFenceWaits--;
					_fencesToWaitFor.Add(blas.BuildFence);
				}
			}

			descriptorSpan[i] = CreateInstanceDescriptor(instance, blas.TopLevelIndex);
		}

		if (referencedChanged ||
		    referencedCount != tlas.ReferencedAccelerationStructureCount ||
		    tlas.InstancedAccelerationStructures.NativePtr == IntPtr.Zero)
		{
			Array.Clear(referenced, referencedCount, referenced.Length - referencedCount);
			tlas.ReferencedAccelerationStructures = referenced;
			tlas.ReferencedAccelerationStructureCount = referencedCount;
			if (tlas.InstancedAccelerationStructures.NativePtr != IntPtr.Zero)
			{
				tlas.InstancedAccelerationStructures.Dispose();
			}

			tlas.InstancedAccelerationStructures = CreateNativeArray(referenced.AsSpan(0, referencedCount));
			tlas.MetalDescriptor.InstancedAccelerationStructures = tlas.InstancedAccelerationStructures;
		}

		tlas.MetalDescriptor.InstanceDescriptorBuffer = instanceDescriptorBuffer;
		tlas.MetalDescriptor.InstanceCount = (ulong)instanceCount;

		EndActiveEncoders();
		var encoder = _commandBuffer.AccelerationStructureCommandEncoder();
		TakeOwnership(encoder.NativePtr);
		foreach (var fence in _fencesToWaitFor)
		{
			encoder.WaitForFence(fence);
		}

		encoder.BuildAccelerationStructure(
			tlas.AccelerationStructure,
			tlas.MetalDescriptor,
			tlas.ScratchBuffer,
			0);
		encoder.UpdateFence(tlas.BuildFence);
		encoder.EndEncoding();
		encoder.Dispose();
	}

	public void SynchronizeAccelerationStructureBuildForComputeRead(IGfxTopLevelAccelerationStructure accelerationStructure)
	{
		ThrowIfDisposed();
		if (accelerationStructure is not MetalTopLevelAccelerationStructure tlas)
		{
			throw new InvalidOperationException("Top-level acceleration structure was not created by the Metal backend.");
		}

		EnsureComputeEncoder();
		_computeEncoder.WaitForFence(tlas.BuildFence);
		_computeEncoder.MemoryBarrier(MTLBarrierScope.Buffers);
	}

	public unsafe void SetComputeAccelerationStructure(uint slot, IGfxTopLevelAccelerationStructure accelerationStructure)
	{
		ThrowIfDisposed();
		if (accelerationStructure is not MetalTopLevelAccelerationStructure tlas)
		{
			throw new InvalidOperationException("Top-level acceleration structure was not created by the Metal backend.");
		}

		EnsureComputeEncoder();
		_computeEncoder.SetAccelerationStructure(tlas.AccelerationStructure, slot);

		// Holds until the encoder ends, and there can be thousands of structures. A TLAS build ends the encoder.
		if (ReferenceEquals(_computeEncoderTopLevel, tlas)) return;

		_computeEncoderTopLevel = tlas;
		_computeEncoder.UseResource(tlas.AccelerationStructure, MTLResourceUsage.Read);
		if (tlas.ReferencedAccelerationStructureCount == 0) return;

		fixed (IntPtr* resources = tlas.ReferencedAccelerationStructures)
		{
			ObjCNative.ObjcMsgSendUseResources(
				_computeEncoder.NativePtr,
				UseResourcesSelector.SelPtr,
				resources,
				(nuint)tlas.ReferencedAccelerationStructureCount,
				(nuint)MTLResourceUsage.Read);
		}
	}

	public void Dispatch(uint groupCountX, uint groupCountY, uint groupCountZ)
	{
		ThrowIfDisposed();
		EnsureComputeEncoder();
		var reflectedThreadGroupSize = _currentComputePipeline?.ComputeThreadGroupSize
			?? throw new InvalidOperationException("No compute pipeline with reflected threadgroup size is currently bound.");
		var threadgroups = new MTLSize
		{
			width = groupCountX,
			height = groupCountY,
			depth = groupCountZ
		};
		var threadsPerGroup = new MTLSize
		{
			width = reflectedThreadGroupSize.X,
			height = reflectedThreadGroupSize.Y,
			depth = reflectedThreadGroupSize.Z
		};
		_computeEncoder.DispatchThreadgroups(threadgroups, threadsPerGroup);
	}

	private static MetalAccelerationStructureInstanceDescriptorData CreateInstanceDescriptor(
		in RayTracingInstanceDescription instance,
		uint accelerationStructureIndex)
	{
		var transform = instance.Transform;
		return new MetalAccelerationStructureInstanceDescriptorData
		{
			Column0X = transform.M11,
			Column0Y = transform.M12,
			Column0Z = transform.M13,
			Column1X = transform.M21,
			Column1Y = transform.M22,
			Column1Z = transform.M23,
			Column2X = transform.M31,
			Column2Y = transform.M32,
			Column2Z = transform.M33,
			Column3X = transform.M41,
			Column3Y = transform.M42,
			Column3Z = transform.M43,
			Options = (uint)(instance.Active && instance.Opaque
				? MTLAccelerationStructureInstanceOptions.Opaque
				: MTLAccelerationStructureInstanceOptions.NonOpaque),
			Mask = instance.Active ? instance.Mask : 0u,
			IntersectionFunctionTableOffset = 0,
			AccelerationStructureIndex = accelerationStructureIndex
		};
	}

	private static unsafe NSArray CreateNativeArray(ReadOnlySpan<IntPtr> objects)
	{
		var arrayClass = new ObjectiveCClass("NSArray");
		fixed (IntPtr* pointer = objects)
		{
			var array = ObjCNative.ObjcMsgSendObjects(
				arrayClass.Alloc(),
				InitWithObjectsSelector.SelPtr,
				pointer,
				(nuint)objects.Length);

			return new NSArray(array);
		}
	}

	public void CopyBuffer(IGfxBuffer source, ulong sourceOffset, IGfxBuffer destination, ulong destinationOffset, ulong sizeInBytes)
	{
		ThrowIfDisposed();
		if (sizeInBytes == 0)
		{
			return;
		}

		if (source is not MetalBuffer sourceBuffer)
		{
			throw new InvalidOperationException("Source buffer was not created by the Metal backend.");
		}

		if (destination is not MetalBuffer destinationBuffer)
		{
			throw new InvalidOperationException("Destination buffer was not created by the Metal backend.");
		}

		EndActiveEncoders();

		var blit = _commandBuffer.BlitCommandEncoder();
		TakeOwnership(blit.NativePtr);
		blit.CopyFromBuffer(
			sourceBuffer.Buffer,
			(nuint)sourceOffset,
			destinationBuffer.Buffer,
			(nuint)destinationOffset,
			(nuint)sizeInBytes);
		blit.EndEncoding();
		if (blit.NativePtr != IntPtr.Zero)
		{
			blit.Dispose();
		}
	}

	public void UploadTexture(IGfxTexture texture, ReadOnlySpan<byte> texels)
	{
		ThrowIfDisposed();
		if (texture is not MetalTexture metalTexture || metalTexture.Texture.NativePtr == IntPtr.Zero)
		{
			throw new InvalidOperationException("Texture was not created by the Metal backend.");
		}

		var descriptor = texture.Descriptor;
		if (descriptor.Dimension != TextureDimension.Texture2D || TextureFormatUtilities.IsCompressed(descriptor.Format))
		{
			throw new NotSupportedException("Only uncompressed 2D textures can be uploaded.");
		}

		var rowBytes = TextureFormatUtilities.GetBytesPerRow(descriptor.Format, descriptor.Width);
		if (texels.Length != rowBytes * descriptor.Height)
		{
			throw new ArgumentException(
				$"Expected {rowBytes * descriptor.Height} bytes of tightly packed texels, got {texels.Length}.",
				nameof(texels));
		}

		EndActiveEncoders();

		// A blit from a staging buffer is ordered with this command buffer, where ReplaceRegion would write the
		// texture immediately under a frame still reading it. The command buffer retains the staging buffer
		// until it completes, so this method can release its own reference straight away.
		MTLBuffer staging;
		fixed (byte* source = texels)
		{
			staging = _queue.Device.NewBuffer((IntPtr)source, (ulong)texels.Length, MTLResourceOptions.ResourceStorageModeShared);
		}

		var blit = _commandBuffer.BlitCommandEncoder();
		TakeOwnership(blit.NativePtr);
		blit.CopyFromBuffer(
			staging,
			0,
			(ulong)rowBytes,
			(ulong)texels.Length,
			new MTLSize { width = (ulong)descriptor.Width, height = (ulong)descriptor.Height, depth = 1 },
			metalTexture.Texture,
			0,
			0,
			new MTLOrigin { x = 0, y = 0, z = 0 });
		blit.EndEncoding();
		if (blit.NativePtr != IntPtr.Zero)
		{
			blit.Dispose();
		}

		staging.Dispose();
	}

	public void Barrier(in ResourceBarrierDescription barrier)
	{
		ThrowIfDisposed();
		// Metal handles resource hazards implicitly for most use cases.
	}

	public void SynchronizeUnorderedAccess(IGfxResource resource)
	{
		ThrowIfDisposed();
		ArgumentNullException.ThrowIfNull(resource);
		// Encoder boundaries order texture writes and reads across dispatches.
		EndActiveEncoders();
	}

	public void CopyTexture(MTLTexture source, MTLTexture destination, uint width, uint height)
	{
		ThrowIfDisposed();
		if (source.NativePtr == IntPtr.Zero || destination.NativePtr == IntPtr.Zero)
		{
			return;
		}

		EndActiveEncoders();

		var blit = _commandBuffer.BlitCommandEncoder();
		TakeOwnership(blit.NativePtr);
		var origin = new MTLOrigin { x = 0, y = 0, z = 0 };
		var size = new MTLSize { width = width, height = height, depth = 1 };
		blit.CopyFromTexture(source, 0, 0, origin, size, destination, 0, 0, origin);
		blit.EndEncoding();
		if (blit.NativePtr != IntPtr.Zero)
		{
			blit.Dispose();
		}
	}

	public void Commit()
	{
		ThrowIfDisposed();
		if (_committed)
		{
			return;
		}
		EndActiveEncoders();
		CloseGpuPassCapture();

		if (_presentDrawable.NativePtr != IntPtr.Zero)
		{
			_commandBuffer.PresentDrawable(_presentDrawable);
			_presentDrawable = default;
		}

		if (_usesBindlessTextures)
		{
			_descriptorTable.TextureResidency.Use(_commandBuffer);
		}

		_commandBuffer.Commit();
		_committed = true;
	}

	internal void WaitUntilCompleted()
	{
		ThrowIfDisposed();
		if (_committed == false)
		{
			return;
		}

		_commandBuffer.WaitUntilCompleted();
	}

	/// <summary>
	/// True once the GPU is done with this command buffer, so the caller can retire it without blocking.
	/// An errored command buffer counts as finished: it will never complete, and holding on to it would
	/// pin its GPU-lifetime resources forever.
	/// </summary>
	internal bool HasFinishedExecuting
	{
		get
		{
			if (_disposed || _committed == false || _commandBuffer.NativePtr == IntPtr.Zero)
			{
				return false;
			}

			var status = _commandBuffer.Status;
			return status is MTLCommandBufferStatus.Completed or MTLCommandBufferStatus.Error;
		}
	}

	/// <summary>Metal's error if this command buffer failed. Call once <see cref="HasFinishedExecuting"/> is true.</summary>
	internal string? ReadExecutionError()
	{
		if (_disposed ||
		    _committed == false ||
		    _commandBuffer.NativePtr == IntPtr.Zero ||
		    _commandBuffer.Status != MTLCommandBufferStatus.Error)
		{
			return null;
		}

		var error = _commandBuffer.Error;

		return error.NativePtr == IntPtr.Zero
			? "unknown error"
			: error.LocalizedDescription.ToString() ?? "unknown error";
	}

	public void SetPresentDrawable(CAMetalDrawable drawable)
	{
		ThrowIfDisposed();
		if (drawable.NativePtr == IntPtr.Zero)
		{
			return;
		}

		_presentDrawable = drawable;
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		if (_renderEncoder.NativePtr != IntPtr.Zero)
		{
			_renderEncoder.EndEncoding();
			_renderEncoder.Dispose();
			_renderEncoder = default;
		}

		if (_computeEncoder.NativePtr != IntPtr.Zero)
		{
			_computeEncoder.EndEncoding();
			_computeEncoder.Dispose();
			_computeEncoder = default;
			_computeEncoderTopLevel = null;
		}

		_presentDrawable = default;

		if (_commandBuffer.NativePtr != IntPtr.Zero)
		{
			_commandBuffer.Dispose();
		}

		_disposed = true;
	}

	/// <summary>
	/// Metal returns command buffers and encoders autoreleased, so the caller does not own them. This class
	/// releases them through SharpMetal's Dispose, so it must retain them first. Otherwise the enclosing
	/// autorelease pool releases them a second time when it drains.
	/// </summary>
	private static void TakeOwnership(IntPtr nativePtr)
	{
		if (nativePtr == IntPtr.Zero)
		{
			return;
		}

		ObjCNative.ObjcRetain(nativePtr);
	}

	private void EnsureRenderEncoder()
	{
		ThrowIfDisposed();
		if (_renderEncoder.NativePtr != IntPtr.Zero)
		{
			return;
		}

		if (_hasTargets == false)
		{
			throw new InvalidOperationException("BeginPass must be called before encoding draw commands.");
		}

		using var descriptor = new MTLRenderPassDescriptor();
		for (var i = 0; i < _currentTargets.ColorAttachments.Count; i++)
		{
			var binding = _currentTargets.ColorAttachments[i];
			if (binding.Texture is MetalBackbufferTexture backbuffer)
			{
				SetPresentDrawable(backbuffer.Drawable);
				var backAttachment = descriptor.ColorAttachments.Object((nuint)i);
				backAttachment.Texture = backbuffer.Drawable.Texture;
				backAttachment.LoadAction = _clearColorSet[i] ? MTLLoadAction.Clear : MTLLoadAction.Load;
				backAttachment.StoreAction = MTLStoreAction.Store;
				if (_clearColorSet[i])
				{
					backAttachment.ClearColor = _clearColors[i];
				}
				descriptor.ColorAttachments.SetObject(backAttachment, (nuint)i);
				continue;
			}

			if (binding.Texture is not MetalTexture metalTexture)
			{
				throw new InvalidOperationException("Color attachment was not created by the Metal backend.");
			}

			var colorAttachment = descriptor.ColorAttachments.Object((nuint)i);
			colorAttachment.Texture = metalTexture.Texture;
			colorAttachment.LoadAction = _clearColorSet[i] ? MTLLoadAction.Clear : MTLLoadAction.Load;
			colorAttachment.StoreAction = MTLStoreAction.Store;
			if (_clearColorSet[i])
			{
				colorAttachment.ClearColor = _clearColors[i];
			}
			descriptor.ColorAttachments.SetObject(colorAttachment, (nuint)i);
		}

		if (_currentTargets.DepthAttachment is { } depthBinding)
		{
			if (depthBinding.Texture is not MetalTexture depthTexture)
			{
				throw new InvalidOperationException("Depth attachment was not created by the Metal backend.");
			}

			var depthAttachment = descriptor.DepthAttachment;
			depthAttachment.Texture = depthTexture.Texture;
			depthAttachment.LoadAction = _clearDepthSet ? MTLLoadAction.Clear : MTLLoadAction.Load;
			depthAttachment.StoreAction = MTLStoreAction.Store;
			if (_clearDepthSet)
			{
				depthAttachment.ClearDepth = _clearDepth;
			}
		}

		ConfigureRenderStageProfiling(descriptor);
		_renderEncoder = _commandBuffer.RenderCommandEncoder(descriptor);
		TakeOwnership(_renderEncoder.NativePtr);
		_currentGraphicsPipeline = null;
		_bindlessBuffersSetRender = false;
		_lastBindlessVersionRender = uint.MaxValue;
		var viewport = new MTLViewport
		{
			originX = _viewport.X,
			originY = _viewport.Y,
			width = _viewport.Width,
			height = _viewport.Height,
			znear = _viewport.MinDepth,
			zfar = _viewport.MaxDepth
		};
		_renderEncoder.SetViewport(viewport);

		ApplyBindlessToRenderEncoder();
	}

	/// <summary>
	/// Reopens the encoder when the dispatch type changes. Only request Concurrent for independent dispatches.
	/// </summary>
	private void EnsureComputeEncoder(MTLDispatchType dispatchType = MTLDispatchType.Serial)
	{
		ThrowIfDisposed();
		if (_computeEncoder.NativePtr != IntPtr.Zero)
		{
			if (_computeEncoderDispatchType == dispatchType)
			{
				return;
			}

			EndActiveEncoders();
		}

		var descriptor = new MTLComputePassDescriptor();
		try
		{
			descriptor.DispatchType = dispatchType;
			ConfigureComputeStageProfiling(descriptor);
			_computeEncoder = _commandBuffer.ComputeCommandEncoder(descriptor);
			TakeOwnership(_computeEncoder.NativePtr);
		}
		finally
		{
			descriptor.Dispose();
		}

		_computeEncoderDispatchType = dispatchType;
		_currentComputePipeline = null;
		_bindlessBuffersSetCompute = false;
		_lastBindlessVersionCompute = uint.MaxValue;
		ApplyBindlessToComputeEncoder();
	}

	private void ApplyBindlessToRenderEncoder()
	{
		if (_descriptorTable.TextureArgumentBuffer.NativePtr == IntPtr.Zero &&
			_descriptorTable.RWTextureArgumentBuffer.NativePtr == IntPtr.Zero &&
			_descriptorTable.SamplerArgumentBuffer.NativePtr == IntPtr.Zero)
		{
			return;
		}

		if (_bindlessBuffersSetRender == false && _descriptorTable.TextureArgumentBuffer.NativePtr != IntPtr.Zero)
		{
			_renderEncoder.SetVertexBuffer(_descriptorTable.TextureArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexTextures);
			_renderEncoder.SetFragmentBuffer(_descriptorTable.TextureArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexTextures);
		}

		if (_bindlessBuffersSetRender == false && _descriptorTable.RWTextureArgumentBuffer.NativePtr != IntPtr.Zero)
		{
			_renderEncoder.SetFragmentBuffer(_descriptorTable.RWTextureArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexRWTextures);
		}

		if (_bindlessBuffersSetRender == false && _descriptorTable.SamplerArgumentBuffer.NativePtr != IntPtr.Zero)
		{
			_renderEncoder.SetVertexBuffer(_descriptorTable.SamplerArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexSamplers);
			_renderEncoder.SetFragmentBuffer(_descriptorTable.SamplerArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexSamplers);
		}

		if (_bindlessBuffersSetRender == false && _descriptorTable.CountBuffer.NativePtr != IntPtr.Zero)
		{
			_renderEncoder.SetVertexBuffer(_descriptorTable.CountBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexCounts);
			_renderEncoder.SetFragmentBuffer(_descriptorTable.CountBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexCounts);
		}

		_bindlessBuffersSetRender = true;

		var bindlessVersion = _descriptorTable.BindlessVersion;
		if (_lastBindlessVersionRender == bindlessVersion)
		{
			return;
		}

		_lastBindlessVersionRender = bindlessVersion;
		UseBindlessResourcesForRender();
	}

	private void ApplyBindlessToComputeEncoder()
	{
		if (_descriptorTable.TextureArgumentBuffer.NativePtr == IntPtr.Zero &&
			_descriptorTable.RWTextureArgumentBuffer.NativePtr == IntPtr.Zero &&
			_descriptorTable.SamplerArgumentBuffer.NativePtr == IntPtr.Zero)
		{
			return;
		}

		if (_bindlessBuffersSetCompute == false && _descriptorTable.TextureArgumentBuffer.NativePtr != IntPtr.Zero)
		{
			_computeEncoder.SetBuffer(_descriptorTable.TextureArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexTextures);
		}

		if (_bindlessBuffersSetCompute == false && _descriptorTable.RWTextureArgumentBuffer.NativePtr != IntPtr.Zero)
		{
			_computeEncoder.SetBuffer(_descriptorTable.RWTextureArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexRWTextures);
		}

		if (_bindlessBuffersSetCompute == false && _descriptorTable.SamplerArgumentBuffer.NativePtr != IntPtr.Zero)
		{
			_computeEncoder.SetBuffer(_descriptorTable.SamplerArgumentBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexSamplers);
		}

		if (_bindlessBuffersSetCompute == false && _descriptorTable.CountBuffer.NativePtr != IntPtr.Zero)
		{
			_computeEncoder.SetBuffer(_descriptorTable.CountBuffer, 0, MetalDescriptorTable.BindlessArgumentBufferIndexCounts);
		}

		_bindlessBuffersSetCompute = true;

		var bindlessVersion = _descriptorTable.BindlessVersion;
		if (_lastBindlessVersionCompute == bindlessVersion)
		{
			return;
		}

		_lastBindlessVersionCompute = bindlessVersion;
		UseBindlessResourcesForCompute();
	}

	private void UseBindlessResourcesForRender()
	{
		_usesBindlessTextures = true;
		foreach (var texture in _descriptorTable.TextureResidency.EncoderReads)
		{
			_renderEncoder.UseResource(texture, MTLResourceUsage.Read);
		}

		var uavCount = _descriptorTable.UavCount;
		for (var i = 0; i < uavCount; i++)
		{
			var texture = _descriptorTable.GetUavTexture(i);
			if (texture.NativePtr != IntPtr.Zero)
			{
				_renderEncoder.UseResource(texture, MTLResourceUsage.Read | MTLResourceUsage.Write);
			}
		}
	}

	private void UseBindlessResourcesForCompute()
	{
		_usesBindlessTextures = true;
		foreach (var texture in _descriptorTable.TextureResidency.EncoderReads)
		{
			_computeEncoder.UseResource(texture, MTLResourceUsage.Read);
		}

		var uavCount = _descriptorTable.UavCount;
		for (var i = 0; i < uavCount; i++)
		{
			var texture = _descriptorTable.GetUavTexture(i);
			if (texture.NativePtr != IntPtr.Zero)
			{
				_computeEncoder.UseResource(texture, MTLResourceUsage.Read | MTLResourceUsage.Write);
			}
		}
	}

	private void ThrowIfDisposed()
	{
		if (_disposed)
		{
			throw new ObjectDisposedException(nameof(MetalCommandList));
		}
	}

	private void EndActiveEncoders()
	{
		if (_renderEncoder.NativePtr != IntPtr.Zero)
		{
			_renderEncoder.EndEncoding();
			_renderEncoder.Dispose();
			_renderEncoder = default;
			_currentGraphicsPipeline = null;
			_bindlessBuffersSetRender = false;
			_lastBindlessVersionRender = uint.MaxValue;
		}

		if (_computeEncoder.NativePtr != IntPtr.Zero)
		{
			_computeEncoder.EndEncoding();
			_computeEncoder.Dispose();
			_computeEncoder = default;
			_computeEncoderTopLevel = null;
			_currentComputePipeline = null;
			_bindlessBuffersSetCompute = false;
			_lastBindlessVersionCompute = uint.MaxValue;
		}
	}
}
