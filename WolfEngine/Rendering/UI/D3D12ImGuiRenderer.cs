using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Numerics;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Backend.D3D12;
using WolfEngine.Rendering.Shaders;
using D3DRange = Silk.NET.Direct3D12.Range;
using D3DVertexBufferView = Silk.NET.Direct3D12.VertexBufferView;
using D3DIndexBufferView = Silk.NET.Direct3D12.IndexBufferView;
using D3DViewport = Silk.NET.Direct3D12.Viewport;
using D3DRect = Silk.NET.Maths.Box2D<int>;
using D3DFillMode = Silk.NET.Direct3D12.FillMode;
using D3DCullMode = Silk.NET.Direct3D12.CullMode;
using D3DPrimitiveTopologyType = Silk.NET.Direct3D12.PrimitiveTopologyType;

namespace WolfEngine.Rendering.UI;

internal unsafe sealed class D3D12UiRenderer : IImGuiRenderer
{
	private const uint InvalidDescriptorValue = 0xFFFFFFFF;

	private sealed class UiBufferSet
	{
		public ComPtr<ID3D12Resource> VertexBuffer;
		public ComPtr<ID3D12Resource> IndexBuffer;
		public int VertexBufferSize;
		public int IndexBufferSize;
	}

	private ComPtr<ID3D12Device> _device;
	private IGfxDevice? _gfxDevice;
	private readonly ShaderSource _shaderSource;
	private readonly GraphicsShader _shader;
	private D3D12DescriptorTable? _bindlessTable;
	private uint _fallbackTextureHandleValue = InvalidDescriptorValue;
	private readonly bool _sampleTexture;

	private ComPtr<ID3D12DescriptorHeap> _srvHeap;
	private GpuDescriptorHandle _srvGpuHandle;
	private ComPtr<ID3D12Resource> _fontTexture;
	private ComPtr<ID3D12PipelineState> _pipelineState;
	private ComPtr<ID3D12RootSignature> _rootSignature;
	// This renderer builds its pipeline state itself rather than through the device's pipeline cache, so it rebuilds
	// it when the applied shader revision moves past the one it was built at.
	private long _pipelineRevision;
	private readonly List<UiBufferSet> _availableBuffers = new();
	private UiBufferSet? _recordingBuffers;
	private int _fontTextureWidth;
	private int _fontTextureHeight;
	private bool _fontUploaded;
	private readonly string _pixelEntryPoint;
	private bool _disposed;

	public D3D12UiRenderer(ShaderSource shaderSource, bool sampleTexture = true)
	{
		_shaderSource = shaderSource ?? throw new ArgumentNullException(nameof(shaderSource));
		_pixelEntryPoint = "fragmentShader";
		_shader = new GraphicsShader(shaderSource, EngineShaderPrograms.ImGui, "vertexShader", _pixelEntryPoint);
		_sampleTexture = sampleTexture;
	}

	public void EnsureResources(IGfxDevice device, UiFrameData frame)
	{
		if (_device.Handle is null)
		{
			if (device is not D3D12Device d3d12Device)
			{
				return;
			}

			_device = d3d12Device.NativeDevice;
			_gfxDevice = device;
			_bindlessTable = d3d12Device.BindlessDescriptorTable;
			_fallbackTextureHandleValue = _bindlessTable.GetOrCreateFallbackHandles().ShaderResourceView.Value;
		}

		_shader.EnsureCurrent(device);
		if (_pipelineState.Handle is null || _pipelineRevision != _shaderSource.AppliedRevision)
		{
			DisposePipeline();
			CreatePipeline();
			_pipelineRevision = _shaderSource.AppliedRevision;
		}

		if (frame.HasFontAtlas)
		{
			if (NeedsFontUpload(frame.FontAtlas))
			{
				DisposeFontResources();
				CreateFontTexture(frame.FontAtlas);
				if (_fontTexture.Handle is null)
				{
					return;
				}

				CreateSrv();
				_fontTextureWidth = frame.FontAtlas.Width;
				_fontTextureHeight = frame.FontAtlas.Height;
				_fontUploaded = true;
			}

			frame.MarkFontAtlasUploaded();
		}
	}

