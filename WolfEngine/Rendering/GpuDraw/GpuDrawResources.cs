using System.Numerics;
using System.Runtime.InteropServices;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering;

internal sealed class GpuDrawResources : IDisposable
{
	public const int IndirectCommandBufferSlotCount = 4;
	public const int MaxFramesInFlight = 4;
	/// <summary>
	/// The most slots a table can grow to, including the reserved slot zero: every index a <see cref="GpuDrawHandle"/>
	/// can name. Tables start at their initial capacity and double as the slots in use outgrow them.
	/// </summary>
	public const int MaxInstanceCount = GpuDrawHandle.MaxIndex + 1;
	public const int MaxMaterialCount = GpuDrawHandle.MaxIndex + 1;
	public const int MaxMeshCount = GpuDrawHandle.MaxIndex + 1;

	/// <summary>
	/// Batches, and so draw records. A batch needs a member and its index is the lowest free one, so there are never
	/// more batch slots in use than instance slots; batch tables are sized by <see cref="InstanceCapacity"/>.
	/// </summary>
	public const int MaxDrawCount = MaxInstanceCount;

	public const int InitialInstanceCapacity = 16384;
	public const int InitialMeshCapacity = 4096;
	public const int InitialMaterialCapacity = 4096;
	public const int MaxTerrainLayerCount = 65535 * 16;
	/// <summary>
	/// The layer table starts with room for a few dozen terrain materials and doubles when an allocation needs
	/// more, up to <see cref="MaxTerrainLayerCount"/>.
	/// </summary>
	public const int InitialTerrainLayerCapacity = 1024;
	private const int MinimumUploadBufferElementCount = 256;
	public const int HardeningCounterCount = 16;
	public const int MaxShadowViewCount = ShadowMapPass.MaxCascadeCount;
	// The shaders the shared constant buffers are sized from.
	private readonly GraphicsShader _gBufferShader;
	private readonly GraphicsShader _shadowShader;
	private readonly GraphicsShader _transparentShader;
	private readonly GraphicsShader _debugPrimitiveShader;

	public IGfxBuffer? InstanceBuffer { get; private set; }
	public IGfxBuffer? MaterialBuffer { get; private set; }

	/// <summary>The optional shading features of the materials in <see cref="MaterialBuffer"/>.</summary>
	public GpuMaterialFeatures MaterialFeatures { get; } = new();

	public IGfxBuffer? TerrainMaterialBuffer { get; private set; }
	public IGfxBuffer? TerrainLayerBuffer { get; private set; }
	public int TerrainLayerCapacity { get; private set; }
	public IGfxBuffer? MeshBuffer { get; private set; }
	public IGfxBuffer? DrawCommandBuffer { get; private set; }
	public IGfxBuffer? DrawArgsBuffer { get; private set; }
	public IGfxBuffer? ShadowDrawArgsBuffer { get; private set; }
	/// <summary>
	/// Every view's visible instances, written by culling at each batch's visible offset and read by the vertex
	/// shaders through the draw args.
	/// </summary>
	public IGfxBuffer? VisibleInstanceBuffer { get; private set; }

	/// <summary>One <see cref="InstanceCapacity"/> slice per shadow view, the way the shadow draw args are laid out.</summary>
	public IGfxBuffer? ShadowVisibleInstanceBuffer { get; private set; }

	/// <summary>The batch table, uploaded per frame slot whenever batch membership changes.</summary>
	public IGfxBuffer? BatchBuffer => _batchBuffers[_activeFrameSlot];

	/// <summary>
	/// The level of detail table, indexed like the batch table and uploaded with it. See
	/// <see cref="GpuDrawBatches.GetBatchLodTable"/>.
	/// </summary>
	public IGfxBuffer? BatchLodBuffer => _batchLodBuffers[_activeFrameSlot];

	/// <summary>
	/// Entries in each view's slice of the visible instance list. An instance with levels of detail has a slot in the
	/// batch of every level, so this can exceed <see cref="InstanceCapacity"/>.
	/// </summary>
	public int VisibleInstanceCapacity { get; private set; }
	public IGfxBuffer? InstanceGenerationBuffer => _instanceGenerationBuffers[_activeFrameSlot];
	public IGfxBuffer? MaterialGenerationBuffer => _materialGenerationBuffers[_activeFrameSlot];
	public IGfxBuffer? MeshGenerationBuffer => _meshGenerationBuffers[_activeFrameSlot];
	public IGfxBuffer? DiagnosticsCounterBuffer { get; private set; }

	/// <summary>
	/// Instance slots after <see cref="InstanceCapacity"/> that the foliage cull fills each frame with the visible
	/// placed foliage it expands, starting from <see cref="FoliageExpansionBase"/>. Zero until a scene has foliage. See
	/// docs/foliage.md.
	/// </summary>
	public int FoliageExpansionCapacity { get; private set; }

	/// <summary>The first instance slot of the foliage expansion region.</summary>
	public int FoliageExpansionBase => InstanceCapacity;

	/// <summary>
	/// The foliage cull's counters, reset every frame: expanded instances so far, then instances dropped because the
	/// expansion region was full.
	/// </summary>
	public IGfxBuffer? FoliageCounterBuffer { get; private set; }

	public const int FoliageCounterCount = 4;

	/// <summary>
	/// Slots in the instance-indexed tables, which also bounds the batch-indexed ones: draw args, batches, and each
	/// view's visible instance list. Zero until the tables are first created.
	/// </summary>
	public int InstanceCapacity { get; private set; }

	/// <summary>Slots in the mesh table and the mesh generations.</summary>
	public int MeshCapacity { get; private set; }

	/// <summary>Slots in the material and terrain material tables and the material generations.</summary>
	public int MaterialCapacity { get; private set; }

	/// <summary>
	/// Raised whenever a table is replaced by a larger one. Replacements start empty, so anything written into a
	/// table only when it changes, such as the batch table, has to be written again.
	/// </summary>
	public ulong TableGeneration { get; private set; }
	private readonly IGfxBuffer?[] _instanceUpdateBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _meshUpdateBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _materialUpdateBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _terrainMaterialUpdateBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _terrainLayerUpdateBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _clusterAabbBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _clusterHeaderBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _clusterLightIndexBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _clusterWriteCursorBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _fogCellHeaderBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _fogVolumeIndexBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _drawCountPerBucketBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _shadowDrawCountPerBucketBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _drawExecutionRangePerBucketBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _shadowDrawExecutionRangePerBucketBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _batchBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _batchLodBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _instanceGenerationBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _materialGenerationBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private readonly IGfxBuffer?[] _meshGenerationBuffers = new IGfxBuffer?[MaxFramesInFlight];
	private int _activeFrameSlot;
	private IGfxBuffer? _skinVertexBuffer;
	private IGfxBuffer? _boneMatrixBuffer;
	private IGfxBuffer? _skinnedInstanceBuffer;
	private int _activeIndirectCommandSlot;
	private ShaderConstantBufferLayout? _gBufferCameraLayout;
	private int _cameraBufferSizeInBytes;
	private int _shadowCameraBufferSizeInBytes;
	private int _transparentEnvironmentBufferSizeInBytes;
	private int _transparentLightingBufferSizeInBytes;
	private int _ddgiDebugBufferSizeInBytes;
	private int _decalProjectorCapacity;
	private ClusteredLightingFrameLayout _clusteredLightingLayout;
	private ulong _indirectBindingVersion = 1;
	private bool _pendingBindingInvalidation;

