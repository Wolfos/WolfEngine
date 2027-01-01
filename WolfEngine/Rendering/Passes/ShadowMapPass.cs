using System.Numerics;
using WolfEngine.Profiling;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

internal sealed class ShadowMapPass
{
	public const int MaxCascadeCount = 3;
	public const int DefaultCascadeResolution = 2048;
	public const float DefaultMaxShadowDistance = 150.0f;
	public const float DefaultDepthBias = 0.05f;
	public const float DefaultCascadeBlendDistance = 2.0f;

	private const float DepthBiasTexelScale = 1.0f;
	private const float NormalOffsetTexelScale = 1.5f;
	private const float DefaultStrength = 1.0f;
	private const float CasterPaddingNear = 96.0f;
	private const float CasterPaddingFar = 24.0f;

	private static readonly List<float> CascadeSplitDistances =
	[
		6.0f,
		30.0f,
		DefaultMaxShadowDistance
	];

	private readonly ShaderSource _shaderSource;
	// One per cascade and lane, built on demand. Its generation is the lanes' binding generation, so records encoded
	// against replaced pipelines re-encode.
	private readonly ShaderVariantSet<(int CascadeIndex, GpuDrawExecutionKey ExecutionKey), ShadowLane> _lanes;
	// The shadow shader the camera constant buffer is reflected from.
	private readonly GraphicsShader _cameraShader;
	// One set per cascade, per view; see PerViewIndirectCommandSets.
	private readonly GpuDrawResources _gpuDrawResources;
	private readonly Dictionary<string, IGfxBuffer?> _passResources = new(StringComparer.Ordinal);
	private readonly GraphicsPassBindingSetCache _passBindingSets = new();
	private readonly ScratchList<ShadowMapExecutionBucket> _buckets = new();
	private readonly Dictionary<(int Cascade, int ExecutionIndex), string> _bucketProfileNames = new();
	private readonly PerViewIndirectCommandSets _indirectCommandSets;
	private ShadowFrameData _currentFrameData = CreateDisabledFrameData();

	// Set per cascade by the cull pass, which is where compaction runs, and read back when that
	// cascade's draw config is built.
	private readonly bool[] _compactedExecutionByCascade = new bool[MaxCascadeCount];

	public ShadowMapPass(ShaderSource shaderSource, IndirectDrawRecords records, GpuDrawResources gpuDrawResources)
	{
		_shaderSource = shaderSource ?? throw new ArgumentNullException(nameof(shaderSource));
		_lanes = new ShaderVariantSet<(int CascadeIndex, GpuDrawExecutionKey ExecutionKey), ShadowLane>(shaderSource, BuildLane);
		_cameraShader = new GraphicsShader(shaderSource, EngineShaderPrograms.ShadowMap, "vertexShader", "fragmentShader");
		_gpuDrawResources = gpuDrawResources ?? throw new ArgumentNullException(nameof(gpuDrawResources));
		var cascadeLanes = new ILaneBindingProvider[MaxCascadeCount];
		for (var cascadeIndex = 0; cascadeIndex < cascadeLanes.Length; cascadeIndex++)
		{
			cascadeLanes[cascadeIndex] = new CascadeLaneBindings(this, cascadeIndex);
		}

		_indirectCommandSets = new PerViewIndirectCommandSets(records, DrawPassParticipation.ShadowCaster, cascadeLanes);
	}

	public void PrepareFrame(SceneDrawData sceneData, in ShadowMapConfig config)
	{
		ArgumentNullException.ThrowIfNull(sceneData);

		var resolvedConfig = ResolvedShadowMapConfig.From(config);
		if (config.Enabled == false)
		{
			_currentFrameData = CreateDisabledFrameData(resolvedConfig);
			return;
		}

		if (TryBuildShadowCascades(
				sceneData,
				resolvedConfig,
				out var matrices,
				out var splits,
				out var shadowedLightIndex,
				out var shadowStrength,
				out var angularDiameter))
		{
			_currentFrameData = new ShadowFrameData(
				enabled: true,
				cascadeCount: resolvedConfig.CascadeCount,
				cascadeViewProjection0: matrices[0],
				cascadeViewProjection1: matrices[1],
				cascadeViewProjection2: matrices[2],
				cascadeSplit0: splits[0],
				cascadeSplit1: splits[1],
				cascadeSplit2: splits[2],
				cascadeBlendDistance: resolvedConfig.CascadeBlendDistance,
				maxDistance: resolvedConfig.MaxDistance,
				shadowedDirectionalLightIndex: shadowedLightIndex,
				depthBiases: ComputeCascadeDepthBiases(splits, resolvedConfig),
				normalOffsets: ComputeCascadeNormalOffsets(splits, resolvedConfig),
				strength: shadowStrength,
				mapResolution: resolvedConfig.CascadeResolution,
				pcssParameters: ComputePcssParameters(config.Filter, angularDiameter, splits, resolvedConfig));
			return;
		}

		_currentFrameData = CreateDisabledFrameData(resolvedConfig);
	}