	private void DisposePipeline()
	{
		if (_pipelineState.Handle is not null)
		{
			_pipelineState.Dispose();
		}

		if (_rootSignature.Handle is not null)
		{
			_rootSignature.Dispose();
		}

		_pipelineState = default;
		_rootSignature = default;
	}

	public void Record(IGfxCommandList targetCommandList, UiFrameData frame, IGfxTexture finalColorTarget, bool clearTarget,
		ColorRGBA? clearColor = null)
	{
		var finalColor = finalColorTarget as ID3D12BackendTexture;
		if (finalColor is null)
		{
			return;
		}

		var commandList = (targetCommandList as Backend.D3D12.D3D12CommandList)
			                  ?? throw new InvalidOperationException("UI renderer requires a D3D12 command list.");
		var native = (ID3D12GraphicsCommandList*) commandList.CommandList.Handle;

		var rtvHandle = finalColor.RenderTargetView
		                ?? throw new InvalidOperationException("Final color target missing RTV.");
		native->OMSetRenderTargets(1, &rtvHandle, 0, null);
		if (clearTarget)
		{
			var resolvedClear = clearColor ?? new ColorRGBA(0.05f, 0.05f, 0.05f, 1.0f);
			var clearValues = stackalloc float[4] { resolvedClear.R, resolvedClear.G, resolvedClear.B, resolvedClear.A };
			native->ClearRenderTargetView(rtvHandle, clearValues, 0, null);
		}

		if (frame.CommandCount == 0)
		{
			return;
		}

		if (_pipelineState.Handle is null || _fontTexture.Handle is null)
		{
			return;
		}

		var buffers = AcquireBuffers(frame);

		byte* vertexMapped = null;
		byte* indexMapped = null;

		SilkMarshal.ThrowHResult(buffers.VertexBuffer.Map(0, (D3DRange*) null, (void**) &vertexMapped));
		SilkMarshal.ThrowHResult(buffers.IndexBuffer.Map(0, (D3DRange*) null, (void**) &indexMapped));

		fixed (UiVertex* srcVerts = frame.Vertices)
		{
			var size = frame.VertexCount * Unsafe.SizeOf<UiVertex>();
			Buffer.MemoryCopy(srcVerts, vertexMapped, size, size);
		}

		fixed (uint* srcIndices = frame.Indices)
		{
			var size = frame.IndexCount * sizeof(uint);
			Buffer.MemoryCopy(srcIndices, indexMapped, size, size);
		}

		buffers.VertexBuffer.Unmap(0, (D3DRange*) null);
		buffers.IndexBuffer.Unmap(0, (D3DRange*) null);

		var viewport = new D3DViewport
		{
			TopLeftX = 0,
			TopLeftY = 0,
			Width = frame.FramebufferSize.X,
			Height = frame.FramebufferSize.Y,
			MinDepth = 0.0f,
			MaxDepth = 1.0f
		};
		native->RSSetViewports(1, &viewport);

		native->SetGraphicsRootSignature(_rootSignature.Handle);
		native->SetPipelineState(_pipelineState.Handle);

		native->IASetPrimitiveTopology(Silk.NET.Core.Native.D3DPrimitiveTopology.D3DPrimitiveTopologyTrianglelist);

		var vbView = new D3DVertexBufferView
		{
			BufferLocation = buffers.VertexBuffer.GetGPUVirtualAddress(),
			StrideInBytes = (uint) Unsafe.SizeOf<UiVertex>(),
			SizeInBytes = (uint) buffers.VertexBufferSize
		};

		var ibView = new D3DIndexBufferView
		{
			BufferLocation = buffers.IndexBuffer.GetGPUVirtualAddress(),
			SizeInBytes = (uint) buffers.IndexBufferSize,
			Format = Format.FormatR32Uint
		};

		native->IASetVertexBuffers(0, 1, &vbView);
		native->IASetIndexBuffer(&ibView);

		var L = frame.DisplayPos.X;
		var R = frame.DisplayPos.X + frame.DisplaySize.X;
		var T = frame.DisplayPos.Y;
		var B = frame.DisplayPos.Y + frame.DisplaySize.Y;

		var projectionWriter = _shader.Writer("Projection");
		projectionWriter.Clear();
		projectionWriter.SetMatrix4x4(
			"ProjectionMatrix",
			new Matrix4x4(
				2.0f / (R - L), 0.0f, 0.0f, 0.0f,
				0.0f, 2.0f / (T - B), 0.0f, 0.0f,
				0.0f, 0.0f, 0.5f, 0.0f,
				(R + L) / (L - R), (T + B) / (B - T), 0.5f, 1.0f));
		var projectionBytes = projectionWriter.AsBytes();
		fixed (byte* projPtr = projectionBytes)
		{
			native->SetGraphicsRoot32BitConstants(1, (uint)projectionBytes.Length / 4, projPtr, 0);
		}

		var scaleX = 1.0f;
		var scaleY = 1.0f;
		if (frame.DisplaySize.X > 0.0f && frame.DisplaySize.Y > 0.0f)
		{
			scaleX = frame.FramebufferSize.X / frame.DisplaySize.X;
			scaleY = frame.FramebufferSize.Y / frame.DisplaySize.Y;
		}

		var activeTextureId = nint.Zero;
		var hasActiveTexture = false;

		for (var i = 0; i < frame.CommandCount; i++)
		{
			var cmd = frame.Commands[i];

			// An image is uploaded by the render graph; until it is, there is nothing to draw.
			if (cmd.IsWaitingForImage)
			{
				continue;
			}

			var textureId = cmd.SampledResources is { } sampledResources
				? (nint)sampledResources.ShaderResourceView.Value
				: cmd.TextureId;
			if (hasActiveTexture == false || textureId != activeTextureId)
			{
				ResolveTextureBinding(textureId, out var heap, out var textureHandle);
				native->SetDescriptorHeaps(1, &heap);
				commandList.NotifyExternalDescriptorHeapBinding();
				native->SetGraphicsRootDescriptorTable(0, textureHandle);
				activeTextureId = textureId;
				hasActiveTexture = true;
			}
			var draw = _shader.Writer("UiDraw");
			draw.Clear();
			draw.SetUInt("sampleTexture", cmd.ResolveSampleMode(_sampleTexture));
			draw.SetFloat("distanceRange", cmd.DistanceRange);
			draw.SetFloat("textDilation", cmd.TextDilation);
			fixed (byte* constants = draw.AsBytes()) native->SetGraphicsRoot32BitConstants(2, (uint)draw.AsBytes().Length / 4, constants, 0);

			var clip = cmd.ClipRect;
			var clipX1 = (int) Math.Floor((clip.X - frame.DisplayPos.X) * scaleX);
			var clipY1 = (int) Math.Floor((clip.Y - frame.DisplayPos.Y) * scaleY);
			var clipX2 = (int) Math.Ceiling((clip.Z - frame.DisplayPos.X) * scaleX);
			var clipY2 = (int) Math.Ceiling((clip.W - frame.DisplayPos.Y) * scaleY);

			if (clipX1 < 0) clipX1 = 0;
			if (clipY1 < 0) clipY1 = 0;
			if (clipX2 > frame.FramebufferSize.X) clipX2 = (int) frame.FramebufferSize.X;
			if (clipY2 > frame.FramebufferSize.Y) clipY2 = (int) frame.FramebufferSize.Y;
			if (clipX2 <= clipX1 || clipY2 <= clipY1)
			{
				continue;
			}

			var clipRect = new D3DRect(clipX1, clipY1, clipX2, clipY2);
			native->RSSetScissorRects(1, &clipRect);

			native->DrawIndexedInstanced((uint) cmd.ElemCount, 1, (uint) cmd.IdxOffset, (int) cmd.VtxOffset, 0);
		}

		FinalizeFrameBuffers();
	}

