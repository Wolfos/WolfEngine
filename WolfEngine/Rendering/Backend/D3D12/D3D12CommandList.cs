using System.Text;
using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
using Silk.NET.Maths;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Profiling;

using AbstractionViewport = WolfEngine.Rendering.Abstraction.Viewport;
using AbstractionVertexBufferView = WolfEngine.Rendering.Abstraction.VertexBufferView;
using AbstractionIndexBufferView = WolfEngine.Rendering.Abstraction.IndexBufferView;
using AbstractionDrawArguments = WolfEngine.Rendering.Abstraction.DrawArguments;
using D3D12Api = Silk.NET.Direct3D12.D3D12;

namespace WolfEngine.Rendering.Backend.D3D12;

internal unsafe class D3D12CommandList : IGfxCommandList, IDisposable
{
	private readonly D3D12Device _owner;
	private readonly CpuDescriptorHandle[] _currentRtvHandles = new CpuDescriptorHandle[8];
	private readonly List<D3D12ConstantUploadPage> _constantUploadPages = new();
	private D3D12DescriptorTable? _bindlessTable;
	private D3D12ConstantUploadPage? _currentConstantUploadPage;
	private PassKind? _activePipelineKind;
	private uint _currentRtvCount;
	private CpuDescriptorHandle? _currentDsvHandle;
	private ulong _currentConstantUploadOffset;
	private bool _isClosed;
	private bool _bindlessHeapsDirty = true;
	private const ulong MinimumBuildScratchBytes = 4UL * 1024 * 1024;
	private D3D12BufferAllocation? _buildScratch;
	private readonly List<D3D12BufferAllocation> _outgrownBuildScratch = new();
	// Bottom-level builds recorded since the last barrier on every UAV access each take their own range of the scratch,
	// from here on, so the GPU can run them at once. The barrier comes before anything that reads what they built: the
	// TLAS build, a build that needs scratch already taken, or one of a structure already built since.
	private ulong _buildScratchCursor;
	private bool _bottomLevelBuildsUnordered;
	private readonly HashSet<ulong> _unorderedBuildResults = new();
	// Compacted sizes the list's bottom-level builds report, one slot each, read back once the GPU has finished the
	// list. The pages stay with the list from one recording to the next.
	private readonly List<PostbuildInfoPage> _postbuildInfoPages = new();
	private readonly List<(D3D12BottomLevelAccelerationStructure Structure, int BuildGeneration)> _postbuildInfoEntries = new();
	// Compaction copies recorded since the last barrier on every UAV access; the next TLAS build waits for them.
	private bool _compactionCopiesUnordered;
	private D3D12GpuProfilerBackend? _gpuProfiler;
	private readonly List<GpuPassCaptureRange> _gpuPassCaptures = new();
	private readonly List<D3D12GpuProfilerBackend.TimestampBlock> _gpuTimestampBlocks = new();
	private readonly List<GpuTimestampScope> _gpuTimestampScopes = new();
	private D3D12GpuProfilerBackend.TimestampBlock? _activeGpuBlock;
	private uint _activeGpuStartIndex;
	private string? _activeGpuScopeName;
	// The bound pipeline's scope name. Acceleration structure work binds no pipeline but gets a scope of its own, so
	// the next draw or dispatch, which runs with the pipeline still bound, goes back to this name.
	private string? _boundPipelineGpuScopeName;
	private bool _gpuProfilingFailed;
	// Latched per recording: toggling the marker flag mid-frame must not leave BeginEvent/EndEvent unpaired.
	private bool _markersEnabled = GraphicsConfig.ShouldEmitGpuMarkers();

	// PIX event blob encoding, mirroring WinPixEventRuntime's pix3.h.
	private const uint PixEventBlobVersion = 2;
	private const int PixBlobQwords = 64;
	private const int PixReservedTailQwords = 2;
	private const ulong PixEventTypeBeginNoArgs = 0x002;
	private const ulong PixEventTypeMask = 0x3FF;
	private const int PixEventTypeBitShift = 10;
	private const ulong PixEventColorDefault = 0;
	// PIXEncodeStringInfo(alignment: 0, copyChunkSize: 8, isANSI: true, isShortcut: false).
	private const ulong PixStringInfoAnsiChunk8 = (8UL << 55) | (1UL << 54);

	public D3D12CommandList(
		D3D12Device owner,
		CommandListType type,
		ComPtr<ID3D12CommandAllocator> allocator,
		ComPtr<ID3D12GraphicsCommandList> commandList)
	{
		_owner = owner;
		Type = type;
		Allocator = allocator;
		CommandList = commandList;
	}

	public CommandListType Type { get; }

	public ComPtr<ID3D12CommandAllocator> Allocator { get; }

	public ComPtr<ID3D12GraphicsCommandList> CommandList { get; }

	public ID3D12GraphicsCommandList* NativeCommandList => CommandList.Handle;

	public GraphicsBackendKind BackendKind => GraphicsBackendKind.D3D12;

	public void Close()
	{
		if (_isClosed)
		{
			return;
		}

		CloseGpuScope();
		CloseGpuPassCapture();
		// What reads the structures built last may come in a later list.
		if (_bottomLevelBuildsUnordered)
		{
			InsertUavBarrier(null);
		}

		CopyPostbuildInfoToReadback();
		for (var i = 0; i < _gpuTimestampBlocks.Count; i++)
		{
			var block = _gpuTimestampBlocks[i];
			if (block.UsedSamples > 0)
			{
				CommandList.ResolveQueryData(
					block.Heap,
					QueryType.Timestamp,
					0,
					block.UsedSamples,
					block.Readback.Resource,
					0);
			}
		}
		SilkMarshal.ThrowHResult(CommandList.Close());
		_isClosed = true;
	}

	public void Dispose()
	{
		RecycleConstantUploadPages();
		ReleaseBuildScratch();
		_postbuildInfoEntries.Clear();
		for (var i = 0; i < _postbuildInfoPages.Count; i++)
		{
			_postbuildInfoPages[i].Dispose();
		}

		_postbuildInfoPages.Clear();
		CommandList.Dispose();
		Allocator.Dispose();
	}

	public void Reset()
	{
		SilkMarshal.ThrowHResult(Allocator.Reset());
		SilkMarshal.ThrowHResult(CommandList.Reset(Allocator, (ID3D12PipelineState*)null));
		_isClosed = false;
		// A list recorded but never submitted reports nothing; a submitted one was read in CompletePostbuildInfo.
		_postbuildInfoEntries.Clear();
		_compactionCopiesUnordered = false;
		_bottomLevelBuildsUnordered = false;
		_unorderedBuildResults.Clear();
		_buildScratchCursor = 0;
		_currentRtvCount = 0;
		_currentDsvHandle = null;
		_activePipelineKind = null;
		_bindlessHeapsDirty = true;
		_currentConstantUploadPage = null;
		_currentConstantUploadOffset = 0;
		_gpuProfiler = null;
		_gpuPassCaptures.Clear();
		_gpuTimestampScopes.Clear();
		_gpuTimestampBlocks.Clear();
		_activeGpuBlock = null;
		_activeGpuScopeName = null;
		_boundPipelineGpuScopeName = null;
		_gpuProfilingFailed = false;
		_markersEnabled = GraphicsConfig.ShouldEmitGpuMarkers();
	}

	internal void SetDebugName(string name)
	{
		// Debug names are diagnostic metadata and must never turn a renderable frame into a failure.
		_ = CommandList.SetName(name);
	}

	public void BeginEvent(string name)
	{
		if (_markersEnabled == false)
		{
			return;
		}

		var blob = stackalloc ulong[PixBlobQwords];
		var payloadQwords = EncodePixBeginEvent(blob, name);
		CommandList.BeginEvent(PixEventBlobVersion, blob, (uint)(payloadQwords * sizeof(ulong)));
	}

	public void EndEvent()
	{
		if (_markersEnabled)
		{
			CommandList.EndEvent();
		}
	}

	/// <summary>
	/// Writes a WinPixEventRuntime "PIX3 blob" describing a no-argument begin-event, the payload format
	/// ID3D12GraphicsCommandList::BeginEvent expects when Metadata is <see cref="PixEventBlobVersion"/>.
	/// A payload the runtime cannot parse is discarded silently while the matching EndEvent still counts,
	/// so a raw string here does not merely render badly - it unbalances the queue's event nesting and the
	/// debug layer reports "PixEndEvent occurrences ... exceed PixBeginEvent occurrences".
	/// Returns the number of qwords to report as the payload size.
	/// </summary>
	private static int EncodePixBeginEvent(ulong* blob, string name)
	{
		var limit = PixBlobQwords - PixReservedTailQwords;
		var index = 0;

		blob[index++] = (PixEventTypeBeginNoArgs & PixEventTypeMask) << PixEventTypeBitShift;
		blob[index++] = PixEventColorDefault;
		blob[index++] = PixStringInfoAnsiChunk8;

		// The name is packed eight bytes per qword, little-endian and NUL terminated. A name that exactly
		// fills its last qword still gets a following all-zero qword, matching pix3.h's copy loop.
		var nameBytes = Encoding.UTF8.GetBytes(name);
		var offset = 0;
		while (index < limit)
		{
			var chunk = 0UL;
			var terminated = false;
			for (var i = 0; i < sizeof(ulong); i++)
			{
				if (offset >= nameBytes.Length)
				{
					terminated = true;
					break;
				}

				chunk |= (ulong)nameBytes[offset++] << (i * 8);
			}

			blob[index++] = chunk;
			if (terminated)
			{
				break;
			}
		}

		// End-of-payload marker. pix3.h deliberately leaves this outside the reported size, which is why
		// the buffer keeps PixReservedTailQwords of slack beyond the limit above.
		blob[index] = 0UL;
		return index;
	}