	public ShadowFrameData GetCurrentFrameData() => _currentFrameData;

	internal int BuildCasterCullingPlanes(SceneDrawData sceneData, int cascadeIndex, bool tightCulling,
		Span<Vector4> destination)
	{
		ValidateCascadeIndex(cascadeIndex);
		var matrix = _currentFrameData.GetCascadeViewProjection(cascadeIndex);
		if (tightCulling == false ||
			TryGetShadowedDirectionalLight(sceneData, out var lightDirection, out _, out _, out _) == false)
		{
			FrustumCulling.ExtractPlanes(matrix, destination);
			return 6;
		}

		var receiverDepth = _currentFrameData.GetCascadeSplit(cascadeIndex);

		// Keep the PCF margin. PCSS also needs the disk radius plus bilinear and normal offset coverage.
		var paddingTexels = 4.0f + _currentFrameData.PcssParameters.W;
		var filterPadding = paddingTexels * (receiverDepth * 2 / _currentFrameData.MapResolution);

		return FrustumCulling.BuildShadowCasterPlanes(
			sceneData,
			matrix,
			lightDirection,
			receiverDepth,
			filterPadding,
			destination);
	}

	/// <summary>
	/// The shadow data lighting reads this frame: the cascades the shadow cull prepared, or neutral data when
	/// shadow maps are off.
	/// </summary>
	internal ShadowFrameData GetFrameData(in ShadowMapConfig config)
	{
		return config.Enabled
			? GetCurrentFrameData()
			: GetDisabledFrameData(config);
	}

	internal static ShadowFrameData GetDisabledFrameData(in ShadowMapConfig config) =>
		CreateDisabledFrameData(ResolvedShadowMapConfig.From(config));

	public void SetCompactedExecution(int cascadeIndex, bool enabled)
	{
		ValidateCascadeIndex(cascadeIndex);
		_compactedExecutionByCascade[cascadeIndex] = enabled;
	}

	public DrawRecordSet GetIndirectCommandSet(int cascadeIndex, int viewIndex)
	{
		ValidateCascadeIndex(cascadeIndex);
		return _indirectCommandSets.Get(viewIndex, cascadeIndex);
	}

	/// <summary>Releases and retires a destroyed view's cascade command sets.</summary>
	internal void ReleaseViewCommandSets(int viewIndex, IGfxDevice device) =>
		_indirectCommandSets.ReleaseView(viewIndex, device);

	public void EnsureIndirectResources(IGfxDevice device, int cascadeIndex, int viewIndex)
	{
		ArgumentNullException.ThrowIfNull(device);
		ValidateCascadeIndex(cascadeIndex);
		var laneDefinitions = GpuDrawExecutionLanes.GetDefinitionsForPass(DrawPassParticipation.ShadowCaster);
		for (var i = 0; i < laneDefinitions.Length; i++)
		{
			_lanes.Get((cascadeIndex, laneDefinitions[i].Key), device);
		}

		_indirectCommandSets.Get(viewIndex, cascadeIndex).EnsureCreated(device);
	}

	public bool HasIndirectLane(int cascadeIndex, GpuDrawExecutionLaneDefinition lane)
	{
		ValidateCascadeIndex(cascadeIndex);
		return _lanes.TryGet((cascadeIndex, lane.Key), out _);
	}

	private IGfxPipeline? GetPipeline(int cascadeIndex, GpuDrawExecutionLaneDefinition lane)
	{
		ValidateCascadeIndex(cascadeIndex);
		return _lanes.TryGet((cascadeIndex, lane.Key), out var variant)
			? variant.Pipeline
			: null;
	}