	private void ResolveTextureBinding(
		nint textureId,
		out ID3D12DescriptorHeap* heap,
		out GpuDescriptorHandle handle)
	{
		if (textureId == UiTextureIds.FontAtlas)
		{
			heap = _srvHeap.Handle;
			handle = _srvGpuHandle;
			return;
		}

		if (_bindlessTable is null)
		{
			heap = _srvHeap.Handle;
			handle = _srvGpuHandle;
			return;
		}

		var packedHandle = textureId switch
		{
			0 => _fallbackTextureHandleValue,
			// An unresolved viewport sentinel means the view had no output this frame.
			_ when UiTextureIds.IsViewport(textureId) => _fallbackTextureHandleValue,
			_ => unchecked((uint)(nuint)textureId)
		};

		if (_bindlessTable.TryGetShaderResourceGpuHandle(packedHandle, out var resolvedHandle))
		{
			heap = _bindlessTable.DescriptorHeap.Handle;
			handle = resolvedHandle;
			return;
		}

		if (_bindlessTable.TryGetShaderResourceGpuHandle(_fallbackTextureHandleValue, out var fallbackHandle))
		{
			heap = _bindlessTable.DescriptorHeap.Handle;
			handle = fallbackHandle;
			return;
		}

		heap = _srvHeap.Handle;
		handle = _srvGpuHandle;
	}