	public void BeginPass(in PassTargets targets, in AbstractionViewport viewport)
	{
		var nativeViewport = new Silk.NET.Direct3D12.Viewport
		{
			TopLeftX = viewport.X,
			TopLeftY = viewport.Y,
			Width = viewport.Width,
			Height = viewport.Height,
			MinDepth = viewport.MinDepth,
			MaxDepth = viewport.MaxDepth
		};

		CommandList.RSSetViewports(1, &nativeViewport);

		var left = (int)Math.Floor(viewport.X);
		var top = (int)Math.Floor(viewport.Y);
		var right = (int)Math.Ceiling(viewport.X + viewport.Width);
		var bottom = (int)Math.Ceiling(viewport.Y + viewport.Height);
		var scissor = new Box2D<int>(left, top, right, bottom);
		CommandList.RSSetScissorRects(1, &scissor);

		var colorCount = targets.ColorAttachments.Count;
		_currentRtvCount = (uint)colorCount;
		CpuDescriptorHandle* dsvHandle = null;
		CpuDescriptorHandle depthStorage = default;
		if (targets.DepthAttachment is DepthTargetBinding depthBinding)
		{
			if (depthBinding.Texture is not ID3D12BackendTexture depthTexture ||
			    depthTexture.DepthStencilView is null)
			{
				throw new InvalidOperationException("Depth attachment was not provided by the Direct3D12 backend.");
			}

			depthStorage = depthTexture.DepthStencilView.Value;
			dsvHandle = &depthStorage;
			_currentDsvHandle = depthStorage;
		}
		else
		{
			_currentDsvHandle = null;
		}

		var singleHandle = new Bool32(0);
		if (colorCount > 0)
		{
			Span<CpuDescriptorHandle> rtvSpan = stackalloc CpuDescriptorHandle[colorCount];
			for (var i = 0; i < colorCount; i++)
			{
				if (targets.ColorAttachments[i].Texture is not ID3D12BackendTexture texture ||
				    texture.RenderTargetView is null)
				{
					throw new InvalidOperationException(
						"Render target attachment was not provided by the Direct3D12 backend.");
				}

				rtvSpan[i] = texture.RenderTargetView.Value;
				_currentRtvHandles[i] = rtvSpan[i];
			}

			fixed (CpuDescriptorHandle* rtvPtr = rtvSpan)
			{
				CommandList.OMSetRenderTargets((uint)colorCount, rtvPtr, singleHandle, dsvHandle);
			}

			return;
		}

		CommandList.OMSetRenderTargets(0, (CpuDescriptorHandle*)null, singleHandle, dsvHandle);
		_currentRtvCount = 0;
	}

	public void EndPass()
	{
		_currentRtvCount = 0;
		_currentDsvHandle = null;
	}

	public void BindPipeline(IGfxPipeline pipeline)
	{
		if (_gpuProfiler is not null && _gpuProfilingFailed == false)
		{
			_boundPipelineGpuScopeName = GpuProfileNames.FromPipeline(pipeline.Key);
			BeginGpuScope(_boundPipelineGpuScopeName);
		}

		if (pipeline is not D3D12Pipeline nativePipeline)
		{
			throw new InvalidOperationException("Pipeline was not created by the Direct3D12 backend.");
		}

		CommandList.SetPipelineState(nativePipeline.PipelineState.Handle);
		_activePipelineKind = nativePipeline.Kind;

		if (nativePipeline.Kind == PassKind.Graphics)
		{
			CommandList.SetGraphicsRootSignature(nativePipeline.RootSignature.Handle);
		}
		else
		{
			CommandList.SetComputeRootSignature(nativePipeline.RootSignature.Handle);
		}

		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();
	}

	internal void AttachGpuProfiler(D3D12GpuProfilerBackend profiler, GpuProfilePassCapture passCapture)
	{
		CloseGpuScope();
		CloseGpuPassCapture();
		if (_gpuProfiler is not null && ReferenceEquals(_gpuProfiler, profiler) == false)
		{
			throw new InvalidOperationException("A command list cannot use multiple GPU profiler backends.");
		}
		_gpuProfiler = profiler;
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
				var blockResults = new Dictionary<D3D12GpuProfilerBackend.TimestampBlock, ulong[]>(_gpuTimestampBlocks.Count);
				for (var i = 0; i < _gpuTimestampBlocks.Count; i++)
				{
					blockResults[_gpuTimestampBlocks[i]] = _gpuTimestampBlocks[i].ReadResults();
				}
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
						var values = blockResults[scope.Block];
						scopes.Add(GpuProfileScope.FromTimestamps(
							scope.Name,
							values[scope.StartIndex],
							values[scope.EndIndex],
							_gpuProfiler.TimestampFrequency));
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
			_gpuProfiler.ReturnBlocks(_gpuTimestampBlocks);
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

	/// <summary>Times what follows under <paramref name="name"/>, until the next scope starts or the list closes.</summary>
	private void BeginGpuScope(string name)
	{
		if (_gpuProfiler is null || _gpuProfilingFailed)
		{
			return;
		}
		CloseGpuScope();
		D3D12GpuProfilerBackend.TimestampBlock block;
		try
		{
			block = GetGpuTimestampBlock();
		}
		catch (Exception exception)
		{
			_gpuProfiler.ReportFailure(exception);
			_gpuProfilingFailed = true;
			return;
		}
		_activeGpuStartIndex = block.UsedSamples++;
		CommandList.EndQuery(block.Heap, QueryType.Timestamp, _activeGpuStartIndex);
		_activeGpuBlock = block;
		_activeGpuScopeName = name;
	}

	/// <summary>
	/// Times acceleration structure work under its own name rather than the pipeline bound before it, which it does not
	/// use: <see cref="GpuProfileNames.AccelerationStructures"/> for bottom-level work, or
	/// <see cref="GpuProfileNames.TopLevelAccelerationStructure"/>. Consecutive work of one kind shares a scope.
	/// </summary>
	private void BeginAccelerationStructureGpuScope(string name = GpuProfileNames.AccelerationStructures)
	{
		if (_gpuProfiler is null || _gpuProfilingFailed || ReferenceEquals(_activeGpuScopeName, name))
		{
			return;
		}

		BeginGpuScope(name);
	}

	/// <summary>Before a draw or dispatch: times it under the bound pipeline again after acceleration structure work.</summary>
	private void ResumePipelineGpuScope()
	{
		if (_boundPipelineGpuScopeName is not null &&
		    (ReferenceEquals(_activeGpuScopeName, GpuProfileNames.AccelerationStructures) ||
		     ReferenceEquals(_activeGpuScopeName, GpuProfileNames.TopLevelAccelerationStructure)))
		{
			BeginGpuScope(_boundPipelineGpuScopeName);
		}
	}

	private void CloseGpuScope()
	{
		if (_activeGpuBlock is null || _activeGpuScopeName is null)
		{
			return;
		}
		var endIndex = _activeGpuBlock.UsedSamples++;
		CommandList.EndQuery(_activeGpuBlock.Heap, QueryType.Timestamp, endIndex);
		_gpuTimestampScopes.Add(new GpuTimestampScope(
			_activeGpuScopeName,
			_activeGpuBlock,
			_activeGpuStartIndex,
			endIndex));
		_activeGpuBlock = null;
		_activeGpuScopeName = null;
	}

	private D3D12GpuProfilerBackend.TimestampBlock GetGpuTimestampBlock()
	{
		if (_gpuTimestampBlocks.Count == 0 ||
		    _gpuTimestampBlocks[^1].UsedSamples + 2 > D3D12GpuProfilerBackend.SamplesPerBlock)
		{
			_gpuTimestampBlocks.Add(_gpuProfiler!.RentBlock());
		}
		return _gpuTimestampBlocks[^1];
	}

	private readonly record struct GpuTimestampScope(
		string Name,
		D3D12GpuProfilerBackend.TimestampBlock Block,
		uint StartIndex,
		uint EndIndex);

	private readonly record struct GpuPassCaptureRange(
		GpuProfilePassCapture Capture,
		int ScopeStart,
		int ScopeEndExclusive);

	public void SetBindlessTable(IGfxDescriptorTable table)
	{
		if (table is not D3D12DescriptorTable d3d12Table)
		{
			throw new InvalidOperationException("Bindless table was not created by the Direct3D12 backend.");
		}

		_bindlessTable = d3d12Table;
		_bindlessHeapsDirty = true;
		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();
	}

	public void BindGraphicsDescriptorSet(uint slot, IGfxDescriptorSet descriptorSet)
	{
		if (descriptorSet is not D3D12DescriptorSet d3dDescriptorSet)
		{
			throw new InvalidOperationException("Descriptor set was not created by the Direct3D12 backend.");
		}

		var heapPtr = stackalloc ID3D12DescriptorHeap*[1];
		heapPtr[0] = d3dDescriptorSet.DescriptorHeap.Handle;
		CommandList.SetDescriptorHeaps(1, heapPtr);
		_bindlessHeapsDirty = true;

		var handle = d3dDescriptorSet.GetGpuHandle(0);
		CommandList.SetGraphicsRootDescriptorTable(slot, handle);
	}

	public void BindComputeDescriptorSet(uint slot, IGfxDescriptorSet descriptorSet)
	{
		if (descriptorSet is not D3D12DescriptorSet d3dDescriptorSet)
		{
			throw new InvalidOperationException("Descriptor set was not created by the Direct3D12 backend.");
		}

		var heapPtr = stackalloc ID3D12DescriptorHeap*[1];
		heapPtr[0] = d3dDescriptorSet.DescriptorHeap.Handle;
		CommandList.SetDescriptorHeaps(1, heapPtr);
		_bindlessHeapsDirty = true;

		var handle = d3dDescriptorSet.GetGpuHandle(0);
		CommandList.SetComputeRootDescriptorTable(slot, handle);
	}

	public void BindConstantBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0)
	{
		if (_activePipelineKind != PassKind.Graphics)
		{
			throw new InvalidOperationException("BindConstantBuffer requires a bound graphics pipeline on the D3D12 backend.");
		}

		if (buffer is not D3D12Buffer d3d12Buffer)
		{
			throw new InvalidOperationException("Buffer was not created by the Direct3D12 backend.");
		}

		var resource = d3d12Buffer.Resource.Handle;
		if (resource is null)
		{
			throw new InvalidOperationException("Buffer resource was null.");
		}

		var gpuAddress = resource->GetGPUVirtualAddress() + offset;
		if (D3D12RootBindings.TryGetGraphicsSrvIndex(slot, out var srvRootIndex))
		{
			if (d3d12Buffer.IsCpuWritableDirect == false)
			{
				TransitionBufferIfNeeded(
					d3d12Buffer,
					ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource);
			}

			CommandList.SetGraphicsRootShaderResourceView(srvRootIndex, gpuAddress);
			return;
		}

		if (D3D12RootBindings.TryGetGraphicsCbvIndex(slot, out var cbvRootIndex))
		{
			if (d3d12Buffer.IsCpuWritableDirect == false)
			{
				TransitionBufferIfNeeded(d3d12Buffer, ResourceStates.VertexAndConstantBuffer);
			}

			CommandList.SetGraphicsRootConstantBufferView(cbvRootIndex, gpuAddress);
			return;
		}

		throw new InvalidOperationException(BuildUnmappedGraphicsRegisterMessage(slot));
	}