	private SharedDrawGraphicsBufferBindings? GetBufferBindings(int cascadeIndex, GpuDrawExecutionLaneDefinition lane)
	{
		ValidateCascadeIndex(cascadeIndex);
		return _lanes.TryGet((cascadeIndex, lane.Key), out var variant)
			? variant.BufferBindings
			: null;
	}

	private GraphicsPassBindingSet? GetPassBindingSet(int cascadeIndex, GpuDrawExecutionLaneDefinition lane)
	{
		ValidateCascadeIndex(cascadeIndex);
		if (_lanes.TryGet((cascadeIndex, lane.Key), out var variant) == false)
			return null;

		// Refilled in place each time: the cache compares buffers, so replaced ones still rebuild the set.
		var resources = _passResources;
		resources["CameraParams"] = _gpuDrawResources.ShadowCameraBuffer;
		resources["g_TerrainMaterialTable"] = _gpuDrawResources.TerrainMaterialBuffer;
		resources["g_TerrainLayerTable"] = _gpuDrawResources.TerrainLayerBuffer;
		return _passBindingSets.Get(variant.Reflection, resources, SharedDrawPerDrawBindings.ResourceNames);
	}

	public ShadowMapPassConfig BuildConfig(
		RenderGraphContext context,
		IGfxTexture depthTarget,
		IGfxDevice device,
		GpuDrawResources gpuDrawResources,
		int cascadeIndex)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(depthTarget);
		ArgumentNullException.ThrowIfNull(device);
		ArgumentNullException.ThrowIfNull(gpuDrawResources);
		_cameraShader.EnsureCurrent(device);

		ValidateCascadeIndex(cascadeIndex);

		var laneDefinitions = GpuDrawExecutionLanes.GetDefinitionsForPass(DrawPassParticipation.ShadowCaster);
		var buckets = _buckets;
		buckets.Clear();
		var activeIndirectSlot = gpuDrawResources.ActiveIndirectCommandSlot;
		var commandSet = _indirectCommandSets.Get(gpuDrawResources.ActiveViewIndex, cascadeIndex);
		commandSet.EnsureCreated(device);
		for (var i = 0; i < laneDefinitions.Length; i++)
		{
			var laneDefinition = laneDefinitions[i];
			var lane = _lanes.Get((cascadeIndex, laneDefinition.Key), device);
			buckets.Add(new ShadowMapExecutionBucket(
				laneDefinition.DrawKind,
				laneDefinition.BucketId,
				laneDefinition.ExecutionIndex,
				laneDefinition.DebugName,
				lane.BufferBindings,
				lane.Pipeline,
				commandSet.GetAllocatedPages(activeIndirectSlot, laneDefinition.ExecutionIndex)));
		}