	private UiBufferSet AcquireBuffers(UiFrameData frame)
	{
		var vertexBytes = frame.VertexCount * Unsafe.SizeOf<UiVertex>();
		var indexBytes = frame.IndexCount * sizeof(uint);
		var requiredVertexBytes = (int)Math.Max(vertexBytes, 65536);
		var requiredIndexBytes = (int)Math.Max(indexBytes, 65536);

		for (var i = 0; i < _availableBuffers.Count; i++)
		{
			var candidate = _availableBuffers[i];
			if (candidate.VertexBufferSize < requiredVertexBytes || candidate.IndexBufferSize < requiredIndexBytes)
			{
				continue;
			}

			_availableBuffers.RemoveAt(i);
			_recordingBuffers = candidate;
			return candidate;
		}

		var buffers = new UiBufferSet
		{
			VertexBufferSize = requiredVertexBytes,
			IndexBufferSize = requiredIndexBytes
		};
		CreateUploadBuffer(ref buffers.VertexBuffer, (ulong)requiredVertexBytes);
		CreateUploadBuffer(ref buffers.IndexBuffer, (ulong)requiredIndexBytes);
		_recordingBuffers = buffers;
		return buffers;
	}

	private void FinalizeFrameBuffers()
	{
		if (_recordingBuffers is null)
		{
			return;
		}

		var used = _recordingBuffers;
		_recordingBuffers = null;
		if (_gfxDevice is null)
		{
			RecycleOrDispose(used);
			return;
		}

		_gfxDevice.Retire(
			() => RecycleOrDispose(used),
			"D3D12 UI buffer-set recycle");
	}

	private void RecycleOrDispose(UiBufferSet buffers)
	{
		if (_disposed)
		{
			DisposeBufferSet(buffers);
			return;
		}

		_availableBuffers.Add(buffers);
	}

	private static void DisposeBufferSet(UiBufferSet buffers)
	{
		buffers.VertexBuffer.Dispose();
		buffers.IndexBuffer.Dispose();
	}

	private bool NeedsFontUpload(UiTextureAtlas atlas)
	{
		return _fontUploaded == false ||
		       _fontTexture.Handle is null ||
		       _srvHeap.Handle is null ||
		       _fontTextureWidth != atlas.Width ||
		       _fontTextureHeight != atlas.Height;
	}

	private void DisposeFontResources()
	{
		if (_srvHeap.Handle is not null) _srvHeap.Dispose();
		if (_fontTexture.Handle is not null) _fontTexture.Dispose();
		_srvHeap = default;
		_srvGpuHandle = default;
		_fontTexture = default;
		_fontTextureWidth = 0;
		_fontTextureHeight = 0;
		_fontUploaded = false;
	}

	private void CreateUploadBuffer(ref ComPtr<ID3D12Resource> buffer, ulong size)
	{
		var desc = new ResourceDesc
		{
			Dimension = ResourceDimension.Buffer,
			Alignment = 0,
			Width = size,
			Height = 1,
			DepthOrArraySize = 1,
			MipLevels = 1,
			Format = Format.FormatUnknown,
			SampleDesc = new SampleDesc(1, 0),
			Layout = TextureLayout.LayoutRowMajor,
			Flags = ResourceFlags.None
		};

		var heap = new HeapProperties(HeapType.Upload);
		SilkMarshal.ThrowHResult(_device.CreateCommittedResource(
			&heap,
			HeapFlags.None,
			in desc,
			ResourceStates.GenericRead,
			null,
			out buffer));
	}