	/// <summary>
	/// The graphics root signature is a fixed table of registers, so an unmapped one has no root
	/// parameter to bind to. Treating the register as a root parameter index silently writes over an
	/// unrelated binding, so fail loudly instead - the shader and <see cref="D3D12RootBindings"/> have
	/// to be brought back into agreement.
	/// </summary>
	private static string BuildUnmappedGraphicsRegisterMessage(uint slot) =>
		$"Graphics register {slot} is not part of the D3D12 graphics root signature. Add it to " +
		$"{nameof(D3D12RootBindings)}.Graphics and to the root signature, or move the shader binding to a mapped register.";

	public void SetGraphicsConstants(uint slot, ReadOnlySpan<byte> data)
	{
		if (data.IsEmpty)
		{
			return;
		}

		if (data.Length % 4 != 0)
		{
			throw new ArgumentException("Data size must be a multiple of 4 bytes.", nameof(data));
		}

		if (D3D12RootBindings.TryGetGraphicsCbvIndex(slot, out var rootIndex))
		{
			var gpuAddress = UploadConstants(data);
			CommandList.SetGraphicsRootConstantBufferView(rootIndex, gpuAddress);
			return;
		}

		throw new InvalidOperationException(BuildUnmappedGraphicsRegisterMessage(slot));
	}

	public void SetComputeConstants(uint slot, ReadOnlySpan<byte> data)
	{
		if (data.IsEmpty)
		{
			return;
		}

		if (data.Length % 4 != 0)
		{
			throw new ArgumentException("Data size must be a multiple of 4 bytes.", nameof(data));
		}

		if (D3D12RootBindings.TryGetComputeCbvIndex(slot, out var rootIndex))
		{
			var gpuAddress = UploadConstants(data);
			CommandList.SetComputeRootConstantBufferView(rootIndex, gpuAddress);
			return;
		}

		var num32BitValues = (uint)data.Length / 4;
		fixed (byte* dataPtr = data)
		{
			CommandList.SetComputeRoot32BitConstants(slot, num32BitValues, dataPtr, 0);
		}
	}