		return new ShadowMapPassConfig
		{
			CascadeIndex = cascadeIndex,
			FramebufferWidth = depthTarget.Descriptor.Width,
			FramebufferHeight = depthTarget.Descriptor.Height,
			DepthTarget = depthTarget,
			InstanceBuffer = gpuDrawResources.InstanceBuffer,
			MaterialBuffer = gpuDrawResources.MaterialBuffer,
			TerrainMaterialBuffer = gpuDrawResources.TerrainMaterialBuffer,
			TerrainLayerBuffer = gpuDrawResources.TerrainLayerBuffer,
			DrawArgsBuffer = gpuDrawResources.ShadowDrawArgsBuffer,
			VisibleInstanceBuffer = gpuDrawResources.ShadowVisibleInstanceBuffer,
			CameraBuffer = gpuDrawResources.ShadowCameraBuffer,
			MaterialGenerationBuffer = gpuDrawResources.MaterialGenerationBuffer,
			DrawExecutionRangePerBucketBuffer = gpuDrawResources.ShadowDrawExecutionRangePerBucketBuffer,
			DrawArgsBaseOffsetBytes = gpuDrawResources.GetShadowDrawArgsOffsetBytes(cascadeIndex),
			Buckets = buckets.AsMemory(),
			FallbackMaxCommandCount = gpuDrawResources.ActiveDrawCommandUpperBound,
			IndirectCommandSlot = activeIndirectSlot,
			PackedVertexBuffer = gpuDrawResources.PackedMeshVertexBuffer,
			PackedIndexBuffer = gpuDrawResources.PackedMeshIndexBuffer,
			PackedVertexStride = gpuDrawResources.PackedMeshVertexStride,
			CompactedExecutionRangeBuffer = _compactedExecutionByCascade[cascadeIndex]
				? commandSet.CompactedExecutionRangeBuffer
				: null
		};
	}

	private string GetBucketProfileName(int cascadeIndex, in ShadowMapExecutionBucket bucket)
	{
		var key = (cascadeIndex, bucket.ExecutionIndex);
		if (_bucketProfileNames.TryGetValue(key, out var name) == false)
		{
			name = $"Shadow.C{cascadeIndex}.{bucket.DebugName}";
			_bucketProfileNames.Add(key, name);
		}

		return name;
	}

	public void Record(RenderGraphContext context, in ShadowMapPassConfig config)
	{
		ArgumentNullException.ThrowIfNull(context);

		var commandList = context.CommandList;
		var targets = new PassTargets(
			Array.Empty<ColorTargetBinding>(),
			new DepthTargetBinding(config.DepthTarget));
		var viewport = new Viewport(0.0f, 0.0f, config.FramebufferWidth, config.FramebufferHeight);
		commandList.BeginPass(targets, viewport);
		commandList.ClearDepthStencil(1.0f);
		commandList.SetScissorRect(new RectInt(0, 0, config.FramebufferWidth, config.FramebufferHeight));

		if (_currentFrameData.Enabled == false ||
		    config.InstanceBuffer is null ||
		    config.MaterialBuffer is null ||
		    config.DrawArgsBuffer is null ||
		    config.VisibleInstanceBuffer is null ||
		    config.CameraBuffer is null)
		{
			commandList.EndPass();
			return;
		}

		UploadCameraConstants(context, config, commandList);

		var buckets = config.Buckets.Span;
		if (buckets.Length == 0)
		{
			commandList.EndPass();
			return;
		}
		commandList.SetPrimitiveTopology(PrimitiveTopology.TriangleList);
		SharedDrawIndirectExecution.BindPackedGeometry(
			commandList,
			config.PackedVertexBuffer,
			config.PackedIndexBuffer,
			config.PackedVertexStride);

		for (var i = 0; i < buckets.Length; i++)
		{
			var bucket = buckets[i];
			using (FrameProfiler.Instance.Measure(GetBucketProfileName(config.CascadeIndex, bucket)))
			{
				commandList.BindPipeline(bucket.Pipeline);
				commandList.BindConstantBuffer(bucket.BufferBindings.InstanceRegisterIndex, config.InstanceBuffer);
				commandList.BindConstantBuffer(bucket.BufferBindings.MaterialRegisterIndex, config.MaterialBuffer);
				commandList.BindConstantBuffer(
					bucket.BufferBindings.DrawArgsRegisterIndex,
					config.DrawArgsBuffer,
					config.DrawArgsBaseOffsetBytes);
				commandList.BindConstantBuffer(
					bucket.BufferBindings.VisibleInstanceRegisterIndex,
					config.VisibleInstanceBuffer);
				if (config.MaterialGenerationBuffer is not null)
				{
					commandList.BindConstantBuffer(bucket.BufferBindings.MaterialGenerationRegisterIndex, config.MaterialGenerationBuffer);
				}
				if (config.TerrainMaterialBuffer is not null &&
				    bucket.BufferBindings.TerrainMaterialRegisterIndex is { } terrainMaterialRegisterIndex)
				{
					commandList.BindConstantBuffer(terrainMaterialRegisterIndex, config.TerrainMaterialBuffer);
				}
				if (config.TerrainLayerBuffer is not null &&
				    bucket.BufferBindings.TerrainLayerRegisterIndex is { } terrainLayerRegisterIndex)
				{
					commandList.BindConstantBuffer(terrainLayerRegisterIndex, config.TerrainLayerBuffer);
				}

				commandList.BindConstantBuffer(
					_cameraShader.Writer("CameraParams").RegisterIndex,
					config.CameraBuffer);
				if (config.CompactedExecutionRangeBuffer is { } executionRangeBuffer)
				{
					SharedDrawIndirectExecution.ExecuteCompactedPages(
						commandList,
						bucket.IndirectCommandPages.Span,
						executionRangeBuffer,
						config.FallbackMaxCommandCount);
				}
				else
				{
					SharedDrawIndirectExecution.ExecutePages(
						commandList,
						bucket.IndirectCommandPages.Span,
						config.FallbackMaxCommandCount);
				}
			}
		}

		commandList.EndPass();
	}

	private ShadowLane BuildLane((int CascadeIndex, GpuDrawExecutionKey ExecutionKey) key, IGfxDevice device)
	{
		if (GpuDrawExecutionLanes.TryGetDefinition(key.ExecutionKey, out var lane) == false)
		{
			throw new InvalidOperationException($"No shadow execution lane is defined for '{key.ExecutionKey}'.");
		}

		var renderState = new RenderStateDescriptor(
			FillMode.Solid,
			lane.ResolveCullMode(CullMode.Back),
			depthTestEnabled: true,
			depthWriteEnabled: true,
			BlendMode.Opaque,
			reverseWinding: lane.ReverseWinding);
		var state = new GraphicsPipelineState(
			new RenderTargetFormats(Array.Empty<TextureFormat>()),
			new DepthStencilFormat(TextureFormat.D32Float),
			renderState,
			GraphicsLayoutKind.Material,
			$"Shadow:{lane.ShaderVariant}:C{key.CascadeIndex}");
		var shader = new GraphicsShader(
			_shaderSource,
			lane.BucketId == GpuDrawBucketId.Impostor ? EngineShaderPrograms.ImpostorShadow : EngineShaderPrograms.ShadowMap,
			"vertexShader",
			"fragmentShader",
			lane.PreprocessorDefine,
			lane.DrawKind == GpuDrawKind.Terrain ? "WOLF_SHADOW_TERRAIN" : string.Empty,
			$"WOLF_SHADOW_CASCADE_INDEX={key.CascadeIndex}");
		var pipeline = shader.GetPipeline(device, state);
		var reflection = shader.ReflectionLayout;

		return new ShadowLane(
			pipeline,
			SharedDrawGraphicsBufferBindings.FromShadowReflection(reflection),
			reflection);
	}

	private void UploadCameraConstants(RenderGraphContext context, in ShadowMapPassConfig config, IGfxCommandList commandList)
	{
		var cameraWriter = _cameraShader.Writer("CameraParams");
		cameraWriter.Clear();
		cameraWriter.SetMatrix4x4("viewProjection0", _currentFrameData.CascadeViewProjection0);
		cameraWriter.SetMatrix4x4("viewProjection1", _currentFrameData.CascadeViewProjection1);
		cameraWriter.SetMatrix4x4("viewProjection2", _currentFrameData.CascadeViewProjection2);
		var sceneData = context.SceneData;
		cameraWriter.SetVector3("cameraPosition", sceneData.CameraOrigin);
		WindFrameState.Write(cameraWriter, sceneData.Wind, sceneData.Wind, includePrevious: false);

		if (config.CameraBuffer is IWritableGpuBuffer writableCameraBuffer)
		{
			writableCameraBuffer.Write<byte>(cameraWriter.AsBytes());
			return;
		}

		commandList.SetGraphicsConstants(cameraWriter.RegisterIndex, cameraWriter.AsBytes());
	}

	private static void ValidateCascadeIndex(int cascadeIndex)
	{
		if (cascadeIndex < 0 || cascadeIndex >= MaxCascadeCount)
		{
			throw new ArgumentOutOfRangeException(nameof(cascadeIndex), cascadeIndex, "Cascade index is out of range.");
		}
	}

	private static ShadowFrameData CreateDisabledFrameData() => CreateDisabledFrameData(ResolvedShadowMapConfig.Default);

	private static ShadowFrameData CreateDisabledFrameData(in ResolvedShadowMapConfig config) => new(
		enabled: false,
		cascadeCount: config.CascadeCount,
		cascadeViewProjection0: Matrix4x4.Identity,
		cascadeViewProjection1: Matrix4x4.Identity,
		cascadeViewProjection2: Matrix4x4.Identity,
		cascadeSplit0: CascadeSplitDistances[0],
		cascadeSplit1: CascadeSplitDistances[1],
		cascadeSplit2: config.MaxDistance,
		cascadeBlendDistance: config.CascadeBlendDistance,
		maxDistance: config.MaxDistance,
		shadowedDirectionalLightIndex: -1,
		depthBiases: ComputeDefaultCascadeDepthBiases(config),
		normalOffsets: ComputeDefaultCascadeNormalOffsets(config),
		strength: DefaultStrength,
		mapResolution: config.CascadeResolution);

	private static Vector3 ComputeDefaultCascadeDepthBiases(in ResolvedShadowMapConfig config)
	{
		Span<float> splits = stackalloc float[MaxCascadeCount];
		BuildConfiguredCascadeSplits(splits, config);
		return ComputeCascadeDepthBiases(splits, config);
	}

	private static Vector3 ComputeDefaultCascadeNormalOffsets(in ResolvedShadowMapConfig config)
	{
		Span<float> splits = stackalloc float[MaxCascadeCount];
		BuildConfiguredCascadeSplits(splits, config);
		return ComputeCascadeNormalOffsets(splits, config);
	}

	private static bool TryBuildShadowCascades(
		SceneDrawData sceneData,
		in ResolvedShadowMapConfig config,
		out Matrix4x4[] cascadeMatrices,
		out float[] cascadeSplits,
		out int shadowedLightIndex,
		out float shadowStrength,
		out float angularDiameter)
	{
		cascadeMatrices = new Matrix4x4[MaxCascadeCount];
		cascadeSplits = new float[MaxCascadeCount];
		shadowedLightIndex = -1;

		if (TryGetShadowedDirectionalLight(
			sceneData,
			out var lightDirection,
			out shadowedLightIndex,
			out shadowStrength,
			out angularDiameter) == false)
		{
			return false;
		}

		BuildConfiguredCascadeSplits(cascadeSplits, config);
		for (var i = 0; i < config.CascadeCount; i++)
		{
			cascadeMatrices[i] = BuildCascadeViewProjection(sceneData, lightDirection, cascadeSplits[i], config);
		}

		for (var i = config.CascadeCount; i < MaxCascadeCount; i++)
		{
			cascadeMatrices[i] = cascadeMatrices[config.CascadeCount - 1];
		}

		return true;
	}

	internal static bool TryGetShadowedDirectionalLight(
		SceneDrawData sceneData,
		out Vector3 lightDirection,
		out int shadowedLightIndex,
		out float shadowStrength,
		out float angularDiameter)
	{
		lightDirection = Vector3.Zero;
		shadowedLightIndex = -1;
		shadowStrength = DefaultStrength;
		angularDiameter = 0.0f;
		var directionalLightCount = 0;
		if (sceneData.Lights.Count == 0)
		{
			return false;
		}

		for (var i = 0; i < sceneData.Lights.Count; i++)
		{
			var packet = sceneData.Lights[i];
			if (packet.Light.Type != LightType.Directional)
			{
				continue;
			}

			var forward = Vector3.TransformNormal(Vector3.UnitZ, packet.Transform);
			if (forward == Vector3.Zero)
			{
				forward = new Vector3(0.0f, -1.0f, 0.0f);
			}

			lightDirection = Vector3.Normalize(forward);
			shadowedLightIndex = directionalLightCount;
			angularDiameter = packet.Light.AngularDiameter;
			shadowStrength = Math.Clamp(packet.Light.ShadowStrength, 0.0f, 1.0f);
			return true;
		}

		return false;
	}

	private static void BuildConfiguredCascadeSplits(Span<float> destination, in ResolvedShadowMapConfig config)
	{
		if (destination.Length < MaxCascadeCount)
		{
			throw new ArgumentException("Destination span must contain all cascade splits.", nameof(destination));
		}

		if (CascadeSplitDistances.Count != MaxCascadeCount)
		{
			throw new InvalidOperationException(
				$"Cascade split list must contain exactly {MaxCascadeCount} elements.");
		}

		var previous = 0.01f;
		for (var i = 0; i < MaxCascadeCount; i++)
		{
			var split = i >= config.CascadeCount - 1
				? config.MaxDistance
				: CascadeSplitDistances[i];
			destination[i] = Math.Clamp(split, previous, config.MaxDistance);
			previous = destination[i];
		}
	}

	private static Matrix4x4 BuildCascadeViewProjection(
		SceneDrawData sceneData,
		Vector3 lightDirection,
		float receiverRadius,
		in ResolvedShadowMapConfig config)
	{
		// Keep the shadow volume anchored to the camera origin in camera-relative space.
		var frustumCenter = Vector3.Zero;
		var up = Math.Abs(Vector3.Dot(lightDirection, Vector3.UnitY)) > 0.99f
			? Vector3.UnitZ
			: Vector3.UnitY;
		var eye = frustumCenter - (lightDirection * (receiverRadius + 64.0f));
		var lightView = Matrix4x4.CreateLookAtLeftHanded(eye, frustumCenter, up);

		var halfExtent = receiverRadius;
		var centerLs = Vector3.Transform(frustumCenter, lightView);

		// Snap the projection center to shadow texels for camera-motion stability.
		var worldUnitsPerTexel = MathF.Max((halfExtent * 2.0f) / config.CascadeResolution, 1e-6f);
		var lightAxisX = new Vector3(lightView.M11, lightView.M21, lightView.M31);
		var lightAxisY = new Vector3(lightView.M12, lightView.M22, lightView.M32);
		var cameraLsX = Vector3.Dot(sceneData.CameraOrigin, lightAxisX);
		var cameraLsY = Vector3.Dot(sceneData.CameraOrigin, lightAxisY);
		var snappedCameraLsX = MathF.Round(cameraLsX / worldUnitsPerTexel, MidpointRounding.AwayFromZero) * worldUnitsPerTexel;
		var snappedCameraLsY = MathF.Round(cameraLsY / worldUnitsPerTexel, MidpointRounding.AwayFromZero) * worldUnitsPerTexel;
		centerLs.X += snappedCameraLsX - cameraLsX;
		centerLs.Y += snappedCameraLsY - cameraLsY;

		var minX = centerLs.X - halfExtent;
		var maxX = centerLs.X + halfExtent;
		var minY = centerLs.Y - halfExtent;
		var maxY = centerLs.Y + halfExtent;

		var nearPlane = MathF.Max(0.1f, centerLs.Z - (receiverRadius + CasterPaddingNear));
		var depthSpan = ComputeCascadeDepthSpan(receiverRadius);
		var farPlane = nearPlane + depthSpan;
		var lightProjection = Matrix4x4.CreateOrthographicOffCenterLeftHanded(
			minX,
			maxX,
			minY,
			maxY,
			nearPlane,
			farPlane);
		return lightView * lightProjection;
	}

	private static Vector4 ComputePcssParameters(
		ShadowMapFilter filter,
		float angularDiameter,
		ReadOnlySpan<float> splits,
		in ResolvedShadowMapConfig config)
	{
		if (filter != ShadowMapFilter.Pcss) return Vector4.Zero;

		const float maxRadiusTexels = 8.0f;
		var halfAngle = Light.ClampAngularDiameter(angularDiameter) * (MathF.PI / 360.0f);
		var slope = MathF.Tan(halfAngle);

		return new Vector4(
			ComputePcssScale(splits[0], slope, config),
			ComputePcssScale(splits[1], slope, config),
			ComputePcssScale(splits[2], slope, config),
			maxRadiusTexels);
	}

	private static float ComputePcssScale(float split, float slope, in ResolvedShadowMapConfig config)
	{
		// Orthographic depth is linear. Undo its normalization before projecting the light cone.
		return slope * ComputeCascadeDepthSpan(split) / ComputeWorldUnitsPerTexel(split, config);
	}

	private static Vector3 ComputeCascadeDepthBiases(ReadOnlySpan<float> cascadeSplits, in ResolvedShadowMapConfig config)
	{
		if (cascadeSplits.Length < MaxCascadeCount)
		{
			throw new ArgumentException("Cascade split span must contain all cascade splits.", nameof(cascadeSplits));
		}

		return new Vector3(
			ComputeCascadeDepthBias(cascadeSplits[0], config),
			ComputeCascadeDepthBias(cascadeSplits[1], config),
			ComputeCascadeDepthBias(cascadeSplits[2], config));
	}

	private static float ComputeCascadeDepthBias(float receiverRadius, in ResolvedShadowMapConfig config)
	{
		var worldBias = config.DepthBias + (ComputeWorldUnitsPerTexel(receiverRadius, config) * DepthBiasTexelScale);
		return worldBias / ComputeCascadeDepthSpan(receiverRadius);
	}

	private static Vector3 ComputeCascadeNormalOffsets(ReadOnlySpan<float> cascadeSplits, in ResolvedShadowMapConfig config)
	{
		if (cascadeSplits.Length < MaxCascadeCount)
		{
			throw new ArgumentException("Cascade split span must contain all cascade splits.", nameof(cascadeSplits));
		}

		return new Vector3(
			ComputeWorldUnitsPerTexel(cascadeSplits[0], config) * NormalOffsetTexelScale,
			ComputeWorldUnitsPerTexel(cascadeSplits[1], config) * NormalOffsetTexelScale,
			ComputeWorldUnitsPerTexel(cascadeSplits[2], config) * NormalOffsetTexelScale);
	}

	private static float ComputeWorldUnitsPerTexel(float receiverRadius, in ResolvedShadowMapConfig config) =>
		MathF.Max((receiverRadius * 2.0f) / config.CascadeResolution, 1e-6f);

	private static float ComputeCascadeDepthSpan(float receiverRadius) =>
		MathF.Max((receiverRadius * 2.0f) + CasterPaddingNear + CasterPaddingFar, 1.0f);

	private readonly struct ResolvedShadowMapConfig
	{
		public static readonly ResolvedShadowMapConfig Default = From(new ShadowMapConfig());

		private ResolvedShadowMapConfig(
			int cascadeCount,
			int cascadeResolution,
			float cascadeBlendDistance,
			float maxDistance,
			float depthBias)
		{
			CascadeCount = cascadeCount;
			CascadeResolution = cascadeResolution;
			CascadeBlendDistance = cascadeBlendDistance;
			MaxDistance = maxDistance;
			DepthBias = depthBias;
		}

		public int CascadeCount { get; }
		public int CascadeResolution { get; }
		public float CascadeBlendDistance { get; }
		public float MaxDistance { get; }
		public float DepthBias { get; }

		public static ResolvedShadowMapConfig From(in ShadowMapConfig config)
		{
			var cascadeCount = Math.Clamp(config.CascadeCount, 1, MaxCascadeCount);
			var cascadeResolution = Math.Max(1, config.CascadeResolution);
			var maxDistance = Math.Max(0.01f, config.MaxDistance);
			return new ResolvedShadowMapConfig(
				cascadeCount,
				cascadeResolution,
				Math.Max(0.0f, config.CascadeBlendDistance),
				maxDistance,
				Math.Max(0.0f, config.DepthBias));
		}
	}

	/// <summary>The lanes of one cascade's draw record sets.</summary>
	private sealed class CascadeLaneBindings : ILaneBindingProvider
	{
		private readonly ShadowMapPass _pass;
		private readonly int _cascadeIndex;

		public CascadeLaneBindings(ShadowMapPass pass, int cascadeIndex)
		{
			_pass = pass;
			_cascadeIndex = cascadeIndex;
		}

		public ulong Generation => _pass._lanes.Generation;

		public bool IsLaneDrawn(GpuDrawExecutionLaneDefinition lane) => _pass.HasIndirectLane(_cascadeIndex, lane);

		public SharedDrawGraphicsBufferBindings? GetBufferBindings(GpuDrawExecutionLaneDefinition lane) =>
			_pass.GetBufferBindings(_cascadeIndex, lane);

		public GraphicsPassBindingSet? GetPassBindings(GpuDrawExecutionLaneDefinition lane) =>
			_pass.GetPassBindingSet(_cascadeIndex, lane);

		public IGfxPipeline? GetPipeline(GpuDrawExecutionLaneDefinition lane) => _pass.GetPipeline(_cascadeIndex, lane);
	}

	/// <summary>What a cascade lane's draws need from its shader variant.</summary>
	private sealed record ShadowLane(
		IGfxPipeline Pipeline,
		SharedDrawGraphicsBufferBindings BufferBindings,
		ShaderReflectionLayout Reflection);
}