	private void CreateFontTexture(in UiTextureAtlas atlas)
	{
		if (atlas.PixelsRgba.Length == 0 || atlas.Width == 0 || atlas.Height == 0)
		{
			return;
		}

		var textureDesc = new ResourceDesc
		{
			Dimension = ResourceDimension.Texture2D,
			Alignment = 0,
			Width = (ulong) atlas.Width,
			Height = (uint) atlas.Height,
			DepthOrArraySize = 1,
			MipLevels = 1,
			Format = Format.FormatR8G8B8A8Unorm,
			SampleDesc = new SampleDesc(1, 0),
			Layout = TextureLayout.LayoutUnknown,
			Flags = ResourceFlags.None
		};

		var defaultHeap = new HeapProperties(HeapType.Default);
		SilkMarshal.ThrowHResult(_device.CreateCommittedResource(
			&defaultHeap,
			HeapFlags.None,
			in textureDesc,
			ResourceStates.CopyDest,
			null,
			out _fontTexture));

		PlacedSubresourceFootprint layout = default;
		uint numRows = 0;
		ulong rowSize = 0;
		ulong uploadSize = 0;
		_device.GetCopyableFootprints(in textureDesc, 0, 1, 0, &layout, &numRows, &rowSize, &uploadSize);

		var uploadDesc = new ResourceDesc
		{
			Dimension = ResourceDimension.Buffer,
			Alignment = 0,
			Width = uploadSize,
			Height = 1,
			DepthOrArraySize = 1,
			MipLevels = 1,
			Format = Format.FormatUnknown,
			SampleDesc = new SampleDesc(1, 0),
			Layout = TextureLayout.LayoutRowMajor,
			Flags = ResourceFlags.None
		};

		var uploadHeap = new HeapProperties(HeapType.Upload);
		ComPtr<ID3D12Resource> uploadBuffer;
		SilkMarshal.ThrowHResult(_device.CreateCommittedResource(
			&uploadHeap,
			HeapFlags.None,
			in uploadDesc,
			ResourceStates.GenericRead,
			null,
			out uploadBuffer));

		byte* mapped = null;
		SilkMarshal.ThrowHResult(uploadBuffer.Map(0, (D3DRange*) null, (void**) &mapped));

		fixed (byte* src = atlas.PixelsRgba)
		{
			for (var row = 0u; row < numRows; row++)
			{
				var dest = mapped + layout.Offset + row * layout.Footprint.RowPitch;
				var srcRow = src + row * (ulong) atlas.Width * 4;
				Buffer.MemoryCopy(srcRow, dest, layout.Footprint.RowPitch, (ulong) atlas.Width * 4);
			}
		}

		uploadBuffer.Unmap(0, (D3DRange*) null);

		ComPtr<ID3D12CommandAllocator> allocator;
		SilkMarshal.ThrowHResult(_device.CreateCommandAllocator(CommandListType.Direct, out allocator));
		ComPtr<ID3D12GraphicsCommandList> uploadList;
		SilkMarshal.ThrowHResult(
			_device.CreateCommandList<ID3D12CommandAllocator, ID3D12PipelineState, ID3D12GraphicsCommandList>(
				0,
				CommandListType.Direct,
				allocator,
				default,
				out uploadList));

		var dstLocation = new TextureCopyLocation
		{
			PResource = _fontTexture.Handle,
			Type = TextureCopyType.SubresourceIndex
		};
		dstLocation.Anonymous.SubresourceIndex = 0;

		var srcLocation = new TextureCopyLocation
		{
			PResource = uploadBuffer.Handle,
			Type = TextureCopyType.PlacedFootprint
		};
		srcLocation.Anonymous.PlacedFootprint = layout;

		uploadList.CopyTextureRegion(&dstLocation, 0, 0, 0, &srcLocation, (Box*) null);

		var barrier = new ResourceBarrier {Type = ResourceBarrierType.Transition, Flags = ResourceBarrierFlags.None};
		barrier.Anonymous.Transition = new()
		{
			PResource = _fontTexture.Handle,
			Subresource = D3D12.ResourceBarrierAllSubresources,
			StateBefore = ResourceStates.CopyDest,
			StateAfter = ResourceStates.PixelShaderResource
		};
		uploadList.ResourceBarrier(1, &barrier);
		SilkMarshal.ThrowHResult(uploadList.Close());

		var queueDesc = new CommandQueueDesc
		{
			Type = CommandListType.Direct,
			Priority = 0,
			Flags = CommandQueueFlags.None,
			NodeMask = 0
		};
		ComPtr<ID3D12CommandQueue> queue;
		SilkMarshal.ThrowHResult(_device.CreateCommandQueue(in queueDesc, out queue));

		ID3D12CommandList* lists = (ID3D12CommandList*) uploadList.Handle;
		queue.Handle->ExecuteCommandLists(1, &lists);

		ComPtr<ID3D12Fence> fence;
		SilkMarshal.ThrowHResult(_device.CreateFence(0, FenceFlags.None, out fence));
		const ulong fenceValue = 1;
		SilkMarshal.ThrowHResult(queue.Handle->Signal(fence.Handle, fenceValue));
		while (fence.Handle->GetCompletedValue() < fenceValue)
		{
			Thread.Sleep(0);
		}

		fence.Dispose();
		queue.Dispose();
		uploadList.Dispose();
		allocator.Dispose();
		uploadBuffer.Dispose();
	}