	/// <summary>One past the highest live batch index: draw records and per-batch dispatches stop here.</summary>
	public uint ActiveDrawCommandUpperBound { get; set; } = 1;

	/// <summary>One past the highest live instance index: per-instance dispatches stop here.</summary>
	public uint ActiveInstanceUpperBound { get; set; } = 1;

	/// <summary>
	/// The packed streams every mesh is suballocated from. Shared draws address them through the base
	/// vertex and start index in their draw arguments, so a pass binds these once rather than carrying
	/// per-command buffer views.
	/// </summary>
	public IGfxBuffer? PackedMeshVertexBuffer { get; set; }
	public IGfxBuffer? PackedMeshIndexBuffer { get; set; }
	public uint PackedMeshVertexStride { get; set; }

	// Skinning grows these, and Metal draw records capture their addresses, so publishing a replacement changes
	// the binding version like any other growth here.
	public IGfxBuffer? SkinVertexBuffer
	{
		get => _skinVertexBuffer;
		set => _skinVertexBuffer = PublishSkinningBuffer(_skinVertexBuffer, value, "Skin vertex buffer growth");
	}

	public IGfxBuffer? BoneMatrixBuffer
	{
		get => _boneMatrixBuffer;
		set => _boneMatrixBuffer = PublishSkinningBuffer(_boneMatrixBuffer, value, "Bone matrix buffer growth");
	}

	public IGfxBuffer? SkinnedInstanceBuffer
	{
		get => _skinnedInstanceBuffer;
		set => _skinnedInstanceBuffer = PublishSkinningBuffer(_skinnedInstanceBuffer, value, "Skinned instance table growth");
	}

	private IGfxBuffer? PublishSkinningBuffer(IGfxBuffer? current, IGfxBuffer? replacement, string reason)
	{
		if (current is not null && ReferenceEquals(current, replacement) == false)
		{
			_pendingBindingInvalidation = true;
			CommitBindingInvalidation(reason);
		}

		return replacement;
	}

	/// <summary>
	/// Publishes a single binding-version change if any buffer in the batch just completed was replaced.
	/// Consumers treat a version change as "the bindings moved this frame", so one capacity pass must
	/// count once no matter how many buffers and frame slots it touched.
	/// </summary>
	private void CommitBindingInvalidation(string reason)
	{
		if (_pendingBindingInvalidation == false)
		{
			return;
		}

		_pendingBindingInvalidation = false;
		_indirectBindingVersion = checked(_indirectBindingVersion + 1UL);
		if (GraphicsConfig.LogGpuDrawEvents)
		{
			Console.WriteLine(
				$"[gpu draw] {reason} replaced live buffers; indirect binding version is now " +
				$"{_indirectBindingVersion}, forcing a full GPU state refresh.");
		}
	}