	public void SetComputeBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0)
	{
		if (buffer is not D3D12Buffer d3d12Buffer || d3d12Buffer.Resource.Handle is null)
		{
			throw new InvalidOperationException("Buffer was not created by the Direct3D12 backend.");
		}

		if (D3D12RootBindings.TryGetComputeUavIndex(slot, out var rootIndex) == false)
		{
			throw new NotSupportedException($"Compute buffer slot {slot} is not supported by the D3D12 root signature.");
		}

		if ((d3d12Buffer.Descriptor.Flags & BufferFlags.AllowUnorderedAccess) == 0)
		{
			throw new InvalidOperationException(
				$"Buffer '{d3d12Buffer.Name ?? "<unnamed>"}' cannot be bound for compute writes because it was not " +
				$"created with {nameof(BufferFlags.AllowUnorderedAccess)}.");
		}

		if (d3d12Buffer.IsCpuWritableDirect == false)
		{
			TransitionBufferIfNeeded(d3d12Buffer, ResourceStates.UnorderedAccess);
		}

		var gpuAddress = d3d12Buffer.Resource.Handle->GetGPUVirtualAddress() + offset;
		CommandList.SetComputeRootUnorderedAccessView(rootIndex, gpuAddress);
	}

	public void SetComputeReadOnlyBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0)
	{
		if (buffer is not D3D12Buffer d3d12Buffer || d3d12Buffer.Resource.Handle is null)
		{
			throw new InvalidOperationException("Buffer was not created by the Direct3D12 backend.");
		}

		if (D3D12RootBindings.TryGetComputeSrvIndex(slot, out var rootIndex) == false)
		{
			throw new NotSupportedException($"Compute read-only buffer slot {slot} is not supported by the D3D12 root signature.");
		}

		if (d3d12Buffer.IsCpuWritableDirect == false)
		{
			TransitionBufferIfNeeded(d3d12Buffer, ResourceStates.NonPixelShaderResource);
		}

		var gpuAddress = d3d12Buffer.Resource.Handle->GetGPUVirtualAddress() + offset;
		CommandList.SetComputeRootShaderResourceView(rootIndex, gpuAddress);
	}

	public void SetPrimitiveTopology(PrimitiveTopology topology)
	{
		var d3d12Topology = topology switch
		{
			PrimitiveTopology.TriangleList => D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist,
			PrimitiveTopology.TriangleStrip => D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglestrip,
			PrimitiveTopology.LineList => D3DPrimitiveTopology.D3DPrimitiveTopologyLinelist,
			PrimitiveTopology.LineStrip => D3DPrimitiveTopology.D3DPrimitiveTopologyLinestrip,
			PrimitiveTopology.PointList => D3DPrimitiveTopology.D3DPrimitiveTopologyPointlist,
			_ => throw new ArgumentOutOfRangeException(nameof(topology), topology, "Unsupported primitive topology.")
		};

		CommandList.IASetPrimitiveTopology(d3d12Topology);
	}

	public void SetScissorRect(in RectInt rect)
	{
		var scissor = new Box2D<int>(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height);
		CommandList.RSSetScissorRects(1, &scissor);
	}

	public void ClearColorAttachment(uint index, ColorRGBA color)
	{
		if (index >= _currentRtvCount)
		{
			throw new ArgumentOutOfRangeException(nameof(index));
		}

		var colorValues = stackalloc float[4] { color.R, color.G, color.B, color.A };
		CommandList.ClearRenderTargetView(_currentRtvHandles[index], colorValues, 0, (Box2D<int>*)null);
	}

	public void ClearDepthStencil(float depth)
	{
		if (_currentDsvHandle.HasValue == false)
		{
			return;
		}

		CommandList.ClearDepthStencilView(_currentDsvHandle.Value, ClearFlags.Depth, depth, 0, 0, (Box2D<int>*)null);
	}

	public void PushConstants<T>(in T data) where T : unmanaged
	{
		ReadOnlySpan<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(
			System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(
				ref System.Runtime.CompilerServices.Unsafe.AsRef(in data),
				1));
		SetGraphicsConstants(0, bytes);
	}

	public void SetVertexBuffer(in AbstractionVertexBufferView vertexBuffer)
	{
		if (vertexBuffer.Buffer is not D3D12Buffer buffer)
		{
			throw new InvalidOperationException("Vertex buffer was not created by the Direct3D12 backend.");
		}

		var resource = buffer.Resource.Handle;
		if (resource is null)
		{
			throw new InvalidOperationException("Vertex buffer resource was null.");
		}

		if (buffer.IsCpuWritableDirect == false)
		{
			TransitionBufferIfNeeded(buffer, ResourceStates.VertexAndConstantBuffer);
		}

		var gpuAddress = resource->GetGPUVirtualAddress();
		var size = buffer.SizeInBytes;
		var start = vertexBuffer.Offset;
		if (start >= size)
		{
			throw new ArgumentOutOfRangeException(nameof(vertexBuffer), "Vertex buffer offset exceeds buffer size.");
		}

		var remaining = size - start;
		var spanSize = Math.Min(remaining, uint.MaxValue);
		var view = new Silk.NET.Direct3D12.VertexBufferView
		{
			BufferLocation = gpuAddress + start,
			StrideInBytes = vertexBuffer.Stride,
			SizeInBytes = (uint)spanSize
		};

		CommandList.IASetVertexBuffers(0, 1, &view);
	}

	public void SetVertexBuffers(ReadOnlySpan<AbstractionVertexBufferView> vertexBuffers)
	{
		if (vertexBuffers.IsEmpty)
		{
			return;
		}

		var views = stackalloc Silk.NET.Direct3D12.VertexBufferView[vertexBuffers.Length];

		for (var i = 0; i < vertexBuffers.Length; i++)
		{
			var view = vertexBuffers[i];

			if (view.Buffer is not D3D12Buffer buffer)
			{
				throw new InvalidOperationException("Vertex buffer was not created by the Direct3D12 backend.");
			}

			var resource = buffer.Resource.Handle;
			if (resource is null)
			{
				throw new InvalidOperationException("Vertex buffer resource was null.");
			}

			if (buffer.IsCpuWritableDirect == false)
			{
				TransitionBufferIfNeeded(buffer, ResourceStates.VertexAndConstantBuffer);
			}

			var gpuAddress = resource->GetGPUVirtualAddress();
			var size = buffer.SizeInBytes;
			var start = view.Offset;
			if (start >= size)
			{
				throw new ArgumentOutOfRangeException(nameof(vertexBuffers), "Vertex buffer offset exceeds buffer size.");
			}

			var remaining = size - start;
			var spanSize = Math.Min(remaining, uint.MaxValue);

			views[i] = new Silk.NET.Direct3D12.VertexBufferView
			{
				BufferLocation = gpuAddress + start,
				StrideInBytes = view.Stride,
				SizeInBytes = (uint)spanSize
			};
		}

		CommandList.IASetVertexBuffers(0, (uint)vertexBuffers.Length, views);
	}

	public void SetIndexBuffer(in AbstractionIndexBufferView indexBuffer)
	{
		if (indexBuffer.Buffer is not D3D12Buffer buffer)
		{
			throw new InvalidOperationException("Index buffer was not created by the Direct3D12 backend.");
		}

		var resource = buffer.Resource.Handle;
		if (resource is null)
		{
			throw new InvalidOperationException("Index buffer resource was null.");
		}

		if (buffer.IsCpuWritableDirect == false)
		{
			TransitionBufferIfNeeded(buffer, ResourceStates.IndexBuffer);
		}

		var gpuAddress = resource->GetGPUVirtualAddress();
		var size = buffer.SizeInBytes;
		var offset = indexBuffer.Offset;
		if (offset >= size)
		{
			throw new ArgumentOutOfRangeException(nameof(indexBuffer), "Index buffer offset exceeds buffer size.");
		}

		var remaining = size - offset;
		var spanSize = Math.Min(remaining, uint.MaxValue);

		var format = indexBuffer.Format switch
		{
			IndexFormat.UInt16 => Format.FormatR16Uint,
			IndexFormat.UInt32 => Format.FormatR32Uint,
			_ => throw new ArgumentOutOfRangeException(nameof(indexBuffer), indexBuffer.Format, "Unsupported index format.")
		};

		var view = new Silk.NET.Direct3D12.IndexBufferView
		{
			BufferLocation = gpuAddress + offset,
			SizeInBytes = (uint)spanSize,
			Format = format
		};

		CommandList.IASetIndexBuffer(&view);
	}

	public void Draw(in AbstractionDrawArguments arguments)
	{
		ResumePipelineGpuScope();
		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();
		CommandList.DrawIndexedInstanced(
			arguments.IndexCount,
			arguments.InstanceCount,
			arguments.StartIndex,
			arguments.BaseVertex,
			arguments.StartInstance);
	}

	public void DrawIndexedIndirect(in AbstractionIndexBufferView indexBuffer, IGfxBuffer indirectArgsBuffer, ulong indirectArgsOffset)
	{
		if (indirectArgsBuffer is not D3D12Buffer argsBuffer || argsBuffer.Resource.Handle is null)
		{
			throw new InvalidOperationException("Indirect args buffer was not created by the Direct3D12 backend.");
		}

		SetIndexBuffer(indexBuffer);
		ResumePipelineGpuScope();
		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();

		var previousState = argsBuffer.CurrentState;
		TransitionBufferIfNeeded(argsBuffer, ResourceStates.IndirectArgument);
		CommandList.ExecuteIndirect(
			_owner.DrawIndexedIndirectSignature,
			1,
			argsBuffer.Resource,
			indirectArgsOffset,
			(ID3D12Resource*)null,
			0);
		TransitionBufferIfNeeded(argsBuffer, previousState);
	}

	public void ExecuteIndirectCommandBuffer(IGfxIndirectCommandBuffer commandBuffer, uint maxCommandCount)
	{
		if (commandBuffer is not D3D12IndirectCommandBuffer d3d12CommandBuffer)
		{
			throw new InvalidOperationException("Indirect command buffer was not created by the Direct3D12 backend.");
		}

		var maxAvailable = Math.Min(maxCommandCount, d3d12CommandBuffer.Descriptor.MaxCommandCount);
		if (maxAvailable == 0)
		{
			return;
		}

		ResumePipelineGpuScope();
		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();
		CommandList.ExecuteIndirect(
			d3d12CommandBuffer.CommandSignature,
			maxAvailable,
			d3d12CommandBuffer.ArgumentBuffer,
			0,
			(ID3D12Resource*)null,
			0);
	}

	public void ExecuteCompactedIndirectCommandBuffer(
		IGfxIndirectCommandBuffer commandBuffer,
		IGfxBuffer executionRangeBuffer,
		ulong executionRangeOffsetBytes)
	{
		if (commandBuffer is not D3D12IndirectCommandBuffer d3d12CommandBuffer)
		{
			throw new InvalidOperationException("Indirect command buffer was not created by the Direct3D12 backend.");
		}

		if (d3d12CommandBuffer.CompactedBuffer is not { } compactedBuffer || compactedBuffer.Resource.Handle is null)
		{
			throw new InvalidOperationException(
				$"Indirect command buffer '{d3d12CommandBuffer.Name ?? "<unnamed>"}' does not support GPU compaction.");
		}

		if (executionRangeBuffer is not D3D12Buffer d3d12CountBuffer || d3d12CountBuffer.Resource.Handle is null)
		{
			throw new InvalidOperationException("Command execution range buffer was not created by the Direct3D12 backend.");
		}

		var maxCommandCount = d3d12CommandBuffer.Descriptor.MaxCommandCount;
		if (maxCommandCount == 0)
		{
			return;
		}

		ResumePipelineGpuScope();
		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();

		// Both transitions double as the barrier that orders the compaction dispatch's writes ahead of
		// the command processor reading them.
		TransitionBufferIfNeeded(compactedBuffer, ResourceStates.IndirectArgument);
		var previousCountState = d3d12CountBuffer.CurrentState;
		TransitionBufferIfNeeded(d3d12CountBuffer, ResourceStates.IndirectArgument);

		// D3D12 executes min(maxCommandCount, *countBuffer) commands, so the count written by
		// compaction caps the walk at the visible draws. Compacted records always start at index zero,
		// which leaves the range entry's location field unused and the count in its length field.
		CommandList.ExecuteIndirect(
			d3d12CommandBuffer.CommandSignature,
			maxCommandCount,
			compactedBuffer.Resource,
			0,
			d3d12CountBuffer.Resource,
			executionRangeOffsetBytes + IndirectCompactionExecutionRange.LengthOffsetInBytes);
		TransitionBufferIfNeeded(d3d12CountBuffer, previousCountState);
	}

	public void ExecuteIndirectCommandBufferRange(
		IGfxIndirectCommandBuffer commandBuffer,
		IGfxBuffer commandRangeBuffer,
		ulong commandRangeOffsetBytes)
	{
		if (commandBuffer is not D3D12IndirectCommandBuffer d3d12CommandBuffer)
		{
			throw new InvalidOperationException("Indirect command buffer was not created by the Direct3D12 backend.");
		}

		if (commandRangeBuffer is not D3D12Buffer countBuffer || countBuffer.Resource.Handle is null)
		{
			throw new InvalidOperationException("Command count/range buffer was not created by the Direct3D12 backend.");
		}

		ResumePipelineGpuScope();
		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();

		// Range mode: consume {start,count} and execute from command 0 using the count value only.
		var countOffset = commandRangeOffsetBytes + sizeof(uint);
		var previousState = countBuffer.CurrentState;
		TransitionBufferIfNeeded(countBuffer, ResourceStates.IndirectArgument);
		CommandList.ExecuteIndirect(
			d3d12CommandBuffer.CommandSignature,
			d3d12CommandBuffer.Descriptor.MaxCommandCount,
			d3d12CommandBuffer.ArgumentBuffer,
			0,
			countBuffer.Resource,
			countOffset);
		TransitionBufferIfNeeded(countBuffer, previousState);
	}

	public void BuildBottomLevelAccelerationStructure(IGfxBottomLevelAccelerationStructure accelerationStructure)
	{
		if (accelerationStructure is not D3D12BottomLevelAccelerationStructure blas)
		{
			throw new InvalidOperationException("Bottom-level acceleration structure was not created by the Direct3D12 backend.");
		}

		var descriptor = blas.Descriptor;
		var vertexBuffer = descriptor.VertexBuffer as D3D12Buffer
			?? throw new InvalidOperationException("BLAS vertex buffer was not created by the Direct3D12 backend.");
		var indexBuffer = descriptor.IndexBuffer as D3D12Buffer
			?? throw new InvalidOperationException("BLAS index buffer was not created by the Direct3D12 backend.");
		D3D12RayTracingGeometryValidation.Validate(in descriptor, vertexBuffer, indexBuffer);
		BeginAccelerationStructureGpuScope();
		TransitionBufferIfNeeded(vertexBuffer, ResourceStates.NonPixelShaderResource);
		TransitionBufferIfNeeded(indexBuffer, ResourceStates.NonPixelShaderResource);
		// The result's block stays in the acceleration-structure state and the scratch's in COMMON, which the build
		// promotes to unordered access; neither is transitioned, since other structures share the blocks.

		// A compactable structure is built in new memory: the TLAS built before still names the old memory, which is
		// freed once the GPU is done with what came before.
		var buildGeneration = blas.BeginBuild(_owner.AllocateAccelerationStructure, out var replaced);
		if (replaced is not null)
		{
			_owner.Retire(replaced.Free, "BLAS built again");
		}

		var geometry = CreateBottomLevelGeometry(descriptor, vertexBuffer, indexBuffer);
		var geometryPtr = &geometry;
		var inputs = new BuildRaytracingAccelerationStructureInputs
		{
			Type = RaytracingAccelerationStructureType.BottomLevel,
			Flags = D3D12Device.GetBottomLevelBuildFlags(descriptor),
			NumDescs = 1,
			DescsLayout = ElementsLayout.Array
		};
		inputs.Anonymous.PGeometryDescs = geometryPtr;
		var postbuildInfo = default(RaytracingAccelerationStructurePostbuildInfoDesc);
		var hasPostbuildInfo = descriptor.AllowCompaction;
		if (hasPostbuildInfo)
		{
			postbuildInfo = new RaytracingAccelerationStructurePostbuildInfoDesc
			{
				DestBuffer = RentPostbuildInfoSlot(blas, buildGeneration),
				InfoType = RaytracingAccelerationStructurePostbuildInfoType.CompactedSize
			};
		}

		var resultAddress = blas.Result!.GpuAddress;
		BuildAccelerationStructure(
			inputs,
			resultAddress,
			RentBuildScratch(blas.ScratchSizeInBytes, resultAddress),
			null,
			hasPostbuildInfo ? &postbuildInfo : null,
			barrierAfter: false);
	}

	public void RefitBottomLevelAccelerationStructure(IGfxBottomLevelAccelerationStructure accelerationStructure)
	{
		if (accelerationStructure is not D3D12BottomLevelAccelerationStructure blas)
		{
			throw new InvalidOperationException("Bottom-level acceleration structure was not created by the Direct3D12 backend.");
		}

		// A refit reads the tree a build made, so one that has none yet, or may not be refitted, is built.
		if (blas.Descriptor.AllowUpdate == false || blas.IsBuilt == false)
		{
			BuildBottomLevelAccelerationStructure(blas);
			return;
		}

		var descriptor = blas.Descriptor;
		var vertexBuffer = descriptor.VertexBuffer as D3D12Buffer
			?? throw new InvalidOperationException("BLAS vertex buffer was not created by the Direct3D12 backend.");
		var indexBuffer = descriptor.IndexBuffer as D3D12Buffer
			?? throw new InvalidOperationException("BLAS index buffer was not created by the Direct3D12 backend.");
		D3D12RayTracingGeometryValidation.Validate(in descriptor, vertexBuffer, indexBuffer);
		BeginAccelerationStructureGpuScope();
		TransitionBufferIfNeeded(vertexBuffer, ResourceStates.NonPixelShaderResource);
		TransitionBufferIfNeeded(indexBuffer, ResourceStates.NonPixelShaderResource);

		var geometry = CreateBottomLevelGeometry(descriptor, vertexBuffer, indexBuffer);
		var geometryPtr = &geometry;
		var inputs = new BuildRaytracingAccelerationStructureInputs
		{
			Type = RaytracingAccelerationStructureType.BottomLevel,
			// An update must name the flags the structure was built with.
			Flags = D3D12Device.GetBottomLevelBuildFlags(descriptor) |
			        RaytracingAccelerationStructureBuildFlags.PerformUpdate,
			NumDescs = 1,
			DescsLayout = ElementsLayout.Array
		};
		inputs.Anonymous.PGeometryDescs = geometryPtr;

		// In place: an updatable structure is never compacted, so it stays where its build put it. TLAS builds already
		// recorded read it before this, in queue order.
		var address = blas.Result!.GpuAddress;
		BuildAccelerationStructure(
			inputs,
			address,
			RentBuildScratch(blas.UpdateScratchSizeInBytes, address),
			null,
			sourceAddress: address,
			barrierAfter: false);
	}

	public bool CompactBottomLevelAccelerationStructure(IGfxBottomLevelAccelerationStructure accelerationStructure)
	{
		if (accelerationStructure is not D3D12BottomLevelAccelerationStructure blas)
		{
			throw new InvalidOperationException("Bottom-level acceleration structure was not created by the Direct3D12 backend.");
		}

		if (blas.TryBeginCompaction(_owner.AllocateCompactedAccelerationStructure, out var source, out var destination) == false)
		{
			return false;
		}

		BeginAccelerationStructureGpuScope();
		// The build that wrote the source finished in an earlier submission, which is how its compacted size is known,
		// so the copy needs no barrier before it. Both ranges stay in the acceleration-structure state, as a compacting
		// copy requires.
		var commandList4 = CommandList.QueryInterface<ID3D12GraphicsCommandList4>();
		try
		{
			commandList4.CopyRaytracingAccelerationStructure(
				destination.GpuAddress,
				source.GpuAddress,
				RaytracingAccelerationStructureCopyMode.Compact);
		}
		finally
		{
			commandList4.Dispose();
		}

		_compactionCopiesUnordered = true;
		// TLAS builds already submitted name the source; it is freed once the GPU has finished them and this copy.
		_owner.Retire(source.Free, "BLAS before compaction");
		_owner.RecordAccelerationStructureCompaction(source.Size, destination.Size);
		return true;
	}

	public void BuildTopLevelAccelerationStructure(
		IGfxTopLevelAccelerationStructure accelerationStructure,
		ReadOnlySpan<RayTracingInstanceDescription> instances)
	{
		if (accelerationStructure is not D3D12TopLevelAccelerationStructure tlas)
		{
			throw new InvalidOperationException("Top-level acceleration structure was not created by the Direct3D12 backend.");
		}

		var count = Math.Min((uint)instances.Length, tlas.Descriptor.MaxInstanceCount);
		var instanceDescriptionsAddress = WriteInstanceDescriptions(instances, count, tlas, out var instancesMatchBuild);
		// The instances' BLAS builds must finish before the TLAS build reads them. One barrier on every UAV access
		// covers them all; a barrier per instance meant one ResourceBarrier call for each of tens of thousands of
		// instances, most of them sharing a BLAS, and cost more CPU time than the rest of the frame.
		if (count > 0 || _compactionCopiesUnordered || _bottomLevelBuildsUnordered)
		{
			InsertUavBarrier(null);
		}

		BeginAccelerationStructureGpuScope(GpuProfileNames.TopLevelAccelerationStructure);
		TransitionResource(
			tlas.Result.Handle,
			tlas.ResultState,
			ResourceStates.RaytracingAccelerationStructure);
		tlas.ResultState = ResourceStates.RaytracingAccelerationStructure;
		TransitionResource(tlas.Scratch.Handle, tlas.ScratchState, ResourceStates.UnorderedAccess);
		tlas.ScratchState = ResourceStates.UnorderedAccess;

		// The same instances naming the same structures, with only transforms or bounds changed, update the tree the last
		// build made, as a BLAS refit does. That tree fits the scene less well the more it moves, so it is built again
		// every so often.
		var update = instancesMatchBuild && tlas.UpdatesSinceBuild < D3D12TopLevelAccelerationStructure.MaxUpdatesBetweenBuilds;
		tlas.UpdatesSinceBuild = update ? tlas.UpdatesSinceBuild + 1 : 0;
		var resultAddress = tlas.Result.Handle->GetGPUVirtualAddress();
		var inputs = new BuildRaytracingAccelerationStructureInputs
		{
			Type = RaytracingAccelerationStructureType.TopLevel,
			Flags = D3D12TopLevelAccelerationStructure.BuildFlags |
			        (update ? RaytracingAccelerationStructureBuildFlags.PerformUpdate : 0),
			NumDescs = count,
			DescsLayout = ElementsLayout.Array
		};
		inputs.Anonymous.InstanceDescs = instanceDescriptionsAddress;
		BuildAccelerationStructure(
			inputs,
			resultAddress,
			tlas.Scratch.Handle->GetGPUVirtualAddress(),
			tlas.Result.Handle,
			sourceAddress: update ? resultAddress : 0);
	}

	public void SynchronizeAccelerationStructureBuildForComputeRead(IGfxTopLevelAccelerationStructure accelerationStructure)
	{
		if (accelerationStructure is not D3D12TopLevelAccelerationStructure tlas)
		{
			throw new InvalidOperationException("Top-level acceleration structure was not created by the Direct3D12 backend.");
		}

		InsertUavBarrier(tlas.Result.Handle);
	}

	public void SetComputeAccelerationStructure(uint slot, IGfxTopLevelAccelerationStructure accelerationStructure)
	{
		if (accelerationStructure is not D3D12TopLevelAccelerationStructure tlas)
		{
			throw new InvalidOperationException("Top-level acceleration structure was not created by the Direct3D12 backend.");
		}
		if (D3D12RootBindings.TryGetComputeSrvIndex(slot, out var rootIndex) == false)
		{
			throw new NotSupportedException($"Compute acceleration structure slot {slot} is not supported by the D3D12 root signature.");
		}

		CommandList.SetComputeRootShaderResourceView(rootIndex, tlas.Result.Handle->GetGPUVirtualAddress());
	}

	/// <param name="barrierResource">
	/// What the UAV barrier after the build covers, so that what reads the structure, or builds into the same scratch,
	/// waits for it; null for every resource.
	/// </param>
	/// <param name="postbuildInfo">What the build reports, such as its compacted size, or null for nothing.</param>
	/// <param name="sourceAddress">For an update, the structure it updates; 0 for a build.</param>
	/// <param name="barrierAfter">
	/// False for a bottom-level build, which took scratch of its own from <see cref="RentBuildScratch"/>: the barrier
	/// is left for what reads it.
	/// </param>
	private void BuildAccelerationStructure(
		in BuildRaytracingAccelerationStructureInputs inputs,
		ulong resultAddress,
		ulong scratchAddress,
		ID3D12Resource* barrierResource,
		RaytracingAccelerationStructurePostbuildInfoDesc* postbuildInfo = null,
		ulong sourceAddress = 0,
		bool barrierAfter = true)
	{
		var commandList4 = CommandList.QueryInterface<ID3D12GraphicsCommandList4>();
		try
		{
			var build = new BuildRaytracingAccelerationStructureDesc
			{
				DestAccelerationStructureData = resultAddress,
				SourceAccelerationStructureData = sourceAddress,
				ScratchAccelerationStructureData = scratchAddress,
				Inputs = inputs
			};
			commandList4.BuildRaytracingAccelerationStructure(in build, postbuildInfo is null ? 0u : 1u, postbuildInfo);
			if (barrierAfter)
			{
				InsertUavBarrier(barrierResource);
			}
		}
		finally
		{
			commandList4.Dispose();
		}
	}

	/// <summary>
	/// Scratch memory for a bottom-level build that writes <paramref name="resultAddress"/>. Builds since the last
	/// barrier on every UAV access take consecutive ranges of one allocation, so none waits for another: 23 skinned
	/// characters built one after another, a barrier after each, left the GPU idle between small builds. When the
	/// allocation is used up, or the build writes a structure built since the barrier, a barrier comes first and the
	/// ranges are taken again from the start. A build that needs more than the allocation holds gets a larger one, and
	/// the smaller stays with the list for the builds recorded before.
	/// </summary>
	private ulong RentBuildScratch(ulong sizeInBytes, ulong resultAddress)
	{
		var alignedSize = AlignUp(sizeInBytes, Silk.NET.Direct3D12.D3D12.RaytracingAccelerationStructureByteAlignment);
		if (_unorderedBuildResults.Contains(resultAddress))
		{
			// Building or refitting a structure again reads or writes what the earlier build is still writing.
			InsertUavBarrier(null);
		}

		if (_buildScratch is null || _buildScratch.Size < alignedSize)
		{
			if (_buildScratch is not null)
			{
				_outgrownBuildScratch.Add(_buildScratch);
			}

			_buildScratch = _owner.AllocateBuildScratch(Math.Max(alignedSize, MinimumBuildScratchBytes));
			_buildScratchCursor = 0;
		}
		else if (_buildScratchCursor + alignedSize > _buildScratch.Size)
		{
			InsertUavBarrier(null);
		}

		var address = _buildScratch.GpuAddress + _buildScratchCursor;
		_buildScratchCursor += alignedSize;
		_unorderedBuildResults.Add(resultAddress);
		_bottomLevelBuildsUnordered = true;
		return address;
	}

	private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

	/// <summary>
	/// A slot for a bottom-level build to write its compacted size into, in a page that is in the unordered-access
	/// state a build's postbuild information needs. The list copies the pages to readback memory when it closes.
	/// </summary>
	private ulong RentPostbuildInfoSlot(D3D12BottomLevelAccelerationStructure structure, int buildGeneration)
	{
		var index = _postbuildInfoEntries.Count;
		var pageIndex = index / PostbuildInfoPage.SlotCount;
		if (pageIndex == _postbuildInfoPages.Count)
		{
			_postbuildInfoPages.Add(_owner.CreatePostbuildInfoPage(PostbuildInfoPage.SlotCount * PostbuildInfoPage.SlotSizeInBytes));
		}

		var page = _postbuildInfoPages[pageIndex];
		if (index % PostbuildInfoPage.SlotCount == 0)
		{
			TransitionResource(page.Buffer.Handle, page.State, ResourceStates.UnorderedAccess);
			page.State = ResourceStates.UnorderedAccess;
		}

		_postbuildInfoEntries.Add((structure, buildGeneration));
		return page.Buffer.Handle->GetGPUVirtualAddress() +
		       (ulong)(index % PostbuildInfoPage.SlotCount) * PostbuildInfoPage.SlotSizeInBytes;
	}

	private void CopyPostbuildInfoToReadback()
	{
		var count = _postbuildInfoEntries.Count;
		for (var pageIndex = 0; pageIndex * PostbuildInfoPage.SlotCount < count; pageIndex++)
		{
			var page = _postbuildInfoPages[pageIndex];
			var slots = Math.Min(count - pageIndex * PostbuildInfoPage.SlotCount, PostbuildInfoPage.SlotCount);
			TransitionResource(page.Buffer.Handle, page.State, ResourceStates.CopySource);
			page.State = ResourceStates.CopySource;
			CommandList.CopyBufferRegion(
				page.Readback,
				0,
				page.Buffer,
				0,
				(ulong)slots * PostbuildInfoPage.SlotSizeInBytes);
		}
	}

	/// <summary>
	/// Hands the compacted sizes the list's builds reported to their structures. Call it only once the GPU has finished
	/// the list.
	/// </summary>
	internal void CompletePostbuildInfo()
	{
		for (var i = 0; i < _postbuildInfoEntries.Count; i++)
		{
			var page = _postbuildInfoPages[i / PostbuildInfoPage.SlotCount];
			var compactedSize = page.MappedReadback[i % PostbuildInfoPage.SlotCount];
			var (structure, buildGeneration) = _postbuildInfoEntries[i];
			structure.SetCompactedSize(buildGeneration, compactedSize);
		}

		_postbuildInfoEntries.Clear();
	}

	/// <summary>Frees the build scratch. Call it only once the GPU has finished with what the list recorded.</summary>
	internal void ReleaseBuildScratch()
	{
		_buildScratch?.Free();
		_buildScratch = null;
		_buildScratchCursor = 0;
		for (var i = 0; i < _outgrownBuildScratch.Count; i++)
		{
			_outgrownBuildScratch[i].Free();
		}

		_outgrownBuildScratch.Clear();
	}

	private static RaytracingGeometryDesc CreateBottomLevelGeometry(
		in BottomLevelAccelerationStructureDescriptor descriptor,
		D3D12Buffer vertexBuffer,
		D3D12Buffer indexBuffer)
	{
		var geometry = new RaytracingGeometryDesc
		{
			Type = RaytracingGeometryType.Triangles,
			Flags = RaytracingGeometryFlags.Opaque
		};
		geometry.Anonymous.Triangles = new RaytracingGeometryTrianglesDesc
		{
			// DXR requires a stride compatible with the 12-byte float3 position format.
			VertexFormat = Format.FormatR32G32B32Float,
			VertexCount = descriptor.VertexCount,
			VertexBuffer = new GpuVirtualAddressAndStride
			{
				StartAddress = vertexBuffer.Resource.Handle->GetGPUVirtualAddress() + descriptor.VertexBufferOffsetBytes,
				StrideInBytes = descriptor.VertexStrideBytes
			},
			IndexFormat = Format.FormatR32Uint,
			IndexCount = descriptor.IndexCount,
			IndexBuffer = indexBuffer.Resource.Handle->GetGPUVirtualAddress() + descriptor.IndexBufferOffsetBytes
		};
		return geometry;
	}

	/// <summary>
	/// Writes the instances into this list's upload pages and returns their GPU address. They were written into one
	/// buffer per TLAS, which the CPU overwrote while recording the next frame, so a build still queued from the frame
	/// before read instances whose structures that frame had not built, and the GPU hung.
	/// </summary>
	/// <param name="matchesBuild">
	/// Whether the instances are those <paramref name="tlas"/> was last built from, in the same order, each naming the
	/// same structure at the same address with the same index, mask and flags: what an update may not change. The
	/// instances are recorded as the TLAS's own for the next comparison.
	/// </param>
	private ulong WriteInstanceDescriptions(
		ReadOnlySpan<RayTracingInstanceDescription> instances,
		uint count,
		D3D12TopLevelAccelerationStructure tlas,
		out bool matchesBuild)
	{
		var (page, offset) = AllocateUpload(
			Math.Max(count, 1u) * (ulong)sizeof(D3D12RayTracingInstanceData),
			Silk.NET.Direct3D12.D3D12.RaytracingInstanceDescsByteAlignment);
		var destination = new Span<D3D12RayTracingInstanceData>(page.MappedData + offset, checked((int)count));
		var built = tlas.BuiltInstances;
		matchesBuild = tlas.IsBuilt && tlas.BuiltInstanceCount == count;
		if (built.Length < count)
		{
			Array.Resize(ref built, (int)count);
			tlas.BuiltInstances = built;
		}

		for (var i = 0; i < count; i++)
		{
			if (instances[i].AccelerationStructure is not D3D12BottomLevelAccelerationStructure blas)
			{
				throw new InvalidOperationException("TLAS instance references a BLAS not created by the Direct3D12 backend.");
			}

			var result = blas.Result ?? blas.GetOrAllocateResult(_owner.AllocateAccelerationStructure);
			// Composed here, not read back from the upload page, which is write-combined memory.
			var instance = D3D12RayTracingInstanceData.Create(instances[i], result.GpuAddress);
			destination[i] = instance;
			var identity = new D3D12TopLevelAccelerationStructure.InstanceIdentity(
				instance.AccelerationStructure,
				instance.InstanceIdAndMask,
				instance.InstanceContributionAndFlags);
			if (matchesBuild && built[i] != identity)
			{
				matchesBuild = false;
			}

			built[i] = identity;
		}

		tlas.BuiltInstanceCount = count;
		tlas.IsBuilt = true;
		return page.GpuAddress + offset;
	}

	/// <param name="resource">The resource whose UAV accesses are ordered, or null for every resource.</param>
	private void InsertUavBarrier(ID3D12Resource* resource)
	{
		var barrier = new ResourceBarrier { Type = ResourceBarrierType.Uav };
		barrier.Anonymous.UAV = new ResourceUavBarrier { PResource = resource };
		CommandList.ResourceBarrier(1, &barrier);
		if (resource is null)
		{
			// Everything recorded before is ordered ahead of what follows, so the build scratch can be taken again.
			_compactionCopiesUnordered = false;
			_bottomLevelBuildsUnordered = false;
			_unorderedBuildResults.Clear();
			_buildScratchCursor = 0;
		}
	}

	internal void TransitionResource(
		ID3D12Resource* resource,
		ResourceStates before,
		ResourceStates after)
	{
		if (resource is null || before == after)
		{
			return;
		}

		var barrier = new ResourceBarrier { Type = ResourceBarrierType.Transition };
		barrier.Anonymous.Transition = new ResourceTransitionBarrier
		{
			PResource = resource,
			Subresource = D3D12Api.ResourceBarrierAllSubresources,
			StateBefore = before,
			StateAfter = after
		};
		CommandList.ResourceBarrier(1, &barrier);
	}

	public void Dispatch(uint groupCountX, uint groupCountY, uint groupCountZ)
	{
		ResumePipelineGpuScope();
		EnsureBindlessDescriptorHeaps();
		ApplyBindlessRootBindings();
		CommandList.Dispatch(groupCountX, groupCountY, groupCountZ);
	}

	public void CopyBuffer(IGfxBuffer source, ulong sourceOffset, IGfxBuffer destination, ulong destinationOffset, ulong sizeInBytes)
	{
		if (sizeInBytes == 0)
		{
			return;
		}

		if (source is not D3D12Buffer sourceBuffer || sourceBuffer.Resource.Handle is null)
		{
			throw new InvalidOperationException("Source buffer was not created by the Direct3D12 backend.");
		}

		if (destination is not D3D12Buffer destinationBuffer || destinationBuffer.Resource.Handle is null)
		{
			throw new InvalidOperationException("Destination buffer was not created by the Direct3D12 backend.");
		}

		var previousSourceState = sourceBuffer.CurrentState;
		TransitionBufferIfNeeded(sourceBuffer, ResourceStates.CopySource);
		if (destinationBuffer.IsCpuReadableDirect == false)
		{
			TransitionBufferIfNeeded(destinationBuffer, ResourceStates.CopyDest);
		}

		CommandList.CopyBufferRegion(
			destinationBuffer.Resource,
			destinationOffset,
			sourceBuffer.Resource,
			sourceOffset,
			sizeInBytes);

		TransitionBufferIfNeeded(sourceBuffer, previousSourceState);
	}

	public void SetDescriptorHeaps(ComPtr<ID3D12DescriptorHeap>[] heaps)
	{
		var heapPtrs = stackalloc ID3D12DescriptorHeap*[heaps.Length];
		for (var i = 0; i < heaps.Length; i++)
		{
			heapPtrs[i] = heaps[i].Handle;
		}

		CommandList.SetDescriptorHeaps((uint)heaps.Length, heapPtrs);
		_bindlessHeapsDirty = true;
	}

	internal void NotifyExternalDescriptorHeapBinding()
	{
		_bindlessHeapsDirty = true;
	}

	public void SetComputeRootDescriptorTable(uint rootParameterIndex, GpuDescriptorHandle baseDescriptor)
	{
		CommandList.SetComputeRootDescriptorTable(rootParameterIndex, baseDescriptor);
	}

	private void EnsureBindlessDescriptorHeaps()
	{
		if (_bindlessTable is null || _bindlessHeapsDirty == false)
		{
			return;
		}

		var heaps = stackalloc ID3D12DescriptorHeap*[2];
		heaps[0] = _bindlessTable.DescriptorHeap.Handle;
		heaps[1] = _bindlessTable.SamplerHeap.Handle;
		CommandList.SetDescriptorHeaps(2, heaps);
		_bindlessHeapsDirty = false;
	}

	private void ApplyBindlessRootBindings()
	{
		if (_bindlessTable is null || _activePipelineKind.HasValue == false)
		{
			return;
		}

		if (_activePipelineKind.Value == PassKind.Graphics)
		{
			CommandList.SetGraphicsRootDescriptorTable(
				D3D12RootBindings.Graphics.BindlessSrvTable,
				_bindlessTable.SrvTableStart);
			CommandList.SetGraphicsRootDescriptorTable(
				D3D12RootBindings.Graphics.BindlessUavTable,
				_bindlessTable.UavTableStart);
			CommandList.SetGraphicsRootDescriptorTable(
				D3D12RootBindings.Graphics.BindlessSamplerTable,
				_bindlessTable.SamplerTableStart);
			if (_bindlessTable.CountsBufferGpuAddress != 0)
			{
				CommandList.SetGraphicsRootConstantBufferView(
					D3D12RootBindings.Graphics.BindlessCountsCbv,
					_bindlessTable.CountsBufferGpuAddress);
			}

			return;
		}

		CommandList.SetComputeRootDescriptorTable(
			D3D12RootBindings.Compute.BindlessSrvTable,
			_bindlessTable.SrvTableStart);
		CommandList.SetComputeRootDescriptorTable(
			D3D12RootBindings.Compute.BindlessUavTable,
			_bindlessTable.UavTableStart);
		CommandList.SetComputeRootDescriptorTable(
			D3D12RootBindings.Compute.BindlessSamplerTable,
			_bindlessTable.SamplerTableStart);
		if (_bindlessTable.CountsBufferGpuAddress != 0)
		{
			CommandList.SetComputeRootConstantBufferView(
				D3D12RootBindings.Compute.BindlessCountsCbv,
				_bindlessTable.CountsBufferGpuAddress);
		}
	}

	private ulong UploadConstants(ReadOnlySpan<byte> data)
	{
		var (page, offset) = AllocateUpload((ulong)data.Length, 256);
		fixed (byte* source = data)
		{
			Buffer.MemoryCopy(source, page.MappedData + (nint)offset, page.SizeInBytes - offset, (ulong)data.Length);
		}

		return page.GpuAddress + offset;
	}

	public void UploadTexture(IGfxTexture texture, ReadOnlySpan<byte> texels)
	{
		if (texture is not ID3D12BackendTexture d3d12Texture || d3d12Texture.Resource is null)
		{
			throw new InvalidOperationException("Texture was not created by the Direct3D12 backend.");
		}

		var descriptor = texture.Descriptor;
		if (descriptor.Dimension != TextureDimension.Texture2D || TextureFormatUtilities.IsCompressed(descriptor.Format))
		{
			throw new NotSupportedException("Only uncompressed 2D textures can be uploaded.");
		}

		var rowBytes = (ulong)TextureFormatUtilities.GetBytesPerRow(descriptor.Format, descriptor.Width);
		if ((ulong)texels.Length != rowBytes * (ulong)descriptor.Height)
		{
			throw new ArgumentException(
				$"Expected {rowBytes * (ulong)descriptor.Height} bytes of tightly packed texels, got {texels.Length}.",
				nameof(texels));
		}

		// Placed footprints need 256-byte row pitches and 512-byte offsets.
		var rowPitch = Align(rowBytes, D3D12Api.TextureDataPitchAlignment);
		var (page, offset) = AllocateUpload(rowPitch * (ulong)descriptor.Height, D3D12Api.TextureDataPlacementAlignment);
		fixed (byte* source = texels)
		{
			for (var row = 0; row < descriptor.Height; row++)
			{
				Buffer.MemoryCopy(
					source + (nint)((ulong)row * rowBytes),
					page.MappedData + (nint)(offset + (ulong)row * rowPitch),
					rowPitch,
					rowBytes);
			}
		}

		var destination = new TextureCopyLocation
		{
			PResource = d3d12Texture.Resource,
			Type = TextureCopyType.SubresourceIndex
		};
		destination.Anonymous.SubresourceIndex = 0;
		var sourceLocation = new TextureCopyLocation
		{
			PResource = page.Resource.Handle,
			Type = TextureCopyType.PlacedFootprint
		};
		sourceLocation.Anonymous.PlacedFootprint = new PlacedSubresourceFootprint
		{
			Offset = offset,
			Footprint = new SubresourceFootprint
			{
				Format = D3D12Device.ToDxgiFormat(descriptor.Format, descriptor.IsSrgb),
				Width = (uint)descriptor.Width,
				Height = (uint)descriptor.Height,
				Depth = 1,
				RowPitch = (uint)rowPitch
			}
		};
		CommandList.CopyTextureRegion(&destination, 0, 0, 0, &sourceLocation, (Box*)null);
	}

	/// <summary>
	/// Reserves space in this command list's upload pages. The pages return to the device only once the GPU has
	/// finished this list, so the data stays valid for every command that reads it.
	/// </summary>
	private (D3D12ConstantUploadPage Page, ulong Offset) AllocateUpload(ulong sizeInBytes, ulong alignment)
	{
		var alignedSize = Align(sizeInBytes, 256);
		var offset = _currentConstantUploadPage is null ? 0 : Align(_currentConstantUploadOffset, alignment);
		if (_currentConstantUploadPage is null || offset + alignedSize > _currentConstantUploadPage.SizeInBytes)
		{
			_currentConstantUploadPage = _owner.RentConstantUploadPage(alignedSize);
			_constantUploadPages.Add(_currentConstantUploadPage);
			offset = 0;
		}

		_currentConstantUploadOffset = offset + alignedSize;
		return (_currentConstantUploadPage, offset);
	}

	/// <summary>
	/// Records a copy of CPU data into a GPU-only buffer. The data is staged in this list's own upload pages, so the
	/// copy reads what was passed now even if the caller writes the same range again before the GPU gets to it.
	/// The buffer's tracked state is left as it was: the copy transitions out of it and back.
	/// </summary>
	internal void RecordBufferUpload(D3D12Buffer destination, ulong destinationOffset, byte* source, ulong byteCount)
	{
		var (page, stagingOffset) = AllocateUpload(byteCount, 16);
		Buffer.MemoryCopy(source, page.MappedData + stagingOffset, byteCount, byteCount);

		var previousState = destination.CurrentState;
		if (previousState != ResourceStates.CopyDest)
		{
			RecordBufferTransition(destination, previousState, ResourceStates.CopyDest);
		}

		CommandList.CopyBufferRegion(destination.Resource, destinationOffset, page.Resource, stagingOffset, byteCount);

		if (previousState != ResourceStates.CopyDest)
		{
			RecordBufferTransition(destination, ResourceStates.CopyDest, previousState);
		}
	}

	private void RecordBufferTransition(D3D12Buffer buffer, ResourceStates before, ResourceStates after)
	{
		var barrier = new ResourceBarrier
		{
			Type = ResourceBarrierType.Transition,
			Flags = ResourceBarrierFlags.None
		};
		barrier.Anonymous.Transition = new ResourceTransitionBarrier
		{
			PResource = buffer.Resource.Handle,
			Subresource = D3D12Api.ResourceBarrierAllSubresources,
			StateBefore = before,
			StateAfter = after
		};
		CommandList.ResourceBarrier(1, &barrier);
	}

	internal void RecycleConstantUploadPages()
	{
		if (_constantUploadPages.Count > 0)
		{
			_owner.RecycleConstantUploadPages(_constantUploadPages);
			_constantUploadPages.Clear();
		}

		_currentConstantUploadPage = null;
		_currentConstantUploadOffset = 0;
	}

	private static ulong Align(ulong size, ulong alignment)
	{
		return (size + alignment - 1) & ~(alignment - 1);
	}

	private void TransitionBufferIfNeeded(D3D12Buffer buffer, ResourceStates targetState)
	{
		if (buffer.Resource.Handle is null || (buffer.CurrentState & targetState) == targetState)
		{
			return;
		}

		var transition = new ResourceTransitionBarrier
		{
			PResource = buffer.Resource.Handle,
			Subresource = D3D12Api.ResourceBarrierAllSubresources,
			StateBefore = buffer.CurrentState,
			StateAfter = targetState
		};

		var native = new ResourceBarrier
		{
			Type = ResourceBarrierType.Transition,
			Flags = ResourceBarrierFlags.None
		};
		native.Anonymous.Transition = transition;
		CommandList.ResourceBarrier(1, &native);
		buffer.CurrentState = targetState;
	}

	private static ResourceStates ConvertResourceState(ResourceState state)
	{
		if (state == ResourceState.None)
		{
			return ResourceStates.Common;
		}

		ResourceStates result = 0;

		if ((state & ResourceState.Common) != 0)
		{
			result |= ResourceStates.Common;
		}

		if ((state & ResourceState.RenderTarget) != 0)
		{
			result |= ResourceStates.RenderTarget;
		}

		if ((state & ResourceState.DepthWrite) != 0)
		{
			result |= ResourceStates.DepthWrite;
		}

		if ((state & ResourceState.ShaderResource) != 0)
		{
			result |= ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource;
		}

		if ((state & ResourceState.UnorderedAccess) != 0)
		{
			result |= ResourceStates.UnorderedAccess;
		}

		if ((state & ResourceState.CopySource) != 0)
		{
			result |= ResourceStates.CopySource;
		}

		if ((state & ResourceState.CopyDestination) != 0)
		{
			result |= ResourceStates.CopyDest;
		}

		if ((state & ResourceState.IndirectArgument) != 0)
		{
			result |= ResourceStates.IndirectArgument;
		}

		if ((state & ResourceState.Present) != 0)
		{
			result |= ResourceStates.Present;
		}

		return result == 0 ? ResourceStates.Common : result;
	}

	public void Barrier(in ResourceBarrierDescription barrier)
	{
		ResourceBarrier native;
		if (TryBuildTransition(barrier, out native, out var trackedBuffer, out var after) == false)
		{
			return;
		}

		CommandList.ResourceBarrier(1, &native);
		if (trackedBuffer is not null)
		{
			trackedBuffer.CurrentState = after;
		}
	}

	public void SynchronizeUnorderedAccess(IGfxResource resource)
	{
		ID3D12Resource* nativeResource = resource switch
		{
			ID3D12BackendTexture texture => texture.Resource,
			D3D12Buffer buffer => buffer.Resource.Handle,
			_ => throw new InvalidOperationException("UAV synchronization targeted an unsupported resource type.")
		};
		if (nativeResource is null)
		{
			throw new InvalidOperationException("UAV synchronization targeted a null resource.");
		}
		InsertUavBarrier(nativeResource);
	}

	/// <summary>
	/// Issues a pass's transitions in one call. Each separate ResourceBarrier call is a point the driver
	/// may drain and flush caches at, so a pass that transitions a dozen resources pays a dozen of them
	/// when the work only needs one.
	/// </summary>
	public void Barriers(ReadOnlySpan<ResourceBarrierDescription> barriers)
	{
		if (barriers.Length == 0)
		{
			return;
		}

		// Stack space for the common case; a pass transitioning more than this is rare enough that the
		// rented buffer costs nothing measurable.
		const int StackBarrierCapacity = 16;
		var native = barriers.Length <= StackBarrierCapacity
			? stackalloc ResourceBarrier[StackBarrierCapacity]
			: new ResourceBarrier[barriers.Length];

		var count = 0;
		for (var i = 0; i < barriers.Length; i++)
		{
			if (TryBuildTransition(barriers[i], out var transition, out var trackedBuffer, out var after) == false)
			{
				continue;
			}

			// Two transitions of the same resource cannot share a call: within one call they are
			// unordered, so a chained A->B, B->C would be ambiguous. Close the batch and start another,
			// which keeps them ordered while still batching everything around them.
			if (count > 0 && ContainsResource(native[..count], transition.Anonymous.Transition.PResource))
			{
				SubmitBarrierBatch(native[..count]);
				count = 0;
			}

			native[count++] = transition;
			if (trackedBuffer is not null)
			{
				trackedBuffer.CurrentState = after;
			}
		}

		if (count > 0)
		{
			SubmitBarrierBatch(native[..count]);
		}
	}

	private void SubmitBarrierBatch(ReadOnlySpan<ResourceBarrier> batch)
	{
		fixed (ResourceBarrier* batchPtr = batch)
		{
			CommandList.ResourceBarrier((uint)batch.Length, batchPtr);
		}
	}

	private static bool ContainsResource(ReadOnlySpan<ResourceBarrier> batch, ID3D12Resource* resource)
	{
		for (var i = 0; i < batch.Length; i++)
		{
			if (batch[i].Anonymous.Transition.PResource == resource)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Resolves a barrier description to its native transition, reporting false for a no-op transition
	/// that should be dropped rather than submitted.
	/// </summary>
	private static bool TryBuildTransition(
		in ResourceBarrierDescription barrier,
		out ResourceBarrier native,
		out D3D12Buffer? trackedBuffer,
		out ResourceStates after)
	{
		native = default;
		trackedBuffer = null;
		after = default;

		ID3D12Resource* resource = null;
		if (barrier.Resource is ID3D12BackendTexture texture)
		{
			resource = texture.Resource;
		}
		else if (barrier.Resource is D3D12Buffer buffer)
		{
			resource = buffer.Resource.Handle;
			trackedBuffer = buffer;
		}
		else
		{
			throw new InvalidOperationException("Resource barrier targeted an unsupported resource type.");
		}

		if (resource is null)
		{
			throw new InvalidOperationException("Resource pointer was null while issuing a barrier.");
		}

		var before = ConvertResourceState(barrier.Before);
		after = ConvertResourceState(barrier.After);
		if (before == after)
		{
			trackedBuffer = null;
			return false;
		}

		native = new ResourceBarrier
		{
			Type = ResourceBarrierType.Transition,
			Flags = ResourceBarrierFlags.None
		};
		native.Anonymous.Transition = new ResourceTransitionBarrier
		{
			PResource = resource,
			Subresource = D3D12Api.ResourceBarrierAllSubresources,
			StateBefore = before,
			StateAfter = after
		};
		return true;
	}
	/// <summary>
	/// Compacted sizes of a list's bottom-level builds: written by the GPU into a default-heap buffer, as postbuild
	/// information must be, and copied into a persistently mapped readback buffer for the CPU.
	/// </summary>
	internal sealed class PostbuildInfoPage : IDisposable
	{
		// D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_COMPACTED_SIZE_DESC is one UINT64.
		public const int SlotSizeInBytes = sizeof(ulong);
		public const int SlotCount = 4096;

		public PostbuildInfoPage(ComPtr<ID3D12Resource> buffer, ComPtr<ID3D12Resource> readback, ulong* mappedReadback)
		{
			Buffer = buffer;
			Readback = readback;
			MappedReadback = mappedReadback;
		}

		public ComPtr<ID3D12Resource> Buffer { get; private set; }
		public ComPtr<ID3D12Resource> Readback { get; private set; }
		public ulong* MappedReadback { get; private set; }

		// Buffers are created in COMMON whatever state is asked for; see D3D12Device.CreateBuffer.
		public ResourceStates State { get; set; } = ResourceStates.Common;

		public void Dispose()
		{
			if (MappedReadback is not null)
			{
				Readback.Unmap(0, (Silk.NET.Direct3D12.Range*)null);
				MappedReadback = null;
			}

			Readback.Dispose();
			Buffer.Dispose();
			Readback = default;
			Buffer = default;
		}
	}
}