	private void CreateSrv()
	{
		var heapDesc = new DescriptorHeapDesc
		{
			Type = DescriptorHeapType.CbvSrvUav,
			NumDescriptors = 1,
			Flags = DescriptorHeapFlags.ShaderVisible,
			NodeMask = 0
		};

		SilkMarshal.ThrowHResult(_device.CreateDescriptorHeap(in heapDesc, out _srvHeap));
		_srvGpuHandle = _srvHeap.GetGPUDescriptorHandleForHeapStart();
		var srvCpuHandle = _srvHeap.GetCPUDescriptorHandleForHeapStart();

		const uint DefaultShader4ComponentMapping = 5768; // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING

		var srvDesc = new ShaderResourceViewDesc
		{
			Shader4ComponentMapping = DefaultShader4ComponentMapping,
			Format = Format.FormatR8G8B8A8Unorm,
			ViewDimension = SrvDimension.Texture2D
		};
		srvDesc.Anonymous.Texture2D = new Tex2DSrv
		{
			MipLevels = 1,
			MostDetailedMip = 0,
			ResourceMinLODClamp = 0.0f
		};

		_device.CreateShaderResourceView(_fontTexture, in srvDesc, srvCpuHandle);
	}

	private void CreatePipeline()
	{
		var sampler = stackalloc StaticSamplerDesc[1];
		sampler[0] = new StaticSamplerDesc
		{
			Filter = Filter.MinMagMipLinear,
			AddressU = TextureAddressMode.Clamp,
			AddressV = TextureAddressMode.Clamp,
			AddressW = TextureAddressMode.Clamp,
			ShaderVisibility = ShaderVisibility.Pixel,
			ComparisonFunc = ComparisonFunc.Never,
			ShaderRegister = 0,
			RegisterSpace = 0
		};

		var descriptorRanges = stackalloc DescriptorRange[1];
		descriptorRanges[0] = new DescriptorRange
		{
			RangeType = DescriptorRangeType.Srv,
			NumDescriptors = 1,
			BaseShaderRegister = 0,
			RegisterSpace = 0,
			OffsetInDescriptorsFromTableStart = 0
		};

		var projectionWriter = _shader.Writer("Projection");
		var drawWriter = _shader.Writer("UiDraw");
		if (projectionWriter.RegisterIndex != 0)
		{
			throw new InvalidOperationException(
				$"Expected ImGui projection constants at b0, but reflection returned b{projectionWriter.RegisterIndex}.");
		}

		var rootParameters = stackalloc RootParameter[3];
		rootParameters[0] = default;
		rootParameters[0].ParameterType = RootParameterType.TypeDescriptorTable;
		rootParameters[0].Anonymous.DescriptorTable = new()
		{
			NumDescriptorRanges = 1,
			PDescriptorRanges = descriptorRanges
		};
		rootParameters[0].ShaderVisibility = ShaderVisibility.Pixel;

		rootParameters[1] = default;
		rootParameters[1].ParameterType = RootParameterType.Type32BitConstants;
		rootParameters[1].Anonymous.Constants = new()
		{
			ShaderRegister = 0,
			RegisterSpace = 0,
			Num32BitValues = (uint)projectionWriter.AsBytes().Length / 4
		};
		rootParameters[1].ShaderVisibility = ShaderVisibility.Vertex;
		rootParameters[2] = default;
		rootParameters[2].ParameterType = RootParameterType.Type32BitConstants;
		rootParameters[2].Anonymous.Constants = new() { ShaderRegister = 1, RegisterSpace = 0,
			Num32BitValues = (uint)drawWriter.AsBytes().Length / 4 };
		rootParameters[2].ShaderVisibility = ShaderVisibility.Pixel;

		var rootSignatureDesc = new RootSignatureDesc
		{
			NumParameters = 3,
			PParameters = rootParameters,
			NumStaticSamplers = 1,
			PStaticSamplers = sampler,
			Flags = RootSignatureFlags.AllowInputAssemblerInputLayout
		};

		var versionedDesc = new VersionedRootSignatureDesc
		{
			Version = D3DRootSignatureVersion.Version10
		};
		versionedDesc.Anonymous.Desc10 = rootSignatureDesc;

		ID3D10Blob* rootSignatureBlob = null;
		ID3D10Blob* rootSignatureError = null;
		var serializeResult =
			D3D12.GetApi().SerializeVersionedRootSignature(&versionedDesc, &rootSignatureBlob, &rootSignatureError);
		try
		{
			HandleRootSignatureErrors(serializeResult, rootSignatureError, "imgui");

			SilkMarshal.ThrowHResult(_device.CreateRootSignature(
				0,
				rootSignatureBlob->GetBufferPointer(),
				rootSignatureBlob->GetBufferSize(),
				out _rootSignature));
		}
		finally
		{
			if (rootSignatureBlob is not null)
			{
				rootSignatureBlob->Release();
			}

			if (rootSignatureError is not null)
			{
				rootSignatureError->Release();
			}
		}

		var vertexShader = (_shader.Bytecode.Vertex
			?? throw new InvalidOperationException("ImGui D3D12 vertex bytecode was missing from reflection compile result.")).ToArray();
		var pixelShader = (_shader.Bytecode.Pixel
			?? throw new InvalidOperationException("ImGui D3D12 pixel bytecode was missing from reflection compile result.")).ToArray();

		Span<byte> positionSemantic = stackalloc byte["POSITION".Length + 1];
		Span<byte> texcoordSemantic = stackalloc byte["TEXCOORD".Length + 1];
		Span<byte> colorSemantic = stackalloc byte["COLOR".Length + 1];
		"POSITION"u8.CopyTo(positionSemantic);
		"TEXCOORD"u8.CopyTo(texcoordSemantic);
		"COLOR"u8.CopyTo(colorSemantic);

		var inputElements = stackalloc InputElementDesc[3];
		fixed (byte* positionPtr = positionSemantic)
		fixed (byte* texcoordPtr = texcoordSemantic)
		fixed (byte* colorPtr = colorSemantic)
		{
			inputElements[0] = new InputElementDesc
			{
				SemanticName = positionPtr,
				SemanticIndex = 0,
				Format = Format.FormatR32G32Float,
				InputSlot = 0,
				AlignedByteOffset = 0,
				InputSlotClass = InputClassification.PerVertexData,
				InstanceDataStepRate = 0
			};

			inputElements[1] = new InputElementDesc
			{
				SemanticName = texcoordPtr,
				SemanticIndex = 0,
				Format = Format.FormatR32G32Float,
				InputSlot = 0,
				AlignedByteOffset = 8,
				InputSlotClass = InputClassification.PerVertexData,
				InstanceDataStepRate = 0
			};

			inputElements[2] = new InputElementDesc
			{
				SemanticName = colorPtr,
				SemanticIndex = 0,
				Format = Format.FormatR8G8B8A8Unorm,
				InputSlot = 0,
				AlignedByteOffset = 16,
				InputSlotClass = InputClassification.PerVertexData,
				InstanceDataStepRate = 0
			};

			var inputLayout = new InputLayoutDesc
			{
				PInputElementDescs = inputElements,
				NumElements = 3
			};

			var blendState = new BlendDesc
			{
				AlphaToCoverageEnable = 0,
				IndependentBlendEnable = 0
			};
			blendState.RenderTarget[0] = new RenderTargetBlendDesc
			{
				BlendEnable = 1,
				LogicOpEnable = 0,
				SrcBlend = Blend.SrcAlpha,
				DestBlend = Blend.InvSrcAlpha,
				BlendOp = BlendOp.Add,
				SrcBlendAlpha = Blend.One,
				DestBlendAlpha = Blend.InvSrcAlpha,
				BlendOpAlpha = BlendOp.Add,
				LogicOp = LogicOp.Noop,
				RenderTargetWriteMask = 0x0F
			};

			var rasterizerState = new RasterizerDesc
			{
				FillMode = D3DFillMode.Solid,
				CullMode = D3DCullMode.None,
				FrontCounterClockwise = 0,
				DepthBias = 0,
				DepthBiasClamp = 0.0f,
				SlopeScaledDepthBias = 0.0f,
				DepthClipEnable = 1,
				MultisampleEnable = 0,
				AntialiasedLineEnable = 0,
				ForcedSampleCount = 0,
				ConservativeRaster = ConservativeRasterizationMode.Off
			};

			var depthStencilState = new DepthStencilDesc
			{
				DepthEnable = 0,
				DepthWriteMask = DepthWriteMask.Zero,
				DepthFunc = ComparisonFunc.Always,
				StencilEnable = 0,
				StencilReadMask = 0,
				StencilWriteMask = 0
			};

			fixed (byte* vsPtr = vertexShader)
			fixed (byte* psPtr = pixelShader)
			{
				var shaderBytecodeVS = new ShaderBytecode {PShaderBytecode = vsPtr, BytecodeLength = (nuint) vertexShader.Length};
				var shaderBytecodePS = new ShaderBytecode {PShaderBytecode = psPtr, BytecodeLength = (nuint) pixelShader.Length};

				var psoDesc = new GraphicsPipelineStateDesc
				{
					PRootSignature = _rootSignature.Handle,
					VS = shaderBytecodeVS,
					PS = shaderBytecodePS,
					BlendState = blendState,
					SampleMask = uint.MaxValue,
					RasterizerState = rasterizerState,
					DepthStencilState = depthStencilState,
					InputLayout = inputLayout,
					IBStripCutValue = IndexBufferStripCutValue.ValueDisabled,
					PrimitiveTopologyType = D3DPrimitiveTopologyType.Triangle,
					NumRenderTargets = 1,
					DSVFormat = Format.FormatUnknown,
					SampleDesc = new SampleDesc(1, 0),
					NodeMask = 0,
					CachedPSO = default,
					Flags = PipelineStateFlags.None
				};

				psoDesc.RTVFormats[0] = Format.FormatB8G8R8A8Unorm;

				SilkMarshal.ThrowHResult(_device.CreateGraphicsPipelineState(in psoDesc, out _pipelineState));
			}
		}
	}

	private static void HandleRootSignatureErrors(int result, ID3D10Blob* errorBlob, string kind)
	{
		string errorMessage = string.Empty;
		if (errorBlob is not null)
		{
			errorMessage = Marshal.PtrToStringAnsi((nint) errorBlob->GetBufferPointer()) ?? string.Empty;
			errorBlob->Release();
		}

		if (result < 0)
		{
			throw new InvalidOperationException($"Failed to serialize {kind} root signature: {errorMessage}");
		}
	}

	public void Dispose()
	{
		_disposed = true;
		_fontTexture.Dispose();
		_srvHeap.Dispose();
		if (_recordingBuffers is not null)
		{
			DisposeBufferSet(_recordingBuffers);
			_recordingBuffers = null;
		}
		for (var i = 0; i < _availableBuffers.Count; i++)
		{
			DisposeBufferSet(_availableBuffers[i]);
		}
		_availableBuffers.Clear();
		_pipelineState.Dispose();
		_rootSignature.Dispose();
	}
}