	public GpuDrawResources(ShaderSource shaderSource)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_gBufferShader = new GraphicsShader(shaderSource, EngineShaderPrograms.GBuffer, "vertexShader", "fragmentShader");
		_shadowShader = new GraphicsShader(shaderSource, EngineShaderPrograms.ShadowMap, "vertexShader", "fragmentShader");
		_transparentShader = new GraphicsShader(shaderSource, EngineShaderPrograms.TransparentForward, "vertexShader", "fragmentShader");
		_debugPrimitiveShader = new GraphicsShader(shaderSource, EngineShaderPrograms.DebugPrimitiveForward, "vertexShader", "fragmentShader");
	}

	public int ActiveIndirectCommandSlot
	{
		get => _activeIndirectCommandSlot;
		set
		{
			if (value < 0 || value >= IndirectCommandBufferSlotCount)
			{
				throw new ArgumentOutOfRangeException(nameof(value), value,
					"Indirect command buffer slot is out of range.");
			}

			_activeIndirectCommandSlot = value;
		}
	}

	public int ActiveFrameSlot
	{
		get => _activeFrameSlot;
		set
		{
			if (value < 0 || value >= MaxFramesInFlight)
			{
				throw new ArgumentOutOfRangeException(nameof(value), value, "Frame slot is out of range.");
			}

			_activeFrameSlot = value;
		}
	}

	public IGfxBuffer? InstanceUpdateBuffer => _instanceUpdateBuffers[_activeFrameSlot];

	public IGfxBuffer? MeshUpdateBuffer => _meshUpdateBuffers[_activeFrameSlot];

	public IGfxBuffer? MaterialUpdateBuffer => _materialUpdateBuffers[_activeFrameSlot];

	public IGfxBuffer? TerrainMaterialUpdateBuffer => _terrainMaterialUpdateBuffers[_activeFrameSlot];

	public IGfxBuffer? TerrainLayerUpdateBuffer => _terrainLayerUpdateBuffers[_activeFrameSlot];

	public IGfxBuffer? CameraBuffer => ActiveView.Camera[_activeFrameSlot];

	public IGfxBuffer? ShadowCameraBuffer => ActiveView.ShadowCamera[_activeFrameSlot];

	public IGfxBuffer? TransparentEnvironmentBuffer => ActiveView.TransparentEnvironment[_activeFrameSlot];

	/// <summary>
	/// The transparent shader's environment constants as the reflection prepass sees them. A buffer of its own, since the
	/// transparent pass rewrites its own later in the frame, before the GPU runs either.
	/// </summary>
	public IGfxBuffer? ReflectionPrepassEnvironmentBuffer => ActiveView.ReflectionPrepassEnvironment[_activeFrameSlot];

	public IGfxBuffer? TransparentLightingBuffer => ActiveView.TransparentLighting[_activeFrameSlot];

	public IGfxBuffer? DdgiDebugBuffer => ActiveView.DdgiDebug[_activeFrameSlot];

	public IGfxBuffer? DecalProjectorBuffer => ActiveView.DecalProjector[_activeFrameSlot];
	public IGfxBuffer? FogVolumeBuffer => ActiveView.FogVolume[_activeFrameSlot];
	public IGfxBuffer? FogCellHeaderBuffer => _fogCellHeaderBuffers[_activeFrameSlot];
	public IGfxBuffer? FogVolumeIndexBuffer => _fogVolumeIndexBuffers[_activeFrameSlot];

	public IGfxBuffer? ClusterPointLightBuffer => ActiveView.ClusterPointLight[_activeFrameSlot];

	public IGfxBuffer? ClusterAabbBuffer => _clusterAabbBuffers[_activeFrameSlot];

	public IGfxBuffer? ClusterHeaderBuffer => _clusterHeaderBuffers[_activeFrameSlot];

	public IGfxBuffer? ClusterLightIndexBuffer => _clusterLightIndexBuffers[_activeFrameSlot];

	public IGfxBuffer? ClusterWriteCursorBuffer => _clusterWriteCursorBuffers[_activeFrameSlot];

	public IGfxBuffer? ClusterOverflowBuffer => ActiveView.ClusterOverflow[_activeFrameSlot];

	public IGfxBuffer? DrawCountPerBucketBuffer => _drawCountPerBucketBuffers[_activeFrameSlot];

	public IGfxBuffer? ShadowDrawCountPerBucketBuffer => _shadowDrawCountPerBucketBuffers[_activeFrameSlot];

	public IGfxBuffer? DrawExecutionRangePerBucketBuffer => _drawExecutionRangePerBucketBuffers[_activeFrameSlot];

	public IGfxBuffer? ShadowDrawExecutionRangePerBucketBuffer =>
		_shadowDrawExecutionRangePerBucketBuffers[_activeFrameSlot];

	public ShaderConstantBufferLayout GBufferCameraLayout => _gBufferCameraLayout
	                                                         ?? throw new InvalidOperationException(
		                                                         "GpuDraw camera layout was not initialized.");

	public ClusteredLightingFrameLayout ClusteredLightingLayout => _clusteredLightingLayout;

	/// <summary>
	/// Buffers the CPU fills while one view's passes execute. The whole frame is one command list submitted at
	/// the end, so a buffer shared by two views would hold the second view's data by the time the GPU ran the
	/// first view's passes; each view therefore has its own set, per frame slot. Buffers the GPU writes in a
	/// view's passes and reads later in the same view's passes can stay shared, because the GPU runs the views'
	/// passes in order.
	/// </summary>
	/// <remarks>
	/// Metal draw records bake these buffers' addresses, so a view's buffers go with that view's own indirect
	/// command sets.
	/// </remarks>
	private sealed class ViewFrameBuffers
	{
		public readonly IGfxBuffer?[] Camera = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] ShadowCamera = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] TransparentEnvironment = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] ReflectionPrepassEnvironment = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] TransparentLighting = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] DdgiDebug = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] ClusterPointLight = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] ClusterOverflow = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] DecalProjector = new IGfxBuffer?[MaxFramesInFlight];
		public readonly IGfxBuffer?[] FogVolume = new IGfxBuffer?[MaxFramesInFlight];

		public IEnumerable<IGfxBuffer?[]> All =>
		[
			Camera, ShadowCamera, TransparentEnvironment, ReflectionPrepassEnvironment, TransparentLighting, DdgiDebug,
			ClusterPointLight, ClusterOverflow, DecalProjector, FogVolume
		];
	}

	private readonly List<ViewFrameBuffers?> _viewFrameBuffers = new();
	private int _activeViewIndex;

	private ViewFrameBuffers ActiveView
	{
		get
		{
			while (_viewFrameBuffers.Count <= _activeViewIndex)
			{
				_viewFrameBuffers.Add(null);
			}

			return _viewFrameBuffers[_activeViewIndex] ??= new ViewFrameBuffers();
		}
	}

	/// <summary>
	/// Selects the view whose per-view buffers the accessors return. Set before each view pass executes; the
	/// view's buffers are created on first use through the usual capacity calls.
	/// </summary>
	public int ActiveViewIndex
	{
		get => _activeViewIndex;
		set
		{
			ArgumentOutOfRangeException.ThrowIfNegative(value);
			_activeViewIndex = value;
		}
	}

	/// <summary>
	/// Retires a destroyed view's buffers. Retirement rather than disposal, because frames still in flight may
	/// read them. The primary view's are kept: the renderer always records through it.
	/// </summary>
	public void ReleaseView(IGfxDevice device, int viewIndex)
	{
		ArgumentNullException.ThrowIfNull(device);
		if (viewIndex <= 0 || viewIndex >= _viewFrameBuffers.Count || _viewFrameBuffers[viewIndex] is not { } buffers)
		{
			return;
		}

		foreach (var slots in buffers.All)
		{
			for (var i = 0; i < slots.Length; i++)
			{
				if (slots[i] is IDisposable disposable)
				{
					device.Retire(disposable, slots[i]!.Name ?? "Per-view GPU draw buffer");
				}

				slots[i] = null;
			}
		}

		_viewFrameBuffers[viewIndex] = null;
		if (_activeViewIndex == viewIndex)
		{
			_activeViewIndex = 0;
		}
	}

	internal ulong IndirectBindingVersion => _indirectBindingVersion;

	public void EnsureCreated(IGfxDevice device)
	{
		if (device is null)
		{
			throw new ArgumentNullException(nameof(device));
		}

		if (MaxFramesInFlight != IndirectCommandBufferSlotCount)
		{
			throw new InvalidOperationException(
				$"GpuDraw requires MaxFramesInFlight ({MaxFramesInFlight}) to match IndirectCommandBufferSlotCount ({IndirectCommandBufferSlotCount}).");
		}

		EnsureConstantBufferLayouts(device);

		if (InstanceBuffer is null)
		{
			EnsureTableCapacity(device, InitialInstanceCapacity, InitialMeshCapacity, InitialMaterialCapacity);
		}

		if (TerrainLayerBuffer is null)
		{
			TerrainLayerBuffer = device.CreateBuffer(new BufferDescriptor(
				(ulong)(InitialTerrainLayerCapacity * Marshal.SizeOf<GpuTerrainLayerData>()),
				BufferUsage.Structured,
				BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource,
				name: "TerrainLayerBuffer"));
			TerrainLayerCapacity = InitialTerrainLayerCapacity;
		}

		DiagnosticsCounterBuffer ??= device.CreateBuffer(new BufferDescriptor(
			(ulong)(HardeningCounterCount * sizeof(uint)),
			BufferUsage.Structured,
			BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource));

		FoliageCounterBuffer ??= device.CreateBuffer(new BufferDescriptor(
			(ulong)(FoliageCounterCount * sizeof(uint)),
			BufferUsage.Structured,
			BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource,
			name: "FoliageCounterBuffer"));

		for (var i = 0; i < MaxFramesInFlight; i++)
		{
			ActiveView.Camera[i] = EnsureConstantBufferCapacity(
				device,
				ActiveView.Camera[i],
				_cameraBufferSizeInBytes,
				CachedNames.Indexed("CameraBuffer", i));

			ActiveView.ShadowCamera[i] = EnsureConstantBufferCapacity(
				device,
				ActiveView.ShadowCamera[i],
				_shadowCameraBufferSizeInBytes,
				CachedNames.Indexed("ShadowCameraBuffer", i));

			ActiveView.TransparentEnvironment[i] = EnsureConstantBufferCapacity(
				device,
				ActiveView.TransparentEnvironment[i],
				_transparentEnvironmentBufferSizeInBytes,
				CachedNames.Indexed("TransparentEnvironmentBuffer", i));

			ActiveView.ReflectionPrepassEnvironment[i] = EnsureConstantBufferCapacity(
				device,
				ActiveView.ReflectionPrepassEnvironment[i],
				_transparentEnvironmentBufferSizeInBytes,
				CachedNames.Indexed("ReflectionPrepassEnvironmentBuffer", i));

			ActiveView.TransparentLighting[i] = EnsureConstantBufferCapacity(
				device,
				ActiveView.TransparentLighting[i],
				_transparentLightingBufferSizeInBytes,
				CachedNames.Indexed("TransparentLightingBuffer", i));

			ActiveView.DdgiDebug[i] = EnsureConstantBufferCapacity(
				device,
				ActiveView.DdgiDebug[i],
				_ddgiDebugBufferSizeInBytes,
				CachedNames.Indexed("DdgiDebugBuffer", i));

			_drawCountPerBucketBuffers[i] ??= device.CreateBuffer(new BufferDescriptor(
				(ulong)(GpuDrawExecutionLanes.ExecutionLaneCount * sizeof(uint)),
				BufferUsage.Indirect,
				BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource));

			_shadowDrawCountPerBucketBuffers[i] ??= device.CreateBuffer(new BufferDescriptor(
				(ulong)(MaxShadowViewCount * GpuDrawExecutionLanes.ExecutionLaneCount * sizeof(uint)),
				BufferUsage.Indirect,
				BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource));

			_drawExecutionRangePerBucketBuffers[i] ??= device.CreateBuffer(new BufferDescriptor(
				(ulong)(GpuDrawExecutionLanes.ExecutionLaneCount * 2 * sizeof(uint)),
				BufferUsage.Indirect,
				BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource));

			_shadowDrawExecutionRangePerBucketBuffers[i] ??= device.CreateBuffer(new BufferDescriptor(
				(ulong)(MaxShadowViewCount * GpuDrawExecutionLanes.ExecutionLaneCount * 2 * sizeof(uint)),
				BufferUsage.Indirect,
				BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource));
		}
	}

	/// <summary>
	/// Grows the shared draw tables so each holds at least the given number of slots, doubling from its current
	/// capacity up to its maximum. Replacements start empty and change the binding version, so the next staleness
	/// check re-uploads the whole GPU draw state and re-encodes every draw record.
	/// </summary>
	/// <returns>True when any table was replaced.</returns>
	/// <param name="visibleInstanceSlots">
	/// Entries each view's visible instance list needs: the batches' total capacity. Never less than the instance
	/// capacity.
	/// </param>
	/// <param name="foliageExpansionSlots">
	/// Instance slots the foliage cull may expand visible foliage into this frame. The region never shrinks, and is
	/// clamped so its last slot stays inside the shaders' instance index range.
	/// </param>
	public bool EnsureTableCapacity(
		IGfxDevice device,
		int instanceSlots,
		int meshSlots,
		int materialSlots,
		int visibleInstanceSlots = 0,
		int foliageExpansionSlots = 0)
	{
		ArgumentNullException.ThrowIfNull(device);

		var instanceCapacity = GrowCapacity(
			InstanceCapacity,
			instanceSlots,
			InitialInstanceCapacity,
			MaxInstanceCount);
		var meshCapacity = GrowCapacity(
			MeshCapacity,
			meshSlots,
			InitialMeshCapacity,
			MaxMeshCount);
		var materialCapacity = GrowCapacity(
			MaterialCapacity,
			materialSlots,
			InitialMaterialCapacity,
			MaxMaterialCount);
		var grew = false;

		var foliageExpansionCapacity = FoliageExpansionCapacity;
		if (foliageExpansionSlots > foliageExpansionCapacity)
		{
			foliageExpansionCapacity = (int)Math.Min(
				BitOperations.RoundUpToPowerOf2((uint)Math.Max(foliageExpansionSlots, 4096)),
				(uint)MaxInstanceCount);
		}

		foliageExpansionCapacity = Math.Min(foliageExpansionCapacity, MaxInstanceCount - instanceCapacity);
		if (instanceCapacity != InstanceCapacity || foliageExpansionCapacity != FoliageExpansionCapacity)
		{
			InstanceBuffer = ReplaceTable(
				device,
				InstanceBuffer,
				instanceCapacity + foliageExpansionCapacity,
				Marshal.SizeOf<GpuInstanceData>(),
				BufferUsage.Structured,
				"InstanceBuffer");
			FoliageExpansionCapacity = foliageExpansionCapacity;
			grew = true;
		}

		if (instanceCapacity != InstanceCapacity)
		{
			InstanceCapacity = instanceCapacity;
			DrawCommandBuffer = ReplaceTable(
				device,
				DrawCommandBuffer,
				instanceCapacity,
				Marshal.SizeOf<GpuDrawCommand>(),
				BufferUsage.Structured,
				"DrawCommandBuffer");
			DrawArgsBuffer = ReplaceTable(
				device,
				DrawArgsBuffer,
				instanceCapacity,
				Marshal.SizeOf<GpuDrawArgs>(),
				BufferUsage.Indirect,
				"DrawArgsBuffer");
			ShadowDrawArgsBuffer = ReplaceTable(
				device,
				ShadowDrawArgsBuffer,
				MaxShadowViewCount * instanceCapacity,
				Marshal.SizeOf<GpuDrawArgs>(),
				BufferUsage.Indirect,
				"ShadowDrawArgsBuffer");
			for (var i = 0; i < MaxFramesInFlight; i++)
			{
				_batchBuffers[i] = ReplaceTable(
					device,
					_batchBuffers[i],
					instanceCapacity,
					Marshal.SizeOf<GpuDrawBatchData>(),
					BufferUsage.Structured,
					CachedNames.Indexed("BatchBuffer", i));
				// Batch entries first, then the LodGroup threshold sets GpuDrawPass places after them.
				_batchLodBuffers[i] = ReplaceTable(
					device,
					_batchLodBuffers[i],
					instanceCapacity + GpuDrawLodParams.MaxThresholdSetCount,
					System.Runtime.CompilerServices.Unsafe.SizeOf<GpuDrawBatchLodData>(),
					BufferUsage.Structured,
					CachedNames.Indexed("BatchLodBuffer", i));
				_instanceGenerationBuffers[i] = ReplaceTable(
					device,
					_instanceGenerationBuffers[i],
					instanceCapacity,
					sizeof(uint),
					BufferUsage.Structured,
					CachedNames.Indexed("InstanceGenerationBuffer", i));
			}

			grew = true;
		}

		var visibleInstanceCapacity = GrowCapacity(
			VisibleInstanceCapacity,
			Math.Max(visibleInstanceSlots, InstanceCapacity),
			InitialInstanceCapacity,
			MaxInstanceCount * GpuDrawBatchLodData.MaxLevelCount);
		if (visibleInstanceCapacity != VisibleInstanceCapacity)
		{
			VisibleInstanceCapacity = visibleInstanceCapacity;
			VisibleInstanceBuffer = ReplaceTable(
				device,
				VisibleInstanceBuffer,
				visibleInstanceCapacity,
				sizeof(uint),
				BufferUsage.Structured,
				"VisibleInstanceBuffer");
			ShadowVisibleInstanceBuffer = ReplaceTable(
				device,
				ShadowVisibleInstanceBuffer,
				MaxShadowViewCount * visibleInstanceCapacity,
				sizeof(uint),
				BufferUsage.Structured,
				"ShadowVisibleInstanceBuffer");
			grew = true;
		}

		if (meshCapacity != MeshCapacity)
		{
			MeshCapacity = meshCapacity;
			MeshBuffer = ReplaceTable(
				device,
				MeshBuffer,
				meshCapacity,
				Marshal.SizeOf<GpuMeshData>(),
				BufferUsage.Structured,
				"MeshBuffer");
			for (var i = 0; i < MaxFramesInFlight; i++)
			{
				_meshGenerationBuffers[i] = ReplaceTable(
					device,
					_meshGenerationBuffers[i],
					meshCapacity,
					sizeof(uint),
					BufferUsage.Structured,
					CachedNames.Indexed("MeshGenerationBuffer", i));
			}

			grew = true;
		}

		if (materialCapacity != MaterialCapacity)
		{
			MaterialCapacity = materialCapacity;
			MaterialBuffer = ReplaceTable(
				device,
				MaterialBuffer,
				materialCapacity,
				Marshal.SizeOf<GpuMaterialData>(),
				BufferUsage.Structured,
				"MaterialBuffer");
			TerrainMaterialBuffer = ReplaceTable(
				device,
				TerrainMaterialBuffer,
				materialCapacity,
				Marshal.SizeOf<GpuTerrainMaterialData>(),
				BufferUsage.Structured,
				"TerrainMaterialBuffer");
			for (var i = 0; i < MaxFramesInFlight; i++)
			{
				_materialGenerationBuffers[i] = ReplaceTable(
					device,
					_materialGenerationBuffers[i],
					materialCapacity,
					sizeof(uint),
					BufferUsage.Structured,
					CachedNames.Indexed("MaterialGenerationBuffer", i));
			}

			grew = true;
		}

		if (grew)
		{
			TableGeneration++;
			CommitBindingInvalidation("Shared draw table growth");
		}

		return grew;
	}

	/// <summary>The capacity that holds <paramref name="required"/> slots, doubling from the current one.</summary>
	internal static int GrowCapacity(int current, int required, int initial, int maximum)
	{
		var capacity = Math.Max(current, initial);
		while (capacity < required && capacity < maximum)
		{
			capacity = (int)Math.Min((long)capacity * 2, maximum);
		}

		return Math.Min(capacity, maximum);
	}

	/// <summary>
	/// Creates a table of <paramref name="elementCount"/> elements, retiring the one it replaces. The replacement
	/// starts empty; the caller re-uploads its contents.
	/// </summary>
	private IGfxBuffer ReplaceTable(
		IGfxDevice device,
		IGfxBuffer? existing,
		int elementCount,
		int elementSizeInBytes,
		BufferUsage usage,
		string debugName)
	{
		var sizeInBytes = checked((ulong)elementCount * (ulong)elementSizeInBytes);
		if (existing is not null)
		{
			// Frames still in flight hold this table's GPU address, bound directly and on Metal baked into draw
			// records, so it is retired rather than destroyed.
			if (existing is IDisposable disposable)
			{
				device.Retire(disposable, debugName);
			}

			_pendingBindingInvalidation = true;
			if (GraphicsConfig.LogGpuDrawEvents)
			{
				Console.WriteLine(
					$"[gpu draw] '{debugName}' grew {existing.Descriptor.SizeInBytes} -> {sizeInBytes} bytes.");
			}
		}

		return device.CreateBuffer(new BufferDescriptor(
			sizeInBytes,
			usage,
			BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource,
			name: debugName));
	}

	/// <summary>
	/// Sizes the active frame slot's upload buffers for this frame's queued updates. Most frames queue none, so
	/// the buffers grow to the largest batch a slot has seen (typically a scene load) rather than being sized
	/// for every draw, material and terrain layer changing at once.
	/// </summary>
	public void EnsureUpdateBufferCapacity(
		IGfxDevice device,
		int instanceUpdateCount,
		int meshUpdateCount,
		int materialUpdateCount,
		int terrainMaterialUpdateCount,
		int terrainLayerUpdateCount)
	{
		ArgumentNullException.ThrowIfNull(device);

		var slot = _activeFrameSlot;
		_instanceUpdateBuffers[slot] = EnsureUploadBufferCapacity(
			device,
			_instanceUpdateBuffers[slot],
			instanceUpdateCount,
			Marshal.SizeOf<GpuDrawInstanceUpdateData>(),
			CachedNames.Indexed("InstanceUpdateBuffer", slot));
		_meshUpdateBuffers[slot] = EnsureUploadBufferCapacity(
			device,
			_meshUpdateBuffers[slot],
			meshUpdateCount,
			Marshal.SizeOf<GpuDrawMeshUpdateData>(),
			CachedNames.Indexed("MeshUpdateBuffer", slot));
		_materialUpdateBuffers[slot] = EnsureUploadBufferCapacity(
			device,
			_materialUpdateBuffers[slot],
			materialUpdateCount,
			Marshal.SizeOf<GpuDrawMaterialUpdateData>(),
			CachedNames.Indexed("MaterialUpdateBuffer", slot));
		_terrainMaterialUpdateBuffers[slot] = EnsureUploadBufferCapacity(
			device,
			_terrainMaterialUpdateBuffers[slot],
			terrainMaterialUpdateCount,
			Marshal.SizeOf<GpuTerrainMaterialUpdateData>(),
			CachedNames.Indexed("TerrainMaterialUpdateBuffer", slot));
		_terrainLayerUpdateBuffers[slot] = EnsureUploadBufferCapacity(
			device,
			_terrainLayerUpdateBuffers[slot],
			terrainLayerUpdateCount,
			Marshal.SizeOf<GpuTerrainLayerUpdateData>(),
			CachedNames.Indexed("TerrainLayerUpdateBuffer", slot));
	}

	/// <summary>
	/// Grows the terrain layer table so it holds at least <paramref name="requiredLayerCount"/> layers. The new
	/// table starts empty: the caller has to upload every allocated layer again, including the fallback in slot 0.
	/// </summary>
	/// <returns>
	/// True when the table was replaced, false when it was already large enough or would exceed
	/// <see cref="MaxTerrainLayerCount"/>.
	/// </returns>
	public bool TryGrowTerrainLayerTable(IGfxDevice device, int requiredLayerCount)
	{
		ArgumentNullException.ThrowIfNull(device);

		if (requiredLayerCount <= TerrainLayerCapacity || requiredLayerCount > MaxTerrainLayerCount)
		{
			return false;
		}

		var capacity = Math.Max(TerrainLayerCapacity, InitialTerrainLayerCapacity);
		while (capacity < requiredLayerCount)
		{
			capacity = Math.Min(capacity * 2, MaxTerrainLayerCount);
		}

		TerrainLayerBuffer = EnsureStructuredBufferCapacity(
			device,
			TerrainLayerBuffer,
			capacity,
			Marshal.SizeOf<GpuTerrainLayerData>(),
			"TerrainLayerBuffer");
		TerrainLayerCapacity = capacity;
		CommitBindingInvalidation("Terrain layer table growth");

		return true;
	}

	public void EnsureClusteredLightingCapacity(IGfxDevice device, Int2 sceneFramebufferSize)
	{
		ArgumentNullException.ThrowIfNull(device);

		var requiredGrid = ClusteredLightingShared.ComputeGrid(sceneFramebufferSize);
		var requiredClusterCount = ClusteredLightingShared.ComputeClusterCount(sceneFramebufferSize);
		var requiredLightIndexCapacity = ClusteredLightingShared.ComputeIndexCapacity(sceneFramebufferSize);
		_clusteredLightingLayout =
			new ClusteredLightingFrameLayout(requiredGrid, requiredClusterCount, requiredLightIndexCapacity);

		for (var i = 0; i < MaxFramesInFlight; i++)
		{
			ActiveView.ClusterPointLight[i] = EnsureStructuredBufferCapacity(
				device,
				ActiveView.ClusterPointLight[i],
				ClusteredLightingShared.MaxPointLights,
				Marshal.SizeOf<PointLightGpuData>(),
				CachedNames.Indexed("ClusterPointLightBuffer", i));
			_clusterAabbBuffers[i] = EnsureStructuredBufferCapacity(
				device,
				_clusterAabbBuffers[i],
				requiredClusterCount,
				Marshal.SizeOf<ClusterAabbGpuData>(),
				CachedNames.Indexed("ClusterAabbBuffer", i));
			_clusterHeaderBuffers[i] = EnsureStructuredBufferCapacity(
				device,
				_clusterHeaderBuffers[i],
				requiredClusterCount,
				Marshal.SizeOf<ClusterHeaderGpuData>(),
				CachedNames.Indexed("ClusterHeaderBuffer", i));
			_clusterLightIndexBuffers[i] = EnsureStructuredBufferCapacity(
				device,
				_clusterLightIndexBuffers[i],
				requiredLightIndexCapacity,
				sizeof(uint),
				CachedNames.Indexed("ClusterLightIndexBuffer", i));
			_clusterWriteCursorBuffers[i] = EnsureStructuredBufferCapacity(
				device,
				_clusterWriteCursorBuffers[i],
				requiredClusterCount,
				sizeof(uint),
				CachedNames.Indexed("ClusterWriteCursorBuffer", i));
			ActiveView.ClusterOverflow[i] = EnsureStructuredBufferCapacity(
				device,
				ActiveView.ClusterOverflow[i],
				2,
				sizeof(uint),
				CachedNames.Indexed("ClusterOverflowBuffer", i));
		}

		CommitBindingInvalidation("Clustered lighting capacity growth");
	}

	public void EnsureDecalCapacity(IGfxDevice device, int maxProjectorCount)
	{
		ArgumentNullException.ThrowIfNull(device);

		var clampedCount = Math.Max(1, maxProjectorCount);
		_decalProjectorCapacity = Math.Max(_decalProjectorCapacity, clampedCount);
		for (var i = 0; i < MaxFramesInFlight; i++)
		{
			ActiveView.DecalProjector[i] = EnsureStructuredBufferCapacity(
				device,
				ActiveView.DecalProjector[i],
				_decalProjectorCapacity,
				Marshal.SizeOf<GpuDecalProjectorData>(),
				CachedNames.Indexed("DecalProjectorBuffer", i));
		}

		CommitBindingInvalidation("Decal capacity growth");
	}

	public void EnsureFogVolumeCapacity(IGfxDevice device, int volumeCount, int cellCount, int indexCount)
	{
		ArgumentNullException.ThrowIfNull(device);

		// The binned counts change as the camera moves. Grown to the exact count, the buffers were replaced almost
		// every frame a little more fog came into view, and each replacement makes every draw record re-encode.
		volumeCount = RoundUpFogCapacity(volumeCount);
		cellCount = RoundUpFogCapacity(cellCount);
		indexCount = RoundUpFogCapacity(indexCount);
		for (var i = 0; i < MaxFramesInFlight; i++)
		{
			ActiveView.FogVolume[i] = EnsureStructuredBufferCapacity(
				device, ActiveView.FogVolume[i], volumeCount, Marshal.SizeOf<GpuFogVolumeData>(), CachedNames.Indexed("FogVolumeBuffer", i));
			_fogCellHeaderBuffers[i] = EnsureStructuredBufferCapacity(
				device, _fogCellHeaderBuffers[i], cellCount, Marshal.SizeOf<GpuFogCellHeader>(), CachedNames.Indexed("FogCellHeaderBuffer", i));
			_fogVolumeIndexBuffers[i] = EnsureStructuredBufferCapacity(
				device, _fogVolumeIndexBuffers[i], indexCount, sizeof(uint), CachedNames.Indexed("FogVolumeIndexBuffer", i));
		}
		CommitBindingInvalidation("Fog volume capacity growth");
	}

	private static int RoundUpFogCapacity(int count) =>
		(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(count, 64));

	public IGfxBuffer? GetBatchBufferSlot(int frameSlot)
	{
		ValidateFrameSlot(frameSlot);
		return _batchBuffers[frameSlot];
	}

	public IGfxBuffer? GetBatchLodBufferSlot(int frameSlot)
	{
		ValidateFrameSlot(frameSlot);
		return _batchLodBuffers[frameSlot];
	}

	public IGfxBuffer? GetInstanceGenerationBufferSlot(int frameSlot)
	{
		ValidateFrameSlot(frameSlot);
		return _instanceGenerationBuffers[frameSlot];
	}

	public IGfxBuffer? GetMeshGenerationBufferSlot(int frameSlot)
	{
		ValidateFrameSlot(frameSlot);
		return _meshGenerationBuffers[frameSlot];
	}

	public IGfxBuffer? GetMaterialGenerationBufferSlot(int frameSlot)
	{
		ValidateFrameSlot(frameSlot);
		return _materialGenerationBuffers[frameSlot];
	}

	/// <summary>Where a shadow cascade's draw args start, one <see cref="InstanceCapacity"/> slice per cascade.</summary>
	public int GetShadowDrawArgsElementOffset(int cascadeIndex)
	{
		ValidateShadowCascadeIndex(cascadeIndex);
		return cascadeIndex * InstanceCapacity;
	}

	public ulong GetShadowDrawArgsOffsetBytes(int cascadeIndex) =>
		(ulong)GetShadowDrawArgsElementOffset(cascadeIndex) * (ulong)Marshal.SizeOf<GpuDrawArgs>();

	public static int GetShadowLaneElementOffset(int cascadeIndex, int executionLaneIndex)
	{
		ValidateShadowCascadeIndex(cascadeIndex);
		if (executionLaneIndex < 0 || executionLaneIndex >= GpuDrawExecutionLanes.ExecutionLaneCount)
		{
			throw new ArgumentOutOfRangeException(
				nameof(executionLaneIndex),
				executionLaneIndex,
				"Execution lane index is out of range.");
		}

		return (cascadeIndex * GpuDrawExecutionLanes.ExecutionLaneCount) + executionLaneIndex;
	}

	public static ulong GetShadowExecutionRangeOffsetBytes(int cascadeIndex, int executionLaneIndex) =>
		(ulong)(GetShadowLaneElementOffset(cascadeIndex, executionLaneIndex) * 2 * sizeof(uint));

	public void Dispose()
	{
		(InstanceBuffer as IDisposable)?.Dispose();
		(MaterialBuffer as IDisposable)?.Dispose();
		(TerrainMaterialBuffer as IDisposable)?.Dispose();
		(TerrainLayerBuffer as IDisposable)?.Dispose();
		(MeshBuffer as IDisposable)?.Dispose();
		(DrawCommandBuffer as IDisposable)?.Dispose();
		(DrawArgsBuffer as IDisposable)?.Dispose();
		(ShadowDrawArgsBuffer as IDisposable)?.Dispose();
		(VisibleInstanceBuffer as IDisposable)?.Dispose();
		(ShadowVisibleInstanceBuffer as IDisposable)?.Dispose();
		(DiagnosticsCounterBuffer as IDisposable)?.Dispose();
		(FoliageCounterBuffer as IDisposable)?.Dispose();
		foreach (var viewBuffers in _viewFrameBuffers)
		{
			if (viewBuffers is null)
			{
				continue;
			}

			foreach (var slots in viewBuffers.All)
			{
				for (var i = 0; i < slots.Length; i++)
				{
					(slots[i] as IDisposable)?.Dispose();
					slots[i] = null;
				}
			}
		}

		_viewFrameBuffers.Clear();
		for (var i = 0; i < MaxFramesInFlight; i++)
		{
			(_instanceUpdateBuffers[i] as IDisposable)?.Dispose();
			(_meshUpdateBuffers[i] as IDisposable)?.Dispose();
			(_materialUpdateBuffers[i] as IDisposable)?.Dispose();
			(_terrainMaterialUpdateBuffers[i] as IDisposable)?.Dispose();
			(_terrainLayerUpdateBuffers[i] as IDisposable)?.Dispose();
			(_fogCellHeaderBuffers[i] as IDisposable)?.Dispose();
			(_fogVolumeIndexBuffers[i] as IDisposable)?.Dispose();
			(_clusterAabbBuffers[i] as IDisposable)?.Dispose();
			(_clusterHeaderBuffers[i] as IDisposable)?.Dispose();
			(_clusterLightIndexBuffers[i] as IDisposable)?.Dispose();
			(_clusterWriteCursorBuffers[i] as IDisposable)?.Dispose();
			(_drawCountPerBucketBuffers[i] as IDisposable)?.Dispose();
			(_shadowDrawCountPerBucketBuffers[i] as IDisposable)?.Dispose();
			(_drawExecutionRangePerBucketBuffers[i] as IDisposable)?.Dispose();
			(_shadowDrawExecutionRangePerBucketBuffers[i] as IDisposable)?.Dispose();
			(_batchBuffers[i] as IDisposable)?.Dispose();
			(_batchLodBuffers[i] as IDisposable)?.Dispose();
			(_instanceGenerationBuffers[i] as IDisposable)?.Dispose();
			(_materialGenerationBuffers[i] as IDisposable)?.Dispose();
			(_meshGenerationBuffers[i] as IDisposable)?.Dispose();
			_instanceUpdateBuffers[i] = null;
			_meshUpdateBuffers[i] = null;
			_materialUpdateBuffers[i] = null;
			_terrainMaterialUpdateBuffers[i] = null;
			_terrainLayerUpdateBuffers[i] = null;
			_fogCellHeaderBuffers[i] = null;
			_fogVolumeIndexBuffers[i] = null;
			_clusterAabbBuffers[i] = null;
			_clusterHeaderBuffers[i] = null;
			_clusterLightIndexBuffers[i] = null;
			_clusterWriteCursorBuffers[i] = null;
			_drawCountPerBucketBuffers[i] = null;
			_shadowDrawCountPerBucketBuffers[i] = null;
			_drawExecutionRangePerBucketBuffers[i] = null;
			_shadowDrawExecutionRangePerBucketBuffers[i] = null;
			_batchBuffers[i] = null;
			_batchLodBuffers[i] = null;
			_instanceGenerationBuffers[i] = null;
			_materialGenerationBuffers[i] = null;
			_meshGenerationBuffers[i] = null;
		}

		TerrainMaterialBuffer = null;
		TerrainLayerBuffer = null;
		TerrainLayerCapacity = 0;
		ShadowDrawArgsBuffer = null;
		VisibleInstanceBuffer = null;
		ShadowVisibleInstanceBuffer = null;
	}

	private static void ValidateFrameSlot(int frameSlot)
	{
		if (frameSlot < 0 || frameSlot >= MaxFramesInFlight)
		{
			throw new ArgumentOutOfRangeException(nameof(frameSlot), frameSlot, "Frame slot is out of range.");
		}
	}

	private static void ValidateShadowCascadeIndex(int cascadeIndex)
	{
		if (cascadeIndex < 0 || cascadeIndex >= MaxShadowViewCount)
		{
			throw new ArgumentOutOfRangeException(
				nameof(cascadeIndex),
				cascadeIndex,
				"Shadow cascade index is out of range.");
		}
	}

	/// <summary>
	/// Reads the shared constant buffers' layouts from the current shaders. It runs every frame, so a shader reload
	/// that changes a layout resizes the buffers on the next frame.
	/// </summary>
	private void EnsureConstantBufferLayouts(IGfxDevice device)
	{
		_gBufferShader.EnsureCurrent(device);
		_shadowShader.EnsureCurrent(device);
		_transparentShader.EnsureCurrent(device);
		_debugPrimitiveShader.EnsureCurrent(device);

		_gBufferCameraLayout = _gBufferShader.ReflectionLayout.GetConstantBuffer("CameraParams");
		_cameraBufferSizeInBytes = _gBufferCameraLayout.SizeInBytes;
		_shadowCameraBufferSizeInBytes = _shadowShader.ReflectionLayout.GetConstantBuffer("CameraParams").SizeInBytes;
		_transparentEnvironmentBufferSizeInBytes = _transparentShader.ReflectionLayout
			.GetConstantBuffer("TransparentEnvironmentParams").SizeInBytes;
		_transparentLightingBufferSizeInBytes =
			_transparentShader.ReflectionLayout.GetConstantBuffer("LightingParams").SizeInBytes;
		_ddgiDebugBufferSizeInBytes =
			_debugPrimitiveShader.ReflectionLayout.GetConstantBuffer("DdgiDebugParams").SizeInBytes;
	}

	private static IGfxBuffer EnsureConstantBufferCapacity(
		IGfxDevice device,
		IGfxBuffer? existingBuffer,
		int minimumSizeInBytes,
		string debugName)
	{
		if (minimumSizeInBytes <= 0)
		{
			throw new InvalidOperationException($"Reflected constant-buffer size for '{debugName}' must be positive.");
		}

		if (existingBuffer is null)
		{
			return device.CreateBuffer(new BufferDescriptor(
				(ulong)minimumSizeInBytes,
				BufferUsage.Constant,
				BufferFlags.AllowShaderResource,
				debugName));
		}

		var existingSize = checked((int)existingBuffer.Descriptor.SizeInBytes);
		if (existingSize < minimumSizeInBytes)
		{
			throw new InvalidOperationException(
				$"Existing constant buffer '{debugName}' is too small ({existingSize} bytes). " +
				$"Reflected shader layout requires at least {minimumSizeInBytes} bytes.");
		}

		return existingBuffer;
	}

	/// <summary>
	/// Grows a per-frame-slot upload buffer. Unlike <see cref="EnsureStructuredBufferCapacity"/> this does not
	/// invalidate indirect bindings: upload buffers are only bound directly by the update dispatches that read
	/// them, never baked into indirect command records.
	/// </summary>
	private static IGfxBuffer EnsureUploadBufferCapacity(
		IGfxDevice device,
		IGfxBuffer? existingBuffer,
		int elementCount,
		int elementSizeInBytes,
		string debugName)
	{
		var requiredBytes = checked((ulong)Math.Max(elementCount, 1) * (ulong)elementSizeInBytes);
		if (existingBuffer is not null && existingBuffer.Descriptor.SizeInBytes >= requiredBytes)
		{
			return existingBuffer;
		}

		var capacity = (ulong)MinimumUploadBufferElementCount;
		while (capacity < (ulong)elementCount)
		{
			capacity *= 2;
		}

		// The frame that last used this slot may still be on the GPU.
		if (existingBuffer is IDisposable disposableBuffer)
		{
			device.Retire(disposableBuffer, debugName);
		}

		return device.CreateBuffer(new BufferDescriptor(
			capacity * (ulong)elementSizeInBytes,
			BufferUsage.Structured,
			BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource,
			debugName));
	}

	private IGfxBuffer EnsureStructuredBufferCapacity(
		IGfxDevice device,
		IGfxBuffer? existingBuffer,
		int elementCount,
		int elementSizeInBytes,
		string debugName)
	{
		var sizeInBytes = checked((ulong)Math.Max(elementCount, 1) * (ulong)Math.Max(elementSizeInBytes, 1));
		if (existingBuffer is not null && existingBuffer.Descriptor.SizeInBytes >= sizeInBytes)
		{
			return existingBuffer;
		}

		if (existingBuffer is not null)
		{
			// Frames still in flight, and the frame currently being recorded, hold this buffer's GPU
			// virtual address - bound directly, and on Metal baked into draw records. Destroying
			// it here is a use-after-free that surfaces as a device hang at ExecuteIndirect.
			if (existingBuffer is IDisposable disposableBuffer)
			{
				device.Retire(disposableBuffer, debugName);
			}

			// Only a replacement invalidates bindings. A first allocation replaces nothing, so no record
			// can be holding a stale address and there is nothing to re-encode; bumping the version for it
			// would force a full GPU state refresh that buys nothing. Deferred so that one capacity pass
			// over every buffer and frame slot counts as a single change rather than one per buffer.
			_pendingBindingInvalidation = true;
			if (GraphicsConfig.LogGpuDrawEvents)
			{
				Console.WriteLine(
					$"[gpu draw] '{debugName}' grew {existingBuffer.Descriptor.SizeInBytes} -> {sizeInBytes} bytes.");
			}
		}

		return device.CreateBuffer(new BufferDescriptor(
			sizeInBytes,
			BufferUsage.Structured,
			BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource,
			debugName));
	}
}
