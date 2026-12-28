using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using SharpMetal.Foundation;
using SharpMetal.Metal;
using SharpMetal.ObjectiveCCore;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Platform;

namespace WolfEngine.Rendering.Backend.Metal;

[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
internal sealed class MetalDevice : IGfxDevice, ITexturePoolDevice, IGpuSubmissionTimeline, IGpuProfilerDevice
{
	private const int SubmissionsPerFrame = 2;
	private const int MaxPendingCommandLists = GpuDrawResources.MaxFramesInFlight * SubmissionsPerFrame;
	private const int MaxPooledTextures = 256;
	private const int MaxPooledTexturesPerDescriptor = 2;
	private const int MaxReportedCommandBufferErrors = 8;

	private readonly struct TexturePoolKey : IEquatable<TexturePoolKey>
	{
		public TexturePoolKey(in TextureDescriptor descriptor)
		{
			Width = descriptor.Width;
			Height = descriptor.Height;
			Depth = descriptor.Depth;
			Dimension = descriptor.Dimension;
			Format = descriptor.Format;
			Usage = descriptor.Usage;
			MipLevels = descriptor.MipLevels;
			IsSrgb = descriptor.IsSrgb;
		}

		public int Width { get; }
		public int Height { get; }
		public int Depth { get; }
		public TextureDimension Dimension { get; }
		public TextureFormat Format { get; }
		public TextureUsage Usage { get; }
		public int MipLevels { get; }
		public bool IsSrgb { get; }

		public bool Equals(TexturePoolKey other) =>
			Width == other.Width &&
			Height == other.Height &&
			Depth == other.Depth &&
			Dimension == other.Dimension &&
			Format == other.Format &&
			Usage == other.Usage &&
			MipLevels == other.MipLevels &&
			IsSrgb == other.IsSrgb;

		public override bool Equals(object? obj) => obj is TexturePoolKey other && Equals(other);

		public override int GetHashCode() =>
			HashCode.Combine(Width, Height, Depth, Dimension, Format, Usage, MipLevels, IsSrgb);
	}

	private MTLDevice _device;
	private readonly MTLCommandQueue _commandQueue;
	private readonly MetalDescriptorTable _descriptorTable;
	private readonly MetalGpuProfilerBackend _gpuProfilerBackend;
	private readonly MetalIndirectCompactionKernel _indirectCompactionKernel;
	private readonly GpuRetirementQueue _retirementQueue = new();
	private readonly object _retirementTokenOwner = new();
	private readonly Dictionary<PipelineKey, MetalPipeline> _pipelines = new();
	private readonly string _metallibCacheDirectory;
	private readonly Dictionary<TexturePoolKey, Stack<MetalTexture>> _texturePool = new();
	private readonly Queue<PendingSubmission> _pendingSubmissions = new();
	private readonly object _submissionSync = new();
	private int _pooledTextureCount;
	private ulong _lastSubmittedId;
	private ulong _completedId;
	private int _reportedCommandBufferErrors;
	private GpuSubmissionToken _lastPrimarySubmission;

	private readonly struct PendingSubmission
	{
		public PendingSubmission(ulong id, MetalCommandList commandList)
		{
			Id = id;
			CommandList = commandList;
		}

		public ulong Id { get; }
		public MetalCommandList CommandList { get; }
	}

	public MetalDevice(MTLDevice device)
	{
		_device = device;
		_commandQueue = _device.NewCommandQueue();
		if (_commandQueue.NativePtr == IntPtr.Zero)
		{
			throw new InvalidOperationException("Failed to create Metal command queue.");
		}
		_descriptorTable = new MetalDescriptorTable(_device, RetireArgumentBuffer);
		_gpuProfilerBackend = new MetalGpuProfilerBackend(_device);
		_indirectCompactionKernel = new MetalIndirectCompactionKernel(_device);
		_metallibCacheDirectory = Path.Combine(Path.GetTempPath(), "WolfEngine", "metallib-cache");
		Directory.CreateDirectory(_metallibCacheDirectory);
	}

	public IGfxDescriptorTable GlobalTable => _descriptorTable;

	/// <summary>The live GPU resources by kind and owner. Empty unless the GPU memory census is enabled.</summary>
	internal string FormatMemoryReport() => GpuMemoryCensus.FormatReport(_device.NativePtr);

	public GraphicsBackendKind BackendKind => GraphicsBackendKind.Metal;
	public bool SupportsRayTracing => _device.SupportsRaytracing;
	IGpuProfilerBackend IGpuProfilerDevice.GpuProfilerBackend => _gpuProfilerBackend;

	public ulong LastSubmittedId
	{
		get
		{
			lock (_submissionSync)
			{
				return _lastSubmittedId;
			}
		}
	}

	public ulong CompletedId
	{
		get
		{
			lock (_submissionSync)
			{
				return _completedId;
			}
		}
	}

	public GpuRetirementStats RetirementStats => _retirementQueue.Stats;
	public GpuSubmissionToken LastPrimarySubmission
	{
		get
		{
			lock (_submissionSync)
			{
				return _lastPrimarySubmission;
			}
		}
	}

	public IGfxCommandList BeginGraphics()
	{
		return new MetalCommandList(_commandQueue, _descriptorTable, _indirectCompactionKernel);
	}

	public IGfxCommandList BeginCompute()
	{
		return new MetalCommandList(_commandQueue, _descriptorTable, _indirectCompactionKernel);
	}

	internal void ReleaseTextureResidency()
	{
		WaitForIdle();
		_descriptorTable.TextureResidency.Dispose();
	}

	public void WaitForIdle()
	{
		while (TryDequeueSubmission(onlyWhenOverLimit: false, out var submission))
		{
			RetireSubmission(submission, waitForCompletion: true);
		}

		_retirementQueue.ReleaseAllAfterIdle();
	}

	public void Retire(Action release, string? name = null)
	{
		_retirementQueue.Retire(release, name);
	}

	public void RetireAfter(GpuSubmissionToken submission, Action release, string? name = null)
	{
		if (submission.IsValid == false || submission.BelongsTo(_retirementTokenOwner) == false)
		{
			throw new InvalidOperationException("GPU submission token was not issued by this Metal device.");
		}

		_retirementQueue.RetireAfterSubmission(release, name, submission.Value);
	}

	public void Submit(
		IGfxCommandList commandList,
		GpuSubmissionKind submissionKind = GpuSubmissionKind.Auxiliary)
	{
		if (commandList is not MetalCommandList metalCommandList)
		{
			throw new InvalidOperationException("Command list was not created by the Metal backend.");
		}

		var retirementBatch = _retirementQueue.PrepareSubmission(submissionKind);
		try
		{
			metalCommandList.Commit();
		}
		catch
		{
			_retirementQueue.CancelSubmission(retirementBatch);
			throw;
		}

		ulong submissionId;
		lock (_submissionSync)
		{
			submissionId = ++_lastSubmittedId;
			_pendingSubmissions.Enqueue(new PendingSubmission(submissionId, metalCommandList));
			if (submissionKind == GpuSubmissionKind.PrimaryFrame)
			{
				_lastPrimarySubmission = new GpuSubmissionToken(_retirementTokenOwner, submissionId);
			}
		}
		_retirementQueue.SealSubmission(retirementBatch, submissionId);
		PumpCompleted();
	}

	public void PumpCompleted()
	{
		// Retire everything the GPU has already finished. Submissions pin their retirement batch and any
		// GPU profiler timestamp sample buffers they sampled into, so leaving finished work on the queue
		// is what starves those pools; the queue depth must not decide how long they stay pinned.
		while (TryDequeueFinishedSubmission(out var finished))
		{
			RetireSubmission(finished, waitForCompletion: false);
		}

		// Anything still running past the in-flight budget is throttled by blocking on it, oldest first.
		while (TryDequeueSubmission(onlyWhenOverLimit: true, out var submission))
		{
			RetireSubmission(submission, waitForCompletion: true);
		}

		_retirementQueue.ReleaseCompleted(CompletedId);
	}

	/// <summary>
	/// Dequeues the oldest submission only when its command buffer has already finished on the GPU.
	/// Submissions complete in queue order, so stopping at the first unfinished one keeps retirement
	/// in submission order without ever blocking.
	/// </summary>
	private bool TryDequeueFinishedSubmission(out PendingSubmission submission)
	{
		lock (_submissionSync)
		{
			if (_pendingSubmissions.Count == 0)
			{
				submission = default;
				return false;
			}

			var oldest = _pendingSubmissions.Peek();
			if (oldest.CommandList is { HasFinishedExecuting: false })
			{
				submission = default;
				return false;
			}

			submission = _pendingSubmissions.Dequeue();
			return true;
		}
	}

	private bool TryDequeueSubmission(bool onlyWhenOverLimit, out PendingSubmission submission)
	{
		lock (_submissionSync)
		{
			if (_pendingSubmissions.Count == 0)
			{
				submission = default;
				return false;
			}

			if (onlyWhenOverLimit && _pendingSubmissions.Count <= MaxPendingCommandLists)
			{
				submission = default;
				return false;
			}

			submission = _pendingSubmissions.Dequeue();
			return true;
		}
	}

	private void RetireSubmission(PendingSubmission submission, bool waitForCompletion)
	{
		var commandList = submission.CommandList;
		if (commandList is null)
		{
			MarkSubmissionCompleted(submission.Id);
			return;
		}

		try
		{
			if (waitForCompletion)
			{
				commandList.WaitUntilCompleted();
			}

			ReportExecutionError(commandList);
			commandList.CompleteGpuProfiling();
		}
		catch (NullReferenceException)
		{
			// SharpMetal can surface managed null wrappers when native command buffers are torn down unexpectedly.
		}
		finally
		{
			try
			{
				commandList.Dispose();
			}
			catch (NullReferenceException)
			{
			}

			MarkSubmissionCompleted(submission.Id);
		}
	}

	private void ReportExecutionError(MetalCommandList commandList)
	{
		var error = commandList.ReadExecutionError();
		if (error is null)
		{
			return;
		}

		lock (_submissionSync)
		{
			if (_reportedCommandBufferErrors >= MaxReportedCommandBufferErrors)
			{
				return;
			}

			_reportedCommandBufferErrors++;
		}

		// An errored command buffer is otherwise silent: its work is skipped and the frame simply looks wrong.
		Console.Error.WriteLine($"Metal command buffer failed: {error}");
	}

	private void MarkSubmissionCompleted(ulong submissionId)
	{
		lock (_submissionSync)
		{
			_completedId = Math.Max(_completedId, submissionId);
		}
		_retirementQueue.ReleaseCompleted(submissionId);
	}

	private void RetireArgumentBuffer(MTLBuffer buffer)
	{
		if (buffer.NativePtr == IntPtr.Zero)
		{
			return;
		}

		Retire(
			() =>
			{
				if (buffer.NativePtr != IntPtr.Zero)
				{
					buffer.Dispose();
				}
			},
			"Metal bindless argument buffer");
	}

	public IGfxTexture CreateTexture(in TextureDescriptor descriptor)
	{
		if (descriptor.Width <= 0 || descriptor.Height <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(descriptor), "Textures must have positive dimensions.");
		}

		var poolKey = new TexturePoolKey(descriptor);
		if (_texturePool.TryGetValue(poolKey, out var pool) && pool.Count > 0)
		{
			var pooled = pool.Pop();
			_pooledTextureCount = Math.Max(0, _pooledTextureCount - 1);
			if (pool.Count == 0)
			{
				_texturePool.Remove(poolKey);
			}

			return pooled;
		}

		var textureDescriptor = new MTLTextureDescriptor();
		textureDescriptor.Width = (ulong)descriptor.Width;
		textureDescriptor.Height = (ulong)descriptor.Height;
		// A Metal cube is one texture of depth one whose six faces are slices; the descriptor's depth of six
		// only counts those faces.
		textureDescriptor.Depth = descriptor.Dimension == TextureDimension.Cube
			? 1UL
			: (ulong)descriptor.Depth;
		textureDescriptor.MipmapLevelCount = (ulong)descriptor.MipLevels;
		textureDescriptor.PixelFormat = ToPixelFormat(descriptor.Format, descriptor.IsSrgb);
		textureDescriptor.TextureType = descriptor.Dimension switch
		{
			TextureDimension.Texture3D => MTLTextureType.Type3D,
			TextureDimension.Cube => MTLTextureType.Cube,
			_ => MTLTextureType.Type2D
		};
		textureDescriptor.StorageMode = MTLStorageMode.Shared;
		textureDescriptor.Usage = ToUsage(descriptor.Usage);

		var texture = _device.NewTexture(textureDescriptor);
		textureDescriptor.Dispose();
		if (texture.NativePtr == IntPtr.Zero)
		{
			throw new InvalidOperationException("Failed to create Metal texture.");
		}

		var metalTexture = new MetalTexture(null, descriptor, texture, _descriptorTable);
		var srvHandle = (descriptor.Usage & TextureUsage.ShaderResource) != 0
			? _descriptorTable.AllocateShaderResourceView(metalTexture)
			: DescriptorHandle.Invalid;
		var depthSrvHandle = (descriptor.Usage & TextureUsage.ShaderResource) != 0 &&
		                     (descriptor.Usage & TextureUsage.DepthStencil) != 0
			? _descriptorTable.AllocateDepthShaderResourceView(metalTexture)
			: DescriptorHandle.Invalid;

		var uavHandle = (descriptor.Usage & TextureUsage.UnorderedAccess) != 0
			? _descriptorTable.AllocateUnorderedAccessView(metalTexture)
			: DescriptorHandle.Invalid;

		metalTexture.SetHandles(srvHandle, depthSrvHandle, uavHandle);
		return metalTexture;
	}

	public IGfxBuffer CreateBuffer(in BufferDescriptor descriptor)
	{
		var options = MTLResourceOptions.ResourceStorageModeShared;
		var buffer = _device.NewBuffer(descriptor.SizeInBytes, options);
		if (buffer.NativePtr == IntPtr.Zero)
		{
			throw new InvalidOperationException("Failed to create Metal buffer.");
		}

		return new MetalBuffer(null, descriptor, buffer);
	}

	public IGfxIndirectCommandBuffer CreateIndirectCommandBuffer(in IndirectCommandBufferDescriptor descriptor)
	{
		if (descriptor.PassKind != PassKind.Graphics)
		{
			throw new NotSupportedException("Metal indirect command buffers currently support graphics pass encoding only.");
		}

		var indirectDescriptor = new MTLIndirectCommandBufferDescriptor();
		try
		{
			indirectDescriptor.CommandTypes = MTLIndirectCommandType.DrawIndexed;
			indirectDescriptor.InheritPipelineState = true;
			indirectDescriptor.InheritBuffers = false;
			indirectDescriptor.MaxVertexBufferBindCount = 31;
			indirectDescriptor.MaxFragmentBufferBindCount = 31;

			var commandBuffer = _device.NewIndirectCommandBuffer(
				indirectDescriptor,
				descriptor.MaxCommandCount,
				MTLResourceOptions.ResourceStorageModeShared);
			if (commandBuffer.NativePtr == IntPtr.Zero)
			{
				throw new InvalidOperationException("Failed to create Metal indirect command buffer.");
			}

			commandBuffer.Reset(new NSRange { location = 0, length = descriptor.MaxCommandCount });

			// The compaction destination is built from the same descriptor, which is what makes the two
			// buffers' commands copyable into one another. Without the kernel there is nothing to write it,
			// so the page reports no compaction support and the shared draw passes execute the full range.
			var compactedBuffer = default(MTLIndirectCommandBuffer);
			var compactionArguments = default(MTLBuffer);
			var compactionGeometry = default(MTLBuffer);
			if (_indirectCompactionKernel.IsAvailable)
			{
				compactedBuffer = _device.NewIndirectCommandBuffer(
					indirectDescriptor,
					descriptor.MaxCommandCount,
					MTLResourceOptions.ResourceStorageModeShared);
				if (compactedBuffer.NativePtr != IntPtr.Zero)
				{
					compactedBuffer.Reset(new NSRange { location = 0, length = descriptor.MaxCommandCount });
					compactionArguments = _indirectCompactionKernel.CreateArgumentBuffer(commandBuffer, compactedBuffer);
					compactionGeometry = MetalIndirectCommandBuffer.CreateCompactionGeometryBuffer(
						_device,
						descriptor.MaxCommandCount);
				}
			}

			return new MetalIndirectCommandBuffer(
				descriptor.Name,
				descriptor,
				commandBuffer,
				compactedBuffer,
				compactionArguments,
				compactionGeometry);
		}
		finally
		{
			indirectDescriptor.Dispose();
		}
	}

	public IGfxBottomLevelAccelerationStructure CreateBottomLevelAccelerationStructure(
		in BottomLevelAccelerationStructureDescriptor descriptor)
	{
		if (_device.SupportsRaytracing == false)
		{
			throw new NotSupportedException("The current Metal device does not support ray tracing.");
		}

		if (descriptor.VertexBuffer is not MetalBuffer vertexBuffer ||
		    descriptor.IndexBuffer is not MetalBuffer indexBuffer)
		{
			throw new InvalidOperationException("Acceleration structure geometry buffers were not created by the Metal backend.");
		}

		var geometryDescriptor = new MTLAccelerationStructureTriangleGeometryDescriptor
		{
			VertexBuffer = vertexBuffer.Buffer,
			VertexBufferOffset = descriptor.VertexBufferOffsetBytes,
			VertexStride = descriptor.VertexStrideBytes,
			VertexFormat = MTLAttributeFormat.Float3,
			IndexBuffer = indexBuffer.Buffer,
			IndexBufferOffset = descriptor.IndexBufferOffsetBytes,
			IndexType = MTLIndexType.UInt32,
			TriangleCount = descriptor.TriangleCount,
			Opaque = true
		};

		var primitiveDescriptor = new MTLPrimitiveAccelerationStructureDescriptor
		{
			GeometryDescriptors = CreateNativeArray((IntPtr)geometryDescriptor),
			Usage = MTLAccelerationStructureUsage.PreferFastIntersection
		};

		var sizes = _device.AccelerationStructureSizes(primitiveDescriptor);
		var accelerationStructure = _device.NewAccelerationStructure(sizes.accelerationStructureSize);
		if (accelerationStructure.NativePtr == IntPtr.Zero)
		{
			throw new InvalidOperationException("Failed to create Metal bottom-level acceleration structure.");
		}

		var scratchBuffer = _device.NewBuffer(
			Math.Max(sizes.buildScratchBufferSize, 1),
			MTLResourceOptions.ResourceStorageModePrivate);
		if (scratchBuffer.NativePtr == IntPtr.Zero)
		{
			accelerationStructure.Dispose();
			throw new InvalidOperationException("Failed to create Metal BLAS scratch buffer.");
		}

		var buildFence = _device.NewFence;
		if (buildFence.NativePtr == IntPtr.Zero)
		{
			scratchBuffer.Dispose();
			accelerationStructure.Dispose();
			throw new InvalidOperationException("Failed to create Metal BLAS build fence.");
		}

		return new MetalBottomLevelAccelerationStructure(
			null,
			descriptor,
			primitiveDescriptor,
			accelerationStructure,
			scratchBuffer,
			buildFence);
	}

	public IGfxTopLevelAccelerationStructure CreateTopLevelAccelerationStructure(
		in TopLevelAccelerationStructureDescriptor descriptor)
	{
		if (_device.SupportsRaytracing == false)
		{
			throw new NotSupportedException("The current Metal device does not support ray tracing.");
		}

		var instanceDescriptorSize = (ulong)Marshal.SizeOf<MetalAccelerationStructureInstanceDescriptorData>();
		var instanceDescriptorBuffers = new MTLBuffer[GpuDrawResources.MaxFramesInFlight];
		for (var i = 0; i < instanceDescriptorBuffers.Length; i++)
		{
			instanceDescriptorBuffers[i] = _device.NewBuffer(
				Math.Max((ulong)descriptor.MaxInstanceCount * instanceDescriptorSize, 1),
				MTLResourceOptions.ResourceStorageModeShared);
			if (instanceDescriptorBuffers[i].NativePtr == IntPtr.Zero)
			{
				DisposeBuffers(instanceDescriptorBuffers);
				throw new InvalidOperationException("Failed to create Metal TLAS instance descriptor buffer.");
			}
		}

		var instanceDescriptor = new MTLInstanceAccelerationStructureDescriptor
		{
			InstanceCount = descriptor.MaxInstanceCount,
			InstanceDescriptorBuffer = instanceDescriptorBuffers[0],
			InstanceDescriptorStride = instanceDescriptorSize,
			InstanceDescriptorType = MTLAccelerationStructureInstanceDescriptorType.Default,
			Usage = MTLAccelerationStructureUsage.PreferFastIntersection
		};

		var sizes = _device.AccelerationStructureSizes(instanceDescriptor);
		var accelerationStructure = _device.NewAccelerationStructure(sizes.accelerationStructureSize);
		if (accelerationStructure.NativePtr == IntPtr.Zero)
		{
			DisposeBuffers(instanceDescriptorBuffers);
			throw new InvalidOperationException("Failed to create Metal top-level acceleration structure.");
		}

		var scratchBuffer = _device.NewBuffer(
			Math.Max(sizes.buildScratchBufferSize, 1),
			MTLResourceOptions.ResourceStorageModePrivate);
		if (scratchBuffer.NativePtr == IntPtr.Zero)
		{
			accelerationStructure.Dispose();
			DisposeBuffers(instanceDescriptorBuffers);
			throw new InvalidOperationException("Failed to create Metal TLAS scratch buffer.");
		}

		var buildFence = _device.NewFence;
		if (buildFence.NativePtr == IntPtr.Zero)
		{
			scratchBuffer.Dispose();
			accelerationStructure.Dispose();
			DisposeBuffers(instanceDescriptorBuffers);
			throw new InvalidOperationException("Failed to create Metal TLAS build fence.");
		}

		return new MetalTopLevelAccelerationStructure(
			null,
			descriptor,
			instanceDescriptor,
			accelerationStructure,
			instanceDescriptorBuffers,
			scratchBuffer,
			buildFence);
	}

	private static void DisposeBuffers(MTLBuffer[] buffers)
	{
		foreach (var buffer in buffers)
		{
			if (buffer.NativePtr != IntPtr.Zero)
			{
				buffer.Dispose();
			}
		}
	}

	private static NSArray CreateNativeArray(params IntPtr[] objects)
	{
		var arrayClass = new ObjectiveCClass("NSMutableArray");
		var array = ObjectiveC.IntPtr_objc_msgSend(arrayClass.Alloc(), new Selector("init"));
		for (var i = 0; i < objects.Length; i++)
		{
			if (objects[i] != IntPtr.Zero)
			{
				ObjectiveC.objc_msgSend(array, new Selector("addObject:"), objects[i]);
			}
		}

		return new NSArray(array);
	}

	public IGfxPipeline GetOrCreatePipeline(PipelineKey key, in ShaderBytecodeSet shaders)
	{
		if (_pipelines.TryGetValue(key, out var cached))
		{
			return cached;
		}

		if (key.PassKind == PassKind.Compute)
		{
			if (shaders.Compute is null)
			{
				throw new InvalidOperationException("Compute shader source was not provided.");
			}

			if (shaders.ComputeThreadGroupSize is null)
			{
				throw new InvalidOperationException("Metal compute pipelines require reflected threadgroup size metadata.");
			}

			using var computeLibrary = CreateLibraryFromMetallib(shaders.Compute.Value);
			using var computeEntry = NSStringHelper.From(key.ComputeEntryPoint ?? "CSMain");
			using var function = computeLibrary.NewFunction(computeEntry);
			var pipelineStateError = new NSError(IntPtr.Zero);
			var computeReflection = CreateComputeReflection(function, ref pipelineStateError, out var pipelineState);
			if (pipelineStateError != IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to create Metal compute pipeline state: {pipelineStateError.LocalizedDescription.ToManagedString()}");
			}

			var computeTextureEncoder = CreateArgumentEncoder(function, computeReflection?.Arguments, MetalDescriptorTable.BindlessArgumentBufferIndexTextures);
			var computeRwTextureEncoder = CreateArgumentEncoder(function, computeReflection?.Arguments, MetalDescriptorTable.BindlessArgumentBufferIndexRWTextures);
			var computeSamplerEncoder = CreateArgumentEncoder(function, computeReflection?.Arguments, MetalDescriptorTable.BindlessArgumentBufferIndexSamplers);

			var pipeline = new MetalPipeline(key, PassKind.Compute, default, pipelineState, default,
				computeTextureEncoder, computeRwTextureEncoder, computeSamplerEncoder, key.RenderState,
				shaders.ComputeThreadGroupSize);
			_pipelines[key] = pipeline;
			return pipeline;
		}

		if (shaders.Vertex is null || shaders.Pixel is null)
		{
			throw new InvalidOperationException("Graphics pipeline requires vertex and pixel shader sources.");
		}
		
		var source = shaders.Vertex.Value;
		using var graphicsLibrary = CreateLibraryFromMetallib(source);
		using var vertexEntry = NSStringHelper.From(key.VertexEntryPoint ?? "vertexShader");
		using var fragmentEntry = NSStringHelper.From(key.PixelEntryPoint ?? "fragmentShader");
		using var vertexFunction = graphicsLibrary.NewFunction(vertexEntry);
		using var fragmentFunction = graphicsLibrary.NewFunction(fragmentEntry);

		var pipelineDescriptor = new MTLRenderPipelineDescriptor
		{
			VertexFunction = vertexFunction,
			FragmentFunction = fragmentFunction,
			SupportIndirectCommandBuffers = true
		};

		try
		{
			var formats = key.RenderTargets.Formats.Span;
			for (var i = 0; i < formats.Length; i++)
			{
				var attachment = pipelineDescriptor.ColorAttachments.Object((nuint)i);
				attachment.PixelFormat = ToPixelFormat(formats[i]);
				ApplyBlendState(attachment, key.RenderState.BlendMode);
				pipelineDescriptor.ColorAttachments.SetObject(attachment, (nuint)i);
			}

			if (key.DepthStencil.Format != TextureFormat.Unknown)
			{
				pipelineDescriptor.DepthAttachmentPixelFormat = ToPixelFormat(key.DepthStencil.Format);
			}

			using var vertexDescriptor = CreateVertexDescriptor(key.Layout);
			pipelineDescriptor.VertexDescriptor = vertexDescriptor;

			var renderStateError = new NSError(IntPtr.Zero);
			var renderReflection = CreateRenderReflection(pipelineDescriptor, ref renderStateError, out var renderState);
			if (renderStateError != IntPtr.Zero)
			{
				throw new InvalidOperationException($"Failed to create Metal render pipeline state: {renderStateError.LocalizedDescription.ToManagedString()}");
			}

			var graphicsTextureEncoder = CreateArgumentEncoder(fragmentFunction, renderReflection?.FragmentArguments, MetalDescriptorTable.BindlessArgumentBufferIndexTextures);
			var graphicsSamplerEncoder = CreateArgumentEncoder(fragmentFunction, renderReflection?.FragmentArguments, MetalDescriptorTable.BindlessArgumentBufferIndexSamplers);

			MTLDepthStencilState depthState = default;
			if (key.DepthStencil.Format != TextureFormat.Unknown)
			{
				var depthDescriptor = new MTLDepthStencilDescriptor();
				depthDescriptor.DepthCompareFunction = key.RenderState.DepthTestEnabled
					? ToCompareFunction(key.RenderState.DepthCompare)
					: MTLCompareFunction.Always;
				depthDescriptor.IsDepthWriteEnabled = key.RenderState.DepthWriteEnabled;
				depthState = _device.NewDepthStencilState(depthDescriptor);
				depthDescriptor.Dispose();
			}

			var pipelineObj = new MetalPipeline(key, PassKind.Graphics, renderState, default, depthState,
				graphicsTextureEncoder, default, graphicsSamplerEncoder, key.RenderState);
			_pipelines[key] = pipelineObj;
			return pipelineObj;
		}
		finally
		{
			pipelineDescriptor.Dispose();
		}
	}

	public void ClearPipelineCache()
	{
		foreach (var pipeline in _pipelines.Values)
		{
			if (pipeline.RenderPipelineState.NativePtr != IntPtr.Zero) pipeline.RenderPipelineState.Dispose();
			if (pipeline.ComputePipelineState.NativePtr != IntPtr.Zero) pipeline.ComputePipelineState.Dispose();
			if (pipeline.DepthStencilState.NativePtr != IntPtr.Zero) pipeline.DepthStencilState.Dispose();
			if (pipeline.TextureEncoder.NativePtr != IntPtr.Zero) pipeline.TextureEncoder.Dispose();
			if (pipeline.RWTextureEncoder.NativePtr != IntPtr.Zero) pipeline.RWTextureEncoder.Dispose();
			if (pipeline.SamplerEncoder.NativePtr != IntPtr.Zero) pipeline.SamplerEncoder.Dispose();
		}
		_pipelines.Clear();
	}

	public IGfxDescriptorSetBuilder CreateDescriptorSetBuilder()
	{
		throw new NotSupportedException("Descriptor sets are not supported in the Metal backend.");
	}

	public bool ReturnTexture(IGfxTexture texture, ResourceState lastKnownState)
	{
		if (texture is not MetalTexture metalTexture || metalTexture.IsDisposed)
		{
			return false;
		}

		// Resize-heavy workloads (editor scene viewport) can generate many unique descriptors.
		// Keep the pool bounded so descriptor-table high-water does not grow unbounded.
		if (_pooledTextureCount >= MaxPooledTextures)
		{
			metalTexture.Dispose();
			return true;
		}

		var key = new TexturePoolKey(metalTexture.Descriptor);
		if (_texturePool.TryGetValue(key, out var pool) == false)
		{
			pool = new Stack<MetalTexture>();
			_texturePool[key] = pool;
		}

		if (pool.Count >= MaxPooledTexturesPerDescriptor)
		{
			metalTexture.Dispose();
			return true;
		}

		pool.Push(metalTexture);
		_pooledTextureCount++;
		return true;
	}

	public void ClearTexturePool()
	{
		foreach (var (_, pool) in _texturePool)
		{
			while (pool.Count > 0)
			{
				pool.Pop().Dispose();
			}
		}

		_texturePool.Clear();
		_pooledTextureCount = 0;
	}

	private MTLLibrary CreateLibraryFromMetallib(ReadOnlyMemory<byte> metallibBytes)
	{
		var cacheKey = Convert.ToHexString(SHA256.HashData(metallibBytes.Span)).ToLowerInvariant();
		var metallibPath = Path.Combine(_metallibCacheDirectory, $"{cacheKey}.metallib");
		if (File.Exists(metallibPath) == false)
		{
			var tempPath = $"{metallibPath}.tmp-{Guid.NewGuid():N}";
			File.WriteAllBytes(tempPath, metallibBytes.ToArray());
			File.Move(tempPath, metallibPath, overwrite: true);
		}

		var libraryError = new NSError(IntPtr.Zero);
		using var libraryPath = NSStringHelper.From(metallibPath);
		var library = _device.NewLibrary(libraryPath, ref libraryError);
		if (libraryError != IntPtr.Zero)
		{
			throw new InvalidOperationException($"Failed to create Metal library: {libraryError.LocalizedDescription.ToManagedString()}");
		}

		return library;
	}

	private MTLComputePipelineReflection? CreateComputeReflection(
		MTLFunction function,
		ref NSError error,
		out MTLComputePipelineState pipelineState)
	{
		var reflectionStorage = AllocateReflectionStorage();
		pipelineState = _device.NewComputePipelineState(function, MTLPipelineOption.ArgumentInfo, reflectionStorage, ref error);
		return ReadComputeReflection(reflectionStorage);
	}

	private MTLRenderPipelineReflection? CreateRenderReflection(
		MTLRenderPipelineDescriptor descriptor,
		ref NSError error,
		out MTLRenderPipelineState pipelineState)
	{
		var reflectionStorage = AllocateReflectionStorage();
		pipelineState = _device.NewRenderPipelineState(descriptor, MTLPipelineOption.ArgumentInfo, reflectionStorage, ref error);
		return ReadRenderReflection(reflectionStorage);
	}

	private static IntPtr AllocateReflectionStorage()
	{
		var storage = Marshal.AllocHGlobal(IntPtr.Size);
		Marshal.WriteIntPtr(storage, IntPtr.Zero);
		return storage;
	}

	private static MTLComputePipelineReflection? ReadComputeReflection(IntPtr storage)
	{
		var reflectionPtr = Marshal.ReadIntPtr(storage);
		Marshal.FreeHGlobal(storage);
		return reflectionPtr == IntPtr.Zero ? null : new MTLComputePipelineReflection(reflectionPtr);
	}

	private static MTLRenderPipelineReflection? ReadRenderReflection(IntPtr storage)
	{
		var reflectionPtr = Marshal.ReadIntPtr(storage);
		Marshal.FreeHGlobal(storage);
		return reflectionPtr == IntPtr.Zero ? null : new MTLRenderPipelineReflection(reflectionPtr);
	}

	private static MTLArgumentEncoder CreateArgumentEncoder(
		MTLFunction function,
		NSArray? arguments,
		int bufferIndex)
	{
		if (arguments is null || HasArgumentBuffer(arguments.Value, (ulong)bufferIndex) == false)
		{
			return default;
		}

		return function.NewArgumentEncoder((ulong)bufferIndex);
	}

	private static bool HasArgumentBuffer(NSArray arguments, ulong bufferIndex)
	{
		var count = arguments.Count;
		for (ulong i = 0; i < count; i++)
		{
			var argumentPtr = arguments.Object(i);
			if (argumentPtr == IntPtr.Zero)
			{
				continue;
			}

			var argument = new MTLArgument(argumentPtr);
			if (argument.Type == MTLArgumentType.Buffer &&
			    argument.Index == bufferIndex &&
			    argument.BufferPointerType.ElementIsArgumentBuffer)
			{
				return true;
			}
		}

		return false;
	}

	private static MTLCompareFunction ToCompareFunction(DepthCompare compare) => compare switch
	{
		DepthCompare.Less => MTLCompareFunction.Less,
		DepthCompare.Greater => MTLCompareFunction.Greater,
		_ => throw new ArgumentOutOfRangeException(nameof(compare), compare, null)
	};

	private static MTLPixelFormat ToPixelFormat(TextureFormat format, bool isSrgb = false) => format switch
	{
		TextureFormat.Bgra8Unorm => isSrgb ? MTLPixelFormat.BGRA8UnormsRGB : MTLPixelFormat.BGRA8Unorm,
		TextureFormat.Rgba8Unorm => isSrgb ? MTLPixelFormat.RGBA8UnormsRGB : MTLPixelFormat.RGBA8Unorm,
		TextureFormat.Rgba8Uint => MTLPixelFormat.RGBA8Uint,
		TextureFormat.R16Unorm => MTLPixelFormat.R16Unorm,
		TextureFormat.Rg16Float => MTLPixelFormat.RG16Float,
		TextureFormat.Rgba16Float => MTLPixelFormat.RGBA16Float,
		TextureFormat.R32Float => MTLPixelFormat.R32Float,
		TextureFormat.Rg32Float => MTLPixelFormat.RG32Float,
		TextureFormat.R32Uint => MTLPixelFormat.R32Uint,
		TextureFormat.D32Float => MTLPixelFormat.Depth32Float,
		TextureFormat.Bc1Unorm => isSrgb ? MTLPixelFormat.BC1RGBAsRGB : MTLPixelFormat.BC1RGBA,
		TextureFormat.Bc3Unorm => isSrgb ? MTLPixelFormat.BC3RGBAsRGB : MTLPixelFormat.BC3RGBA,
		TextureFormat.Bc4Unorm => MTLPixelFormat.BC4RUnorm,
		TextureFormat.Bc5Unorm => MTLPixelFormat.BC5RGUnorm,
		TextureFormat.Bc6hUfloat => MTLPixelFormat.BC6HRGBUfloat,
		TextureFormat.Astc4x4Unorm => isSrgb ? MTLPixelFormat.ASTC4x4sRGB : MTLPixelFormat.ASTC4x4LDR,
		TextureFormat.Unknown => MTLPixelFormat.Invalid,
		_ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported texture format.")
	};

	private static MTLTextureUsage ToUsage(TextureUsage usage)
	{
		var result = MTLTextureUsage.ShaderRead;
		if ((usage & TextureUsage.RenderTarget) != 0 || (usage & TextureUsage.DepthStencil) != 0)
		{
			result |= MTLTextureUsage.RenderTarget;
		}
		if ((usage & TextureUsage.UnorderedAccess) != 0)
		{
			result |= MTLTextureUsage.ShaderWrite;
		}

		return result;
	}

	private static MTLVertexDescriptor CreateVertexDescriptor(GraphicsLayoutKind layout)
	{
		var descriptor = new MTLVertexDescriptor();
		var attributes = descriptor.Attributes;
		var layouts = descriptor.Layouts;

		switch (layout)
		{
			case GraphicsLayoutKind.Skybox:
			{
				var position = attributes.Object(0);
				position.Format = MTLVertexFormat.Float4;
				position.Offset = 0;
				position.BufferIndex = 0;
				attributes.SetObject(position, 0);

				var layoutDesc = layouts.Object(0);
				layoutDesc.Stride = 52;
				layoutDesc.StepFunction = MTLVertexStepFunction.PerVertex;
				layoutDesc.StepRate = 1;
				layouts.SetObject(layoutDesc, 0);
				break;
			}
			case GraphicsLayoutKind.ImGui:
			{
				var position = attributes.Object(0);
				position.Format = MTLVertexFormat.Float2;
				position.Offset = 0;
				position.BufferIndex = 2;
				attributes.SetObject(position, 0);

				var uv = attributes.Object(1);
				uv.Format = MTLVertexFormat.Float2;
				uv.Offset = 8;
				uv.BufferIndex = 2;
				attributes.SetObject(uv, 1);

				var color = attributes.Object(2);
				color.Format = MTLVertexFormat.UChar4Normalized;
				color.Offset = 16;
				color.BufferIndex = 2;
				attributes.SetObject(color, 2);

				var layoutDesc = layouts.Object(2);
				layoutDesc.Stride = 20;
				layoutDesc.StepFunction = MTLVertexStepFunction.PerVertex;
				layoutDesc.StepRate = 1;
				layouts.SetObject(layoutDesc, 2);
				break;
			}
			case GraphicsLayoutKind.Material:
			case GraphicsLayoutKind.Default:
			default:
			{
				var position = attributes.Object(0);
				position.Format = MTLVertexFormat.Float3;
				position.Offset = 0;
				position.BufferIndex = 0;
				attributes.SetObject(position, 0);

				var normal = attributes.Object(1);
				normal.Format = MTLVertexFormat.Float3;
				normal.Offset = 12;
				normal.BufferIndex = 0;
				attributes.SetObject(normal, 1);

				var uv = attributes.Object(2);
				uv.Format = MTLVertexFormat.Float2;
				uv.Offset = 24;
				uv.BufferIndex = 0;
				attributes.SetObject(uv, 2);

				var tangent = attributes.Object(3);
				tangent.Format = MTLVertexFormat.Float4;
				tangent.Offset = 32;
				tangent.BufferIndex = 0;
				attributes.SetObject(tangent, 3);

				var layoutDesc = layouts.Object(0);
				layoutDesc.Stride = 48;
				layoutDesc.StepFunction = MTLVertexStepFunction.PerVertex;
				layoutDesc.StepRate = 1;
				layouts.SetObject(layoutDesc, 0);
				break;
			}
		}

		return descriptor;
	}

	private static void ApplyBlendState(MTLRenderPipelineColorAttachmentDescriptor attachment, BlendMode blendMode)
	{
        switch (blendMode)
        {
            case BlendMode.Additive:
                attachment.IsBlendingEnabled = true;
                attachment.RgbBlendOperation = MTLBlendOperation.Add;
                attachment.AlphaBlendOperation = MTLBlendOperation.Add;
                attachment.SourceRGBBlendFactor = MTLBlendFactor.One;
                attachment.DestinationRGBBlendFactor = MTLBlendFactor.One;
                attachment.SourceAlphaBlendFactor = MTLBlendFactor.One;
                attachment.DestinationAlphaBlendFactor = MTLBlendFactor.One;
                attachment.WriteMask = MTLColorWriteMask.All;
                break;
            case BlendMode.AlphaBlend:
                attachment.IsBlendingEnabled = true;
                attachment.RgbBlendOperation = MTLBlendOperation.Add;
                attachment.AlphaBlendOperation = MTLBlendOperation.Add;
                attachment.SourceRGBBlendFactor = MTLBlendFactor.SourceAlpha;
                attachment.DestinationRGBBlendFactor = MTLBlendFactor.OneMinusSourceAlpha;
                attachment.SourceAlphaBlendFactor = MTLBlendFactor.One;
                attachment.DestinationAlphaBlendFactor = MTLBlendFactor.OneMinusSourceAlpha;
                attachment.WriteMask = MTLColorWriteMask.All;
                break;
            case BlendMode.Opaque:
            default:
                attachment.IsBlendingEnabled = false;
                attachment.WriteMask = MTLColorWriteMask.All;
                break;
        }
	}
}
