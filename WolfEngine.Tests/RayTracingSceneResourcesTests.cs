using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Tests;

[TestFixture]
internal sealed class RayTracingSceneResourcesTests
{
	[TestCase(0u)]
	[TestCase(1u)]
	[TestCase(65534u)]
	[TestCase(65535u)]
	[TestCase(65536u)]
	[TestCase(131070u)]
	[TestCase((uint)GpuDrawResources.MaxInstanceCount)]
	public void DdgiActivityScatterDispatch_CoversEveryInstanceWithinBaselineGroupLimits(uint instanceUpperBound)
	{
		var (x, y, z) = DdgiUtilities.GetActivityScatterDispatchGroupCount(instanceUpperBound);
		var source = File.ReadAllText(ShaderPath("Ddgi/ddgi_classify.compute.slang"));
		var rowWidth = MetalIndirectCompactionKernelTests.ReadUintConstant(source, "DDGI_ACTIVITY_SCATTER_ROW_WIDTH");

		Assert.Multiple(() =>
		{
			Assert.That(x, Is.InRange(1u, 65535u));
			Assert.That(y, Is.InRange(1u, 65535u));
			Assert.That(z, Is.EqualTo(1u));
			Assert.That(rowWidth, Is.EqualTo(DdgiUtilities.ActivityScatterRowWidth));
		});

		var nextInstance = 0u;
		for (var groupY = 0u; groupY < y; groupY++)
		{
			for (var groupX = 0u; groupX < x; groupX++)
			{
				var instanceIndex = groupX + groupY * rowWidth;
				if (instanceIndex >= instanceUpperBound)
				{
					continue;
				}

				if (instanceIndex != nextInstance)
				{
					Assert.Fail($"Expected instance {nextInstance}, got {instanceIndex}.");
				}

				nextInstance++;
			}
		}

		Assert.That(nextInstance, Is.EqualTo(instanceUpperBound));
	}

	[Test]
	public void DdgiScatterBoundsCoverEveryIntersectingProbe()
	{
		const int count = 9;
		const float spacing = 2.25f;
		const float influence = spacing + 0.2f;
		var origin = new Vector3(-9.0f, 3.0f, -4.0f);
		var random = new Random(16462);
		for (var sample = 0; sample < 1000; sample++)
		{
			var center = origin + new Vector3(
				(float)random.NextDouble() * 32.0f - 6.0f,
				(float)random.NextDouble() * 32.0f - 6.0f,
				(float)random.NextDouble() * 32.0f - 6.0f);
			var radius = (float)random.NextDouble() * 8.0f;
			var reach = radius + influence;
			var lower = (center - new Vector3(reach) - origin) / spacing;
			var upper = (center + new Vector3(reach) - origin) / spacing;
			var minimum = Vector3.Clamp(
				new Vector3(MathF.Floor(lower.X), MathF.Floor(lower.Y), MathF.Floor(lower.Z)) - Vector3.One,
				Vector3.Zero,
				new Vector3(count - 1));
			var maximum = Vector3.Clamp(
				new Vector3(MathF.Ceiling(upper.X), MathF.Ceiling(upper.Y), MathF.Ceiling(upper.Z)) + Vector3.One,
				Vector3.Zero,
				new Vector3(count - 1));
			for (var z = 0; z < count; z++)
			for (var y = 0; y < count; y++)
			for (var x = 0; x < count; x++)
			{
				var position = origin + new Vector3(x, y, z) * spacing;
				var delta = Vector3.Abs(center - position) - new Vector3(influence);
				var outside = Vector3.Max(delta, Vector3.Zero);
				if (outside.LengthSquared() <= radius * radius)
				{
					Assert.That(x, Is.InRange(minimum.X, maximum.X));
					Assert.That(y, Is.InRange(minimum.Y, maximum.Y));
					Assert.That(z, Is.InRange(minimum.Z, maximum.Z));
				}
			}
		}
	}

	[Test]
	public void TonemappingAndPresentationShadersCompileForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		foreach (var mode in Enum.GetValues<TonemappingMode>())
		{
			var tonemapping = shaderCompiler.GetComputeShaderWithReflection(
				ShaderPath("PostProcess/tonemapping.compute.slang"),
				TonemappingPass.GetEntryPoint(mode),
				GraphicsBackendKind.Metal);
			Assert.That(tonemapping.Bytecode.IsEmpty, Is.False, mode.ToString());
		}

		var presentation = shaderCompiler.GetComputeShaderWithReflection(
			ShaderPath("PostProcess/copy_to_final.compute.slang"),
			"CopyToFinalCS",
			GraphicsBackendKind.Metal);

		Assert.That(presentation.Bytecode.IsEmpty, Is.False);
		Assert.That(
			presentation.ReflectionLayout.GetConstantBuffer("BindlessHandles")
				.GetFieldOrThrow("encodedSceneOutputHandle").ValueKind,
			Is.EqualTo(ShaderConstantFieldValueKind.UInt));
	}

	[Test]
	public void TonemappingAndPresentationShadersCompileForD3D12()
	{
		if (OperatingSystem.IsWindows() == false)
		{
			Assert.Ignore("DirectX shader validation only runs on Windows.");
		}

		var shaderCompiler = new ShaderCompiler();
		foreach (var shader in new[]
		{
			(Name: "PostProcess/tonemapping.compute.slang", EntryPoint: "TonemappingAces"),
			(Name: "PostProcess/tonemapping.compute.slang", EntryPoint: "TonemappingAgX"),
			(Name: "PostProcess/tonemapping.compute.slang", EntryPoint: "TonemappingPbrNeutral"),
			(Name: "PostProcess/copy_to_final.compute.slang", EntryPoint: "CopyToFinalCS")
		})
		{
			var compiled = shaderCompiler.GetComputeShaderWithReflection(
				ShaderPath(shader.Name),
				shader.EntryPoint,
				GraphicsBackendKind.D3D12);
			Assert.That(compiled.Bytecode.IsEmpty, Is.False, shader.Name);
		}
	}

	[Test]
	public void GpuDrawCullShaderCompilesWithMultiViewLayoutForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		var compiled = shaderCompiler.GetComputeShaderWithReflection(
			ShaderPath("GpuDraw/gpu_draw_cull.compute.slang"),
			"CSCull",
			GraphicsBackendKind.Metal);
		var diagnosticCompiled = shaderCompiler.GetComputeShaderWithReflection(
			ShaderPath("GpuDraw/gpu_draw_cull.compute.slang"),
			"CSCull",
			GraphicsBackendKind.Metal,
			"WOLF_GPU_DRAW_DIAGNOSTICS");
		var cullParams = compiled.ReflectionLayout.GetConstantBuffer("CullParams");

		Assert.That(compiled.Bytecode.IsEmpty, Is.False);
		Assert.That(compiled.ThreadGroupSize.X, Is.EqualTo(64));
		Assert.That(cullParams.GetFieldOrThrow("planes[17]").ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.Vector4));
		Assert.That(cullParams.GetFieldOrThrow("planes[71]").ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.Vector4));
		Assert.That(cullParams.GetFieldOrThrow("planeCounts[2]").ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.UInt));
		Assert.That(cullParams.GetFieldOrThrow("viewCount").ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.UInt));
		Assert.That(cullParams.GetFieldOrThrow("outputDrawArgsStride").ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.UInt));
		Assert.That(cullParams.GetFieldOrThrow("outputLaneStride").ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.UInt));
		Assert.That(cullParams.GetFieldOrThrow("participatingLaneMask").ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.UInt));
		Assert.That(compiled.ReflectionLayout.GetResource("g_DrawArgs").RegisterIndex, Is.EqualTo(3u));
		Assert.That(compiled.ReflectionLayout.TryGetResource("g_DrawExecutionRangePerBucket", out _), Is.False);
		Assert.That(compiled.ReflectionLayout.TryGetResource("g_Diagnostics", out _), Is.False);
		Assert.That(diagnosticCompiled.ReflectionLayout.GetResource("g_DrawExecutionRangePerBucket").RegisterIndex, Is.EqualTo(5u));
		Assert.That(diagnosticCompiled.ReflectionLayout.GetResource("g_Diagnostics").RegisterIndex, Is.EqualTo(10u));
	}

	[Test]
	public void RtaoShaderCompilesForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		var compiled = shaderCompiler.GetComputeShaderWithReflection(
			ShaderPath("AmbientOcclusion/ao_rtao.compute.slang"),
			"AmbientOcclusionRayTracedCS",
			GraphicsBackendKind.Metal);

		Assert.That(compiled.Bytecode.IsEmpty, Is.False);
		Assert.That(compiled.ThreadGroupSize.X, Is.EqualTo(8));
		Assert.That(compiled.ThreadGroupSize.Y, Is.EqualTo(8));
	}

	[Test]
	public void TerrainRayTracingVertexUpdateShaderCompilesForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		var compiled = shaderCompiler.GetComputeShaderWithReflection(
			ShaderPath("Terrain/terrain_rt_vertex_update.compute.slang"),
			"TerrainRayTracingVertexUpdateCS",
			GraphicsBackendKind.Metal);

		Assert.That(compiled.Bytecode.IsEmpty, Is.False);
		Assert.That(compiled.ThreadGroupSize.X, Is.EqualTo(64));
		Assert.That(compiled.ReflectionLayout.GetConstantBuffer("TerrainRtVertexUpdateParams"), Is.Not.Null);
	}

	[Test]
	public void NamedComputeShadersCompileForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		foreach (var shader in new[]
		{
			(Name: "AmbientOcclusion/ao_rtao.compute.slang", EntryPoint: "AmbientOcclusionRayTracedCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "AmbientOcclusion/ao_vbao.compute.slang", EntryPoint: "AmbientOcclusionVisibilityBitmaskCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "AmbientOcclusion/ao_blur.compute.slang", EntryPoint: "AmbientOcclusionBlurCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "AmbientOcclusion/ao_upsample.compute.slang", EntryPoint: "AmbientOcclusionUpsampleCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "ScreenSpaceShadows/screen_space_shadows.compute.slang", EntryPoint: "ScreenSpaceShadowsCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "ThirdParty/FfxCas/cas_sharpen.compute.slang", EntryPoint: "CasSharpenCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/bloom.compute.slang", EntryPoint: "BloomPrefilterCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/bloom.compute.slang", EntryPoint: "BloomDownsampleCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/bloom.compute.slang", EntryPoint: "BloomUpsampleCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/bloom.compute.slang", EntryPoint: "BloomCompositeCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/copy_to_final.compute.slang", EntryPoint: "CopyToFinalCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Lighting/deferred_lighting.compute.slang", EntryPoint: "DeferredLightingCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Geometry/gbuffer_decal_seed.compute.slang", EntryPoint: "GBufferDecalSeedCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Reflections/reflections_ssr.compute.slang", EntryPoint: "ReflectionsScreenSpaceCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Reflections/reflections_rt.compute.slang", EntryPoint: "ReflectionsRayTracedCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Taa/taa_history_store.compute.slang", EntryPoint: "TaaHistoryStoreCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Taa/taa_resolve.compute.slang", EntryPoint: "TaaResolveCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Terrain/terrain_rt_vertex_update.compute.slang", EntryPoint: "TerrainRayTracingVertexUpdateCS", ThreadsX: 64u, ThreadsY: 1u),
			(Name: "Terrain/terrain_normal_map.compute.slang", EntryPoint: "TerrainNormalMapCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/tonemapping.compute.slang", EntryPoint: "TonemappingAces", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/tonemapping.compute.slang", EntryPoint: "TonemappingAgX", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "PostProcess/tonemapping.compute.slang", EntryPoint: "TonemappingPbrNeutral", ThreadsX: 8u, ThreadsY: 8u)
		})
		{
			var compiled = shaderCompiler.GetComputeShaderWithReflection(
				ShaderPath(shader.Name),
				shader.EntryPoint,
				GraphicsBackendKind.Metal);

			Assert.That(compiled.Bytecode.IsEmpty, Is.False, shader.Name);
			Assert.That(compiled.ThreadGroupSize.X, Is.EqualTo(shader.ThreadsX), shader.Name);
			Assert.That(compiled.ThreadGroupSize.Y, Is.EqualTo(shader.ThreadsY), shader.Name);
		}
	}

	[Test]
	public void DdgiShadersCompileForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		foreach (var shader in new[]
		{
			(Name: "Ddgi/ddgi_classify.compute.slang", EntryPoint: "DdgiProbeActivityClearCS", ThreadsX: 64u, ThreadsY: 1u),
			(Name: "Ddgi/ddgi_classify.compute.slang", EntryPoint: "DdgiProbeActivityScatterCS", ThreadsX: 64u, ThreadsY: 1u),
			(Name: "Ddgi/ddgi_classify.compute.slang", EntryPoint: "DdgiProbeClassifyCS", ThreadsX: 64u, ThreadsY: 1u),
			(Name: "Ddgi/ddgi_trace.compute.slang", EntryPoint: "DdgiProbeTraceCS", ThreadsX: 64u, ThreadsY: 1u),
			(Name: "Ddgi/ddgi_trace.compute.slang", EntryPoint: "DdgiRelocationTraceCS", ThreadsX: 16u, ThreadsY: 1u),
			(Name: "Ddgi/ddgi_relocate.compute.slang", EntryPoint: "DdgiRelocationSolveCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Ddgi/ddgi_irradiance_integrate.compute.slang", EntryPoint: "DdgiIrradianceIntegrateCS", ThreadsX: 8u, ThreadsY: 8u),
			(Name: "Ddgi/ddgi_integrate.compute.slang", EntryPoint: "DdgiVisibilityIntegrateCS", ThreadsX: 16u, ThreadsY: 16u)
		})
		{
			var compiled = shaderCompiler.GetComputeShaderWithReflection(
				ShaderPath(shader.Name),
				shader.EntryPoint,
				GraphicsBackendKind.Metal);

			Assert.That(compiled.Bytecode.IsEmpty, Is.False, shader.Name);
			Assert.That(compiled.ThreadGroupSize.X, Is.EqualTo(shader.ThreadsX), shader.Name);
			Assert.That(compiled.ThreadGroupSize.Y, Is.EqualTo(shader.ThreadsY), shader.Name);
			Assert.That(
				compiled.ReflectionLayout
					.GetConstantBuffer("DdgiSettings")
					.GetFieldOrThrow("scrollDeltaX")
					.ValueKind,
				Is.EqualTo(ShaderConstantFieldValueKind.Int),
				shader.Name);
			Assert.That(
				compiled.ReflectionLayout
					.GetConstantBuffer("DdgiSettings")
					.GetFieldOrThrow("debugProbeRelocationReadbackIndex")
					.ValueKind,
				Is.EqualTo(ShaderConstantFieldValueKind.UInt),
				shader.Name);
		}
	}

	[Test]
	public void RayTracingShadersCompileForD3D12()
	{
		if (OperatingSystem.IsWindows() == false)
		{
			Assert.Ignore("DirectX shader validation only runs on Windows.");
		}
		
		var shaderCompiler = new ShaderCompiler();
		foreach (var shader in new[]
		{
			(Name: "AmbientOcclusion/ao_rtao.compute.slang", EntryPoint: "AmbientOcclusionRayTracedCS"),
			(Name: "Ddgi/ddgi_classify.compute.slang", EntryPoint: "DdgiProbeActivityClearCS"),
			(Name: "Ddgi/ddgi_classify.compute.slang", EntryPoint: "DdgiProbeActivityScatterCS"),
			(Name: "Ddgi/ddgi_classify.compute.slang", EntryPoint: "DdgiProbeClassifyCS"),
			(Name: "Ddgi/ddgi_trace.compute.slang", EntryPoint: "DdgiProbeTraceCS"),
			(Name: "Ddgi/ddgi_trace.compute.slang", EntryPoint: "DdgiRelocationTraceCS"),
			(Name: "Ddgi/ddgi_relocate.compute.slang", EntryPoint: "DdgiRelocationSolveCS"),
			(Name: "Ddgi/ddgi_irradiance_integrate.compute.slang", EntryPoint: "DdgiIrradianceIntegrateCS"),
			(Name: "Ddgi/ddgi_integrate.compute.slang", EntryPoint: "DdgiVisibilityIntegrateCS")
		})
		{
			var compiled = shaderCompiler.GetComputeShaderWithReflection(
				ShaderPath(shader.Name),
				shader.EntryPoint,
				GraphicsBackendKind.D3D12);
			Assert.That(compiled.Bytecode.IsEmpty, Is.False, shader.Name);
		}
	}

	[Test]
	public void ReflectionShadersCompileForD3D12()
	{
		if (OperatingSystem.IsWindows() == false)
		{
			Assert.Ignore("DirectX shader validation only runs on Windows.");
		}

		var shaderCompiler = new ShaderCompiler();
		foreach (var shader in new[]
		{
			(Name: "Reflections/reflections_ssr.compute.slang", EntryPoint: "ReflectionsScreenSpaceCS"),
			(Name: "Reflections/reflections_rt.compute.slang", EntryPoint: "ReflectionsRayTracedCS")
		})
		{
			var compiled = shaderCompiler.GetComputeShaderWithReflection(
				ShaderPath(shader.Name),
				shader.EntryPoint,
				GraphicsBackendKind.D3D12);
			Assert.That(compiled.Bytecode.IsEmpty, Is.False, shader.Name);
			Assert.That(compiled.ThreadGroupSize.X, Is.EqualTo(8), shader.Name);
			Assert.That(compiled.ThreadGroupSize.Y, Is.EqualTo(8), shader.Name);
			Assert.That(
				compiled.ReflectionLayout.GetConstantBuffer("ReflectionSettings")
					.GetFieldOrThrow("maxRoughness").ValueKind,
				Is.EqualTo(ShaderConstantFieldValueKind.Float),
				shader.Name);
		}
	}

	[Test]
	public void DdgiProbeDebugShaderCompilesForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		var compiled = shaderCompiler.GetGraphicsShaderWithReflection(
			ShaderPath("Geometry/debug_primitive_forward.slang"),
			"vertexShader",
			"fragmentShader",
			GraphicsBackendKind.Metal);

		Assert.That(compiled.Bytecode.Vertex, Is.Not.Null);
		Assert.That(compiled.Bytecode.Pixel, Is.Not.Null);
		Assert.That(
			compiled.ReflectionLayout
				.GetConstantBuffer("DdgiDebugParams")
				.GetFieldOrThrow("ddgiProbeStateHandle")
				.ValueKind,
			Is.EqualTo(ShaderConstantFieldValueKind.UInt));
		Assert.That(
			SharedDrawGraphicsBufferBindings
				.FromTransparentReflection(compiled.ReflectionLayout)
				.DdgiDebugRegisterIndex,
			Is.EqualTo(4u));
	}

	[TestCase(0.0f, 0.0f, 0.25f, true)]
	[TestCase(2.0f, 0.0f, 0.25f, false)]
	[TestCase(1.25f, 0.0f, 0.25f, true)]
	[TestCase(3.0f, 0.0f, 2.0f, true)]
	[TestCase(1.15f, 1.2f, 0.26f, true)]
	public void DdgiProbeInfluenceUsesConservativeSphereAabbIntersection(
		float sphereCenterX,
		float sphereCenterY,
		float sphereRadius,
		bool expected)
	{
		Assert.That(
			DdgiUtilities.SphereIntersectsProbeInfluence(
				new Vector3(sphereCenterX, sphereCenterY, 0.0f),
				sphereRadius,
				Vector3.Zero,
				influenceHalfExtent: 1.0f),
			Is.EqualTo(expected));
	}

	[Test]
	public void DdgiProbeInfluenceExpandsByViewBias()
	{
		Assert.That(DdgiUtilities.GetProbeInfluenceHalfExtent(2.0f, 0.25f), Is.EqualTo(2.25f));
		Assert.That(DdgiUtilities.GetProbeInfluenceHalfExtent(0.0f, -1.0f), Is.EqualTo(0.001f));
		Assert.That(
			DdgiUtilities.SphereIntersectsProbeInfluence(
				new Vector3(2.2f, 0.0f, 0.0f),
				0.01f,
				Vector3.Zero,
				DdgiUtilities.GetProbeInfluenceHalfExtent(2.0f, 0.0f)),
			Is.False);
		Assert.That(
			DdgiUtilities.SphereIntersectsProbeInfluence(
				new Vector3(2.2f, 0.0f, 0.0f),
				0.01f,
				Vector3.Zero,
				DdgiUtilities.GetProbeInfluenceHalfExtent(2.0f, 0.25f)),
			Is.True);
	}

	[TestCase(false, false, true, 1, false)]
	[TestCase(true, false, true, 1, true)]
	[TestCase(true, true, false, 1, true)]
	[TestCase(true, true, true, 1, false)]
	[TestCase(true, true, true, 2, true)]
	public void DdgiGeometryAwareSchedulingHandlesEnableTransitions(
		bool enabled,
		bool previouslyEnabled,
		bool hasHistory,
		int frameSlot,
		bool expected)
	{
		Assert.That(
			DdgiUtilities.IsProbeUpdateActive(
				probeIndex: 2,
				probeUpdateFrames: 4,
				probeUpdateFrameIndex: frameSlot,
				forceFullUpdate: false,
				enabled: enabled,
				previouslyEnabled: previouslyEnabled,
				hasHistory: hasHistory),
			Is.EqualTo(expected));
	}

	[Test]
	public void DeferredLightingShaderCompilesForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var shaderCompiler = new ShaderCompiler();
		var compiled = shaderCompiler.GetComputeShaderWithReflection(
			ShaderPath("Lighting/deferred_lighting.compute.slang"),
			"DeferredLightingCS",
			GraphicsBackendKind.Metal);

		Assert.That(compiled.Bytecode.IsEmpty, Is.False);
		Assert.That(compiled.ThreadGroupSize.X, Is.EqualTo(8));
		Assert.That(compiled.ThreadGroupSize.Y, Is.EqualTo(8));

		var lightingLayout = compiled.ReflectionLayout.GetConstantBuffer("LightingParams");
		var scrollDeltaField = lightingLayout.GetFieldOrThrow("ddgiScrollDeltaX");
		Assert.That(scrollDeltaField.ValueKind, Is.EqualTo(ShaderConstantFieldValueKind.Int));

		var writer = new ShaderPropertyWriter(lightingLayout);
		writer.SetInt(scrollDeltaField, -7);
		Assert.That(
			BitConverter.ToInt32(writer.AsBytes().Slice(scrollDeltaField.Offset, sizeof(int))),
			Is.EqualTo(-7));
	}

	[Test]
	public void BloomDefaultsAndSettingsRoundTripThroughAssetJson()
	{
		var defaults = new RenderConfig().Bloom;
		Assert.That(defaults.Enabled, Is.True);
		Assert.That(defaults.Threshold, Is.EqualTo(1.0f));
		Assert.That(defaults.SoftKnee, Is.EqualTo(0.5f));
		Assert.That(defaults.Intensity, Is.EqualTo(0.08f));
		Assert.That(defaults.Scatter, Is.EqualTo(0.7f));
		Assert.That(defaults.Tint, Is.EqualTo(Vector3.One));
		Assert.That(defaults.Quality, Is.EqualTo(BloomQuality.High));

		var config = new RenderConfig { Bloom = new BloomConfig
		{
			Enabled = false, Threshold = 2.5f, SoftKnee = 0.25f, Intensity = 0.15f,
			Scatter = 0.4f, Tint = new Vector3(1.0f, 0.5f, 0.25f), Quality = BloomQuality.Low
		}};
		var roundTripped = JsonSerializer.Deserialize<RenderConfig>(
			JsonSerializer.Serialize(config, AssetJson.SerializerOptions), AssetJson.SerializerOptions)!;
		Assert.That(roundTripped.Bloom.Enabled, Is.False);
		Assert.That(roundTripped.Bloom.Threshold, Is.EqualTo(2.5f));
		Assert.That(roundTripped.Bloom.SoftKnee, Is.EqualTo(0.25f));
		Assert.That(roundTripped.Bloom.Intensity, Is.EqualTo(0.15f));
		Assert.That(roundTripped.Bloom.Scatter, Is.EqualTo(0.4f));
		Assert.That(roundTripped.Bloom.Tint, Is.EqualTo(new Vector3(1.0f, 0.5f, 0.25f)));
		Assert.That(roundTripped.Bloom.Quality, Is.EqualTo(BloomQuality.Low));
	}

	[Test]
	public void ReflectionDefaultsAndSettingsRoundTripThroughAssetJson()
	{
		var defaults = new RenderConfig().Reflections;
		Assert.That(defaults.Enabled, Is.True);
		Assert.That(defaults.Mode, Is.EqualTo(ReflectionMode.ScreenSpace));
		Assert.That(defaults.ScreenSpaceSettings.MaxSteps, Is.EqualTo(48));
		Assert.That(defaults.ScreenSpaceSettings.BinarySearchSteps, Is.EqualTo(5));
		Assert.That(defaults.RayTracedSettings.MaxRayDistance, Is.EqualTo(100.0f));

		var config = new RenderConfig
		{
			Reflections = new ReflectionConfig
			{
				Enabled = true,
				Mode = ReflectionMode.RayTraced,
				ScreenSpaceSettings = new ScreenSpaceReflectionSettings
				{
					MaxSteps = 24,
					BinarySearchSteps = 3,
					MaxRayDistance = 20.0f,
					Thickness = 0.25f,
					Bias = 0.04f,
					MaxRoughness = 0.5f,
					EdgeFade = 0.1f,
					Intensity = 0.8f
				},
				RayTracedSettings = new RayTracedReflectionSettings
				{
					MaxRayDistance = 75.0f,
					Bias = 0.05f,
					MaxRoughness = 0.7f,
					ScreenReuseThickness = 0.3f,
					Intensity = 0.9f
				}
			}
		};
		var roundTripped = JsonSerializer.Deserialize<RenderConfig>(
			JsonSerializer.Serialize(config, AssetJson.SerializerOptions),
			AssetJson.SerializerOptions)!;

		Assert.That(roundTripped.Reflections.Mode, Is.EqualTo(ReflectionMode.RayTraced));
		Assert.That(roundTripped.Reflections.ScreenSpaceSettings.MaxSteps, Is.EqualTo(24));
		Assert.That(roundTripped.Reflections.ScreenSpaceSettings.Thickness, Is.EqualTo(0.25f));
		Assert.That(roundTripped.Reflections.RayTracedSettings.MaxRayDistance, Is.EqualTo(75.0f));
		Assert.That(roundTripped.Reflections.RayTracedSettings.ScreenReuseThickness, Is.EqualTo(0.3f));
		Assert.That(roundTripped.Reflections.RayTracedSettings.Intensity, Is.EqualTo(0.9f));
	}

	private static string ShaderPath(string relativePath) => Path.GetFullPath(Path.Combine(
		TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "WolfEngine", "Shaders", relativePath));

	[Test]
	public void DdgiDefaultsAndAtlasSizingMatchMilestoneDefaults()
	{
		var config = new RenderConfig();
		var ddgi = config.DiffuseGlobalIllumination;

		Assert.That(ddgi.Enabled, Is.False);
		Assert.That(ddgi.Mode, Is.EqualTo(DiffuseGlobalIlluminationMode.RayTracedDdgi));
		Assert.That(ddgi.ProbeCounts.X, Is.EqualTo(16));
		Assert.That(ddgi.ProbeCounts.Y, Is.EqualTo(8));
		Assert.That(ddgi.ProbeCounts.Z, Is.EqualTo(16));
		Assert.That(ddgi.ProbeSpacing, Is.EqualTo(2.0f));
		Assert.That(ddgi.RaysPerProbe, Is.EqualTo(64));
		Assert.That(ddgi.ProbeUpdateFrames, Is.EqualTo(8));
		Assert.That(ddgi.MaxRayDistance, Is.EqualTo(6.0f));
		Assert.That(ddgi.NormalBias, Is.EqualTo(0.05f));
		Assert.That(ddgi.ViewBias, Is.EqualTo(0.2f));
		Assert.That(ddgi.HorizontalBlendDistance, Is.EqualTo(6.0f));
		Assert.That(ddgi.VerticalBlendDistance, Is.EqualTo(6.0f));
		Assert.That(ddgi.IrradianceTemporalBlendSpeed, Is.EqualTo(0.08f));
		Assert.That(ddgi.Hysteresis, Is.EqualTo(0.95f));
		Assert.That(ddgi.RecursiveBounceEnergy, Is.EqualTo(DdgiUtilities.DefaultRecursiveBounceEnergy));
		Assert.That(ddgi.ProbeRelocationEnabled, Is.True);
		Assert.That(ddgi.ProbeMinFrontfaceDistance, Is.EqualTo(0.2f));
		Assert.That(ddgi.ProbeBackfaceThreshold, Is.EqualTo(0.25f));
		Assert.That(ddgi.ProbeMaxRelocationDistanceFactor, Is.EqualTo(0.45f));
			Assert.That(ddgi.DebugProbeSpheres, Is.False);
			Assert.That(ddgi.DebugProbeSphereRadius, Is.EqualTo(0.15f));
			Assert.That(ddgi.DebugFirstProbeRelocationReadback, Is.False);
			Assert.That(ddgi.DebugProbeRelocationReadbackIndex, Is.EqualTo(0));

		var shape = DdgiUtilities.GetGridShape(ddgi);
		Assert.That(shape.ProbeCount, Is.EqualTo(2048));
		Assert.That(DdgiUtilities.GetAtlasSize(shape, DdgiUtilities.IrradianceTileInteriorSize), Is.EqualTo(new Int2(460, 450)));
		Assert.That(DdgiUtilities.GetAtlasSize(shape, DdgiUtilities.FullVisibilityTileInteriorSize), Is.EqualTo(new Int2(828, 810)));
	}

	[Test]
	public void RenderConfig_DdgiSettingsRoundTripThroughAssetJson()
	{
		var config = new RenderConfig
		{
			DiffuseGlobalIllumination = new DiffuseGlobalIlluminationConfig
			{
				Enabled = true,
				Mode = DiffuseGlobalIlluminationMode.RayTracedDdgi,
				Origin = new Vector3(1.0f, 2.0f, 3.0f),
				ProbeCounts = new DdgiProbeCounts { X = 4, Y = 5, Z = 6 },
				ProbeSpacing = 3.5f,
				RaysPerProbe = 32,
				ProbeUpdateFrames = 4,
				MaxRayDistance = 12.0f,
					NormalBias = 0.1f,
					ViewBias = 0.4f,
					HorizontalBlendDistance = 8.0f,
					VerticalBlendDistance = 4.0f,
					IrradianceTemporalBlendSpeed = 0.12f,
					Hysteresis = 0.8f,
					RecursiveBounceEnergy = 0.35f,
					ProbeRelocationEnabled = false,
					ProbeMinFrontfaceDistance = 0.3f,
					ProbeBackfaceThreshold = 0.4f,
					ProbeMaxRelocationDistanceFactor = 0.35f,
					DebugProbeSpheres = true,
					DebugProbeSphereRadius = 0.3f,
					DebugFirstProbeRelocationReadback = true,
					DebugProbeRelocationReadbackIndex = 37
			},
			ShadowMaps = new ShadowMapConfig
			{
				CascadeCount = 2,
				CascadeResolution = 1024,
				CascadeBlendDistance = 3.5f,
				MaxDistance = 96.0f,
				DepthBias = 0.08f
			}
		};

		var json = JsonSerializer.Serialize(config, AssetJson.SerializerOptions);
		var roundTripped = JsonSerializer.Deserialize<RenderConfig>(json, AssetJson.SerializerOptions)!;
		var ddgi = roundTripped.DiffuseGlobalIllumination;

		Assert.That(ddgi.Enabled, Is.True);
		Assert.That(ddgi.Mode, Is.EqualTo(DiffuseGlobalIlluminationMode.RayTracedDdgi));
		Assert.That(ddgi.Origin, Is.EqualTo(new Vector3(1.0f, 2.0f, 3.0f)));
		Assert.That(ddgi.ProbeCounts.X, Is.EqualTo(4));
		Assert.That(ddgi.ProbeCounts.Y, Is.EqualTo(5));
		Assert.That(ddgi.ProbeCounts.Z, Is.EqualTo(6));
		Assert.That(ddgi.ProbeSpacing, Is.EqualTo(3.5f));
		Assert.That(ddgi.RaysPerProbe, Is.EqualTo(32));
		Assert.That(ddgi.ProbeUpdateFrames, Is.EqualTo(4));
		Assert.That(ddgi.MaxRayDistance, Is.EqualTo(12.0f));
		Assert.That(ddgi.NormalBias, Is.EqualTo(0.1f));
		Assert.That(ddgi.ViewBias, Is.EqualTo(0.4f));
		Assert.That(ddgi.HorizontalBlendDistance, Is.EqualTo(8.0f));
		Assert.That(ddgi.VerticalBlendDistance, Is.EqualTo(4.0f));
		Assert.That(ddgi.IrradianceTemporalBlendSpeed, Is.EqualTo(0.12f));
		Assert.That(ddgi.Hysteresis, Is.EqualTo(0.8f));
		Assert.That(ddgi.RecursiveBounceEnergy, Is.EqualTo(0.35f));
		Assert.That(ddgi.ProbeRelocationEnabled, Is.False);
		Assert.That(ddgi.ProbeMinFrontfaceDistance, Is.EqualTo(0.3f));
		Assert.That(ddgi.ProbeBackfaceThreshold, Is.EqualTo(0.4f));
		Assert.That(ddgi.ProbeMaxRelocationDistanceFactor, Is.EqualTo(0.35f));
			Assert.That(ddgi.DebugProbeSpheres, Is.True);
			Assert.That(ddgi.DebugProbeSphereRadius, Is.EqualTo(0.3f));
			Assert.That(ddgi.DebugFirstProbeRelocationReadback, Is.True);
			Assert.That(ddgi.DebugProbeRelocationReadbackIndex, Is.EqualTo(37));
		Assert.That(roundTripped.ShadowMaps.CascadeCount, Is.EqualTo(2));
		Assert.That(roundTripped.ShadowMaps.CascadeResolution, Is.EqualTo(1024));
		Assert.That(roundTripped.ShadowMaps.CascadeBlendDistance, Is.EqualTo(3.5f));
		Assert.That(roundTripped.ShadowMaps.MaxDistance, Is.EqualTo(96.0f));
		Assert.That(roundTripped.ShadowMaps.DepthBias, Is.EqualTo(0.08f));
	}

	[Test]
	public void DdgiProbeUpdateFramesClampToAtLeastOne()
	{
		var config = new DiffuseGlobalIlluminationConfig
		{
			ProbeUpdateFrames = 0
		};

		Assert.That(DdgiUtilities.GetProbeUpdateFrames(config), Is.EqualTo(1));
		Assert.That(DdgiUtilities.GetProbeUpdateFrameIndex(5, 0), Is.EqualTo(0));
		Assert.That(DdgiUtilities.IsProbeActive(3, 0, 0, forceFullUpdate: false), Is.True);
		Assert.That(DdgiUtilities.GetActiveProbeCount(17, 0, 0, forceFullUpdate: false), Is.EqualTo(17));
	}

	[TestCase(0, DdgiUtilities.IrradianceTileInteriorSize, 1)]
	[TestCase(32, DdgiUtilities.IrradianceTileInteriorSize, 32)]
	[TestCase(1024, DdgiUtilities.IrradianceTileInteriorSize, 64)]
	[TestCase(1024, DdgiUtilities.FullVisibilityTileInteriorSize, 256)]
	public void DdgiRaySampleCountDoesNotExceedTemporaryTileCapacity(
		int requestedRayCount,
		int tileInteriorSize,
		int expectedRayCount)
	{
		Assert.That(
			DdgiUtilities.GetRaySampleCount(requestedRayCount, tileInteriorSize),
			Is.EqualTo(expectedRayCount));
	}

	[TestCase(1, DdgiUtilities.FullVisibilityTileInteriorSize, 2)]
	[TestCase(64, DdgiUtilities.FullVisibilityTileInteriorSize, 128)]
	[TestCase(256, DdgiUtilities.FullVisibilityTileInteriorSize, 320)]
	[TestCase(256, DdgiUtilities.HalfVisibilityTileInteriorSize, 128)]
	public void DdgiProbeTraceInvocationCountIncludesVisibilityAndIrradianceRays(
		int requestedRayCount,
		int visibilityTileInteriorSize,
		int expectedInvocationCount)
	{
		Assert.That(
			DdgiUtilities.GetProbeTraceInvocationCount(requestedRayCount, visibilityTileInteriorSize),
			Is.EqualTo(expectedInvocationCount));
	}

	[Test]
	public void DdgiRelocationTraceRequiresEnabledDdgiAndRelocation()
	{
		var config = new RenderConfig
		{
			DiffuseGlobalIllumination = new DiffuseGlobalIlluminationConfig
			{
				Enabled = true,
				Mode = DiffuseGlobalIlluminationMode.RayTracedDdgi,
				ProbeRelocationEnabled = false
			}
		};

		Assert.That(DdgiUtilities.IsRelocationTraceEnabled(config), Is.False);
		config.DiffuseGlobalIllumination = new DiffuseGlobalIlluminationConfig
		{
			Enabled = true,
			Mode = DiffuseGlobalIlluminationMode.RayTracedDdgi,
			ProbeRelocationEnabled = true
		};
		Assert.That(DdgiUtilities.IsRelocationTraceEnabled(config), Is.True);
		config.DiffuseGlobalIllumination = new DiffuseGlobalIlluminationConfig
		{
			Enabled = false,
			Mode = DiffuseGlobalIlluminationMode.RayTracedDdgi,
			ProbeRelocationEnabled = true
		};
		Assert.That(DdgiUtilities.IsRelocationTraceEnabled(config), Is.False);
	}

	[Test]
	public void DdgiProbeBatchingUpdatesEveryProbeOncePerCycle()
	{
		const int probeCount = 10;
		const int updateFrames = 4;
		var updateCounts = new int[probeCount];

		for (uint frameIndex = 0; frameIndex < updateFrames; frameIndex++)
		{
			var frameSlot = DdgiUtilities.GetProbeUpdateFrameIndex(frameIndex, updateFrames);
			var activeCount = 0;
			for (var probeIndex = 0; probeIndex < probeCount; probeIndex++)
			{
				if (DdgiUtilities.IsProbeActive(probeIndex, updateFrames, frameSlot, forceFullUpdate: false) == false)
				{
					continue;
				}

				updateCounts[probeIndex]++;
				activeCount++;
			}

			Assert.That(activeCount, Is.EqualTo(DdgiUtilities.GetActiveProbeCount(probeCount, updateFrames, frameSlot, forceFullUpdate: false)));
		}

		Assert.That(updateCounts, Is.All.EqualTo(1));
	}

	[Test]
	public void DdgiProbeBatchingForceFullUpdateMarksAllProbesActive()
	{
		const int probeCount = 10;
		const int updateFrames = 4;

		Assert.That(DdgiUtilities.GetActiveProbeCount(probeCount, updateFrames, 2, forceFullUpdate: true), Is.EqualTo(probeCount));
		for (var probeIndex = 0; probeIndex < probeCount; probeIndex++)
		{
			Assert.That(DdgiUtilities.IsProbeActive(probeIndex, updateFrames, 2, forceFullUpdate: true), Is.True);
		}
	}

	[Test]
	public void DdgiShCoefficientTexturesUseOneTexelPerProbe()
	{
		var shape = DdgiUtilities.GetGridShape(new DiffuseGlobalIlluminationConfig
		{
			ProbeCounts = new DdgiProbeCounts { X = 4, Y = 3, Z = 2 }
		});

		var size = DdgiUtilities.GetShCoefficientTextureSize(shape);

		Assert.That(DdgiUtilities.ShCoefficientCount, Is.EqualTo(4));
		Assert.That(size.X, Is.EqualTo(shape.AtlasColumns));
		Assert.That(size.Y, Is.EqualTo(shape.AtlasRows));
	}

	[Test]
	public void DdgiRuntimeOriginSnapsOnlyAfterCameraCrossesHalfSpacing()
	{
		var shape = new DdgiGridShape(4, 2, 4, 32, 6, 6);
		var anchor = new Vector3(1.0f, 2.0f, 3.0f);
		const float spacing = 2.0f;
		var initialCenter = anchor + new Vector3(3.0f, 1.0f, 3.0f);

		AssertVector3(
			DdgiUtilities.GetRuntimeOrigin(anchor, shape, spacing, initialCenter + new Vector3(0.99f, 0.0f, 0.0f)),
			anchor);
		AssertVector3(
			DdgiUtilities.GetRuntimeOrigin(anchor, shape, spacing, initialCenter + new Vector3(1.01f, 0.0f, 0.0f)),
			anchor + new Vector3(spacing, 0.0f, 0.0f));
	}

	[Test]
	public void DdgiRuntimeOriginSnapsOnPositiveNegativeAndMultipleAxes()
	{
		var shape = new DdgiGridShape(3, 3, 3, 27, 6, 5);
		var anchor = new Vector3(10.0f, -2.0f, 4.0f);
		const float spacing = 2.0f;
		var initialCenter = anchor + new Vector3(spacing);
		var camera = initialCenter + new Vector3(4.1f, -2.1f, 1.1f);

		var origin = DdgiUtilities.GetRuntimeOrigin(anchor, shape, spacing, camera);

		AssertVector3(origin, anchor + new Vector3(4.0f, 0.0f, 2.0f));
	}

	[Test]
	public void DdgiRuntimeOriginKeepsAuthoredVerticalAnchor()
	{
		var shape = new DdgiGridShape(40, 20, 40, 32000, 179, 179);
		var anchor = Vector3.Zero;
		const float spacing = 2.0f;
		var camera = new Vector3(39.0f, 1.5f, 39.0f);

		var origin = DdgiUtilities.GetRuntimeOrigin(anchor, shape, spacing, camera);

		Assert.That(origin.Y, Is.EqualTo(anchor.Y));
	}

	[Test]
	public void DdgiCircularStoragePreservesWorldProbeAcrossScroll()
	{
		var shape = new DdgiGridShape(4, 3, 5, 60, 8, 8);
		var previousOffset = new Int3(3, 1, 4);
		var scrollDelta = new Int3(1, -1, 2);
		var currentOffset = DdgiUtilities.AdvanceStorageOffset(previousOffset, scrollDelta, shape);
		var currentLogicalIndex = 1 + shape.CountX + shape.CountX * shape.CountY;
		var previousLogicalIndex = 2 + 3 * shape.CountX * shape.CountY;

		Assert.That(
			DdgiUtilities.GetPhysicalProbeIndex(currentLogicalIndex, currentOffset, shape),
			Is.EqualTo(DdgiUtilities.GetPhysicalProbeIndex(previousLogicalIndex, previousOffset, shape)));
	}

	[Test]
	public void DdgiCircularStorageWrapsNegativeOffsets()
	{
		var shape = new DdgiGridShape(4, 3, 2, 24, 5, 5);

		var offset = DdgiUtilities.AdvanceStorageOffset(
			new Int3(0, 0, 0),
			new Int3(-1, -4, -3),
			shape);

		Assert.That(offset, Is.EqualTo(new Int3(3, 2, 1)));
	}

	[Test]
	public void DdgiNewlyExposedProbeClassificationMatchesScrolledSlab()
	{
		var shape = new DdgiGridShape(4, 3, 2, 24, 5, 5);
		var delta = new Int3(1, 0, 0);

		Assert.That(DdgiUtilities.GetNewlyExposedProbeCount(delta, shape), Is.EqualTo(6));
		for (var probeIndex = 0; probeIndex < shape.ProbeCount; probeIndex++)
		{
			var coord = DdgiUtilities.GetLogicalProbeCoord(probeIndex, shape);
			Assert.That(DdgiUtilities.IsProbeNewlyExposed(probeIndex, delta, shape), Is.EqualTo(coord.X == 3));
		}
	}

	[Test]
	public void DdgiTeleportBeyondVolumeExposesEveryProbe()
	{
		var shape = new DdgiGridShape(4, 3, 2, 24, 5, 5);

		Assert.That(
			DdgiUtilities.GetNewlyExposedProbeCount(new Int3(-4, 0, 0), shape),
			Is.EqualTo(shape.ProbeCount));
	}

	[Test]
	public void DdgiActiveProbeCountIncludesExposedProbesWithoutDoubleCounting()
	{
		var shape = new DdgiGridShape(4, 2, 2, 16, 4, 4);

		var count = DdgiUtilities.GetActiveProbeCount(
			shape,
			probeUpdateFrames: 4,
			probeUpdateFrameIndex: 3,
			forceFullUpdate: false,
			scrollDelta: new Int3(1, 0, 0),
			historyValid: true);

		Assert.That(count, Is.EqualTo(4));
	}

	[Test]
	public void DdgiIrradianceEstimatorUsesPackedDirectionStatePerProbe()
	{
		var shape = DdgiUtilities.GetGridShape(new DiffuseGlobalIlluminationConfig
		{
			ProbeCounts = new DdgiProbeCounts { X = 8, Y = 8, Z = 8 }
		});

		Assert.That(DdgiUtilities.IrradianceEstimatorDirectionCount, Is.EqualTo(64));
		Assert.That(DdgiUtilities.IrradianceEstimatorStride, Is.EqualTo(16));
		Assert.That(
			DdgiUtilities.GetIrradianceEstimatorBufferSize(shape),
			Is.EqualTo((ulong)shape.ProbeCount * 64UL * 16UL));
	}

	[Test]
	public void RenderGraphRegistryMaterializesImportedBuffersAsGenericResources()
	{
		var registry = new RenderGraphResourceRegistry();
		var buffer = new TestBuffer(BufferUsage.Structured);
		var handle = registry.ImportBuffer(buffer, initialState: ResourceState.UnorderedAccess);

		Assert.That(registry.GetResource(handle), Is.SameAs(buffer));
		Assert.That(registry.GetResourceState(handle), Is.EqualTo(ResourceState.UnorderedAccess));
	}

	[TestCase(0.0f, 0.0f, 0.0f)]
	[TestCase(1.0f, 0.25f, 8.0f)]
	[TestCase(120.0f, 4.0f, 0.5f)]
	public void DdgiEstimatorPackingRoundTripsHdrValues(float r, float g, float b)
	{
		var value = new Vector3(r, g, b);
		var unpacked = DdgiUtilities.UnpackRgbe(DdgiUtilities.PackRgbe(value));
		var tolerance = MathF.Max(0.002f, MathF.Max(r, MathF.Max(g, b)) / 256.0f);

		Assert.That(unpacked.X, Is.EqualTo(r).Within(tolerance));
		Assert.That(unpacked.Y, Is.EqualTo(g).Within(tolerance));
		Assert.That(unpacked.Z, Is.EqualTo(b).Within(tolerance));

		var halfValues = new Vector2(0.03125f + r * 0.001f, 1.0f + g * 0.001f);
		var unpackedHalf = DdgiUtilities.UnpackHalf2(DdgiUtilities.PackHalf2(halfValues));
		Assert.That(unpackedHalf.X, Is.EqualTo(halfValues.X).Within(0.002f));
		Assert.That(unpackedHalf.Y, Is.EqualTo(halfValues.Y).Within(0.002f));
	}

	[Test]
	public void DdgiEstimatorLimitsEachScheduledObservation()
	{
		var state = new DdgiVarianceData(new Vector3(5), new Vector3(5), new Vector3(25));
		for (var update = 0; update < 128; update++)
		{
			var sample = new Vector3(update % 2 == 0 ? 0 : 10);
			var previous = state.Mean;
			state = DdgiUtilities.UpdateVarianceEstimator(sample, state, 0.2f);
			Assert.That((state.Mean - previous).Length(),
				Is.LessThanOrEqualTo((sample - previous).Length() * 0.10001f));
		}
		Assert.That(state.Mean.X, Is.EqualTo(5).Within(0.3f));
	}

	[Test]
	public void DdgiEstimatorClampsOneBrightIndirectOutlier()
	{
		var level = new Vector3(0.01f);
		var state = new DdgiVarianceData(level, level, Vector3.Zero);
		state = DdgiUtilities.UpdateVarianceEstimator(new Vector3(100), state, 0.2f);
		Assert.That(state.Mean.X, Is.LessThanOrEqualTo(0.011f));
	}

	[TestCase(0.0f)]
	[TestCase(0.01f)]
	public void DdgiEstimatorTracksSustainedLightingChange(float initialLevel)
	{
		var level = new Vector3(initialLevel);
		var state = new DdgiVarianceData(level, level, Vector3.Zero);
		for (var update = 0; update < 40; update++)
		{
			state = DdgiUtilities.UpdateVarianceEstimator(Vector3.One, state, 0.2f);
		}
		Assert.That(state.Mean.X, Is.GreaterThan(0.8f));
	}

	[Test]
	public void DdgiEstimatorPreservesNoiseEstimateInDimLighting()
	{
		var level = new Vector3(1e-5f);
		var state = new DdgiVarianceData(level, level, new Vector3(1e-10f));
		for (var update = 0; update < 32; update++)
		{
			var deviation = DdgiUtilities.UnpackRgbe(DdgiUtilities.PackRgbe(Vector3.SquareRoot(state.Variance)));
			state.Variance = deviation * deviation;
			Assert.That(state.Variance.X, Is.GreaterThan(0));
			state = DdgiUtilities.UpdateVarianceEstimator(new Vector3(update % 2 == 0 ? 0 : 2e-5f), state, 0.2f);
			state.Mean = DdgiUtilities.UnpackRgbe(DdgiUtilities.PackRgbe(state.Mean));
			state.ShortMean = DdgiUtilities.UnpackRgbe(DdgiUtilities.PackRgbe(state.ShortMean));
		}
	}

	[Test]
	public void DdgiEstimatorDarkensGraduallyAfterLightTurnsOff()
	{
		var state = new DdgiVarianceData(new Vector3(10), new Vector3(10), Vector3.Zero);
		state = DdgiUtilities.UpdateVarianceEstimator(Vector3.Zero, state, 0.2f);
		Assert.That(state.Mean.X, Is.InRange(9.0f, 9.9f));
		for (var update = 0; update < 52; update++)
		{
			state = DdgiUtilities.UpdateVarianceEstimator(Vector3.Zero, state, 0.2f);
		}
		Assert.That(state.Mean.X, Is.LessThan(0.2f));
	}

	[Test]
	public void DdgiEstimatorAveragesLongerWhileTheLightIsSteady()
	{
		// One in eight updates finds a sunlit patch, as when few of a probe's rays reach a small bright surface.
		var state = new DdgiVarianceData(Vector3.One, Vector3.One, new Vector3(7.0f));
		var lowest = float.MaxValue;
		var highest = 0.0f;
		for (var update = 0; update < 800; update++)
		{
			state = DdgiUtilities.UpdateVarianceEstimator(new Vector3(update % 8 == 0 ? 8.0f : 0.0f), state, 0.2f);
			if (update >= 400)
			{
				lowest = MathF.Min(lowest, state.Mean.X);
				highest = MathF.Max(highest, state.Mean.X);
			}
		}

		// At the full blend of a tenth, one bright update alone moves the mean by 0.7.
		Assert.That(highest - lowest, Is.LessThan(0.4f));
		Assert.That((highest + lowest) * 0.5f, Is.EqualTo(1.0f).Within(0.25f));
	}

	[Test]
	public void DdgiEstimatorAveragesItsFirstUpdatesAfterASeed()
	{
		// A probe seeded through a gap that later fills, as in the shader's seed path.
		var seed = new Vector3(10);
		var state = new DdgiVarianceData(seed, seed, Vector3.Zero, UpdateCount: 0);
		state = DdgiUtilities.UpdateVarianceEstimator(seed, state, 0.2f);

		Assert.That(state.UpdateCount, Is.EqualTo(1u));

		for (var update = 0; update < 3; update++)
		{
			state = DdgiUtilities.UpdateVarianceEstimator(Vector3.Zero, state, 0.2f);
		}

		// Weights 1 to 4 for the seed and three dark observations leave it a tenth, where a settled estimator would
		// still hold 0.9^3 of the seed.
		Assert.That(state.Mean.X, Is.EqualTo(1.0f).Within(1e-5f));
		Assert.That(state.UpdateCount, Is.EqualTo(4u));
	}

	[Test]
	public void DdgiWarmUpHistoryWeightReachesTheConfiguredHysteresis()
	{
		Assert.That(DdgiUtilities.GetWarmUpHistoryWeight(0.97f, 0), Is.EqualTo(1.0f / 3.0f));
		Assert.That(DdgiUtilities.GetWarmUpHistoryWeight(0.97f, 1), Is.EqualTo(1.0f / 3.0f));
		Assert.That(DdgiUtilities.GetWarmUpHistoryWeight(0.97f, 3), Is.EqualTo(0.6f));
		Assert.That(DdgiUtilities.GetWarmUpHistoryWeight(0.97f, DdgiUtilities.WarmUpUpdateLimit), Is.EqualTo(0.97f));
		Assert.That(
			DdgiUtilities.GetNextWarmUpUpdateCount(DdgiUtilities.WarmUpUpdateLimit),
			Is.EqualTo(DdgiUtilities.WarmUpUpdateLimit));
	}

	[TestCase(false, 100, RayTracingSceneRebuildReason.None, false)]
	[TestCase(true, 3, RayTracingSceneRebuildReason.Add, false)]
	[TestCase(true, 3, RayTracingSceneRebuildReason.Remove | RayTracingSceneRebuildReason.Capacity, false)]
	[TestCase(true, 0, RayTracingSceneRebuildReason.Bootstrap, false)]
	[TestCase(true, 3, RayTracingSceneRebuildReason.Transform, true)]
	[TestCase(true, 3, RayTracingSceneRebuildReason.None, true)]
	[TestCase(true, 16, RayTracingSceneRebuildReason.Add, true)]
	public void DdgiProbeVolumeIsSeededAgainWhenTheSceneChangesDuringItsFirstUpdateCycle(
		bool historyValid,
		int framesSinceSeed,
		RayTracingSceneRebuildReason topLevelRebuildReason,
		bool expected)
	{
		var canBlend = DdgiUtilities.CanBlendProbeHistory(
			historyValid,
			framesSinceSeed,
			probeUpdateFrames: 16,
			topLevelRebuildReason);

		Assert.That(canBlend, Is.EqualTo(expected));
	}

	[Test]
	public void DdgiEstimatorRecursiveBounceDecaysWithoutAReferenceTrigger()
	{
		var state = new DdgiVarianceData(new Vector3(10), new Vector3(10), Vector3.Zero);
		for (var update = 0; update < 128; update++)
		{
			var previous = state.Mean.X;
			state = DdgiUtilities.UpdateVarianceEstimator(state.Mean * 0.6f, state, 0.2f);
			state.Mean = DdgiUtilities.UnpackRgbe(DdgiUtilities.PackRgbe(state.Mean));
			Assert.That(state.Mean.X, Is.LessThan(previous));
		}
		Assert.That(state.Mean.X, Is.LessThan(0.06f));
	}

	[Test]
	public void DdgiL1ShReconstructsConstantRadianceForEveryNormal()
	{
		const int sampleCount = 4096;
		var radiance = new Vector3(1.5f, 0.75f, 0.25f);
		var sh = default(DdgiL1Sh);
		var solidAngle = 4.0f * MathF.PI / sampleCount;
		for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
		{
			sh += DdgiUtilities.ProjectRadiance(SphericalFibonacci(sampleIndex, sampleCount), radiance, solidAngle);
		}

		foreach (var normal in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(Vector3.One) })
		{
			var evaluated = DdgiUtilities.EvaluateSh(sh, normal);
			Assert.That(evaluated.X, Is.EqualTo(radiance.X).Within(0.002f));
			Assert.That(evaluated.Y, Is.EqualTo(radiance.Y).Within(0.002f));
			Assert.That(evaluated.Z, Is.EqualTo(radiance.Z).Within(0.002f));
		}
	}

	[Test]
	public void DdgiL1ShDirectionalCoefficientsFollowAxisAndEvaluateSmoothly()
	{
		var radiance = Vector3.One;
		var xSh = DdgiUtilities.ProjectRadiance(Vector3.UnitX, radiance, 1.0f);
		var ySh = DdgiUtilities.ProjectRadiance(Vector3.UnitY, radiance, 1.0f);
		var zSh = DdgiUtilities.ProjectRadiance(Vector3.UnitZ, radiance, 1.0f);

		Assert.That(xSh.Lx.X, Is.GreaterThan(0.0f));
		Assert.That(xSh.Ly, Is.EqualTo(Vector3.Zero));
		Assert.That(xSh.Lz, Is.EqualTo(Vector3.Zero));
		Assert.That(ySh.Ly.X, Is.GreaterThan(0.0f));
		Assert.That(ySh.Lx, Is.EqualTo(Vector3.Zero));
		Assert.That(ySh.Lz, Is.EqualTo(Vector3.Zero));
		Assert.That(zSh.Lz.X, Is.GreaterThan(0.0f));
		Assert.That(zSh.Lx, Is.EqualTo(Vector3.Zero));
		Assert.That(zSh.Ly, Is.EqualTo(Vector3.Zero));

		var facing = DdgiUtilities.EvaluateSh(xSh, Vector3.UnitX).X;
		var perpendicular = DdgiUtilities.EvaluateSh(xSh, Vector3.UnitY).X;
		var halfway = DdgiUtilities.EvaluateSh(xSh, Vector3.Normalize(Vector3.UnitX + Vector3.UnitY)).X;
		var opposite = DdgiUtilities.EvaluateSh(xSh, -Vector3.UnitX);
		Assert.That(halfway, Is.GreaterThan(perpendicular));
		Assert.That(halfway, Is.LessThan(facing));
		Assert.That(opposite.X, Is.GreaterThan(0.0f));
		Assert.That(opposite.Y, Is.GreaterThan(0.0f));
		Assert.That(opposite.Z, Is.GreaterThan(0.0f));
		Assert.That(opposite.X, Is.EqualTo(opposite.Y).Within(1e-6f));
		Assert.That(opposite.Y, Is.EqualTo(opposite.Z).Within(1e-6f));
	}

	[Test]
	public void DdgiShReconstructsLightFromOneSideWithoutLosingEnergy()
	{
		// Cosine-filtered light from a single direction, irradiance / PI = max(cos, 0), projected as the probes do.
		const int sampleCount = 4096;
		var sh = default(DdgiL1Sh);
		var solidAngle = 4.0f * MathF.PI / sampleCount;
		for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
		{
			var direction = SphericalFibonacci(sampleIndex, sampleCount);
			sh += DdgiUtilities.ProjectRadiance(direction, new Vector3(MathF.Max(direction.X, 0.0f)), solidAngle);
		}

		var average = 0.0f;
		for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
		{
			average += DdgiUtilities.EvaluateSh(sh, SphericalFibonacci(sampleIndex, sampleCount)).X / sampleCount;
		}

		// Evaluating the bands linearly gives 0.75 towards the light, and clamps to zero behind.
		Assert.That(DdgiUtilities.EvaluateSh(sh, Vector3.UnitX).X, Is.EqualTo(1.0f).Within(0.06f));
		Assert.That(DdgiUtilities.EvaluateSh(sh, -Vector3.UnitX).X, Is.InRange(0.0f, 0.02f));
		Assert.That(average, Is.EqualTo(0.25f).Within(0.005f));
	}

	[Test]
	public void DdgiRawRadianceFollowsDirectionalCoefficientAxis()
	{
		var sh = DdgiUtilities.ProjectRadiance(Vector3.UnitX, Vector3.One, 1.0f);

		var facing = DdgiUtilities.EvaluateSh(sh, Vector3.UnitX).X;
		var perpendicular = DdgiUtilities.EvaluateSh(sh, Vector3.UnitY).X;
		var opposite = DdgiUtilities.EvaluateSh(sh, -Vector3.UnitX).X;

		Assert.That(facing, Is.GreaterThan(perpendicular));
		Assert.That(perpendicular, Is.GreaterThan(opposite));
	}

	[Test]
	public void DdgiRawRadianceClampsDirectionalLobeBeforeItBecomesNegative()
	{
		var sh = new DdgiL1Sh(
			new Vector3(1.0f),
			Vector3.Zero,
			Vector3.Zero,
			new Vector3(100.0f));

		var opposite = DdgiUtilities.EvaluateSh(sh, -Vector3.UnitX);

		Assert.That(opposite.X, Is.GreaterThan(0.0f));
		Assert.That(opposite.Y, Is.GreaterThan(0.0f));
		Assert.That(opposite.Z, Is.GreaterThan(0.0f));
	}

	[Test]
	public void DdgiRoughSpecularBlendUsesRoughnessVolumeAndSampleValidity()
	{
		Assert.That(DdgiUtilities.GetRoughSpecularBlend(1.0f, 0.25f, true), Is.EqualTo(0.0f));
		Assert.That(DdgiUtilities.GetRoughSpecularBlend(1.0f, 0.6f, true), Is.EqualTo(1.0f));
		Assert.That(DdgiUtilities.GetRoughSpecularBlend(0.4f, 0.6f, true), Is.EqualTo(0.4f).Within(1e-6f));
		Assert.That(DdgiUtilities.GetRoughSpecularBlend(1.0f, 1.0f, false), Is.EqualTo(0.0f));
		Assert.That(DdgiUtilities.GetRoughSpecularBlend(0.0f, 1.0f, true), Is.EqualTo(0.0f));
	}

	[Test]
	public void DdgiVisibilityLobeNarrowsAsRaySetsAddUp()
	{
		var first = DdgiUtilities.GetVisibilityFilterExponent(64, historyUpdateCount: 0, tileInteriorSize: 16);
		var second = DdgiUtilities.GetVisibilityFilterExponent(64, historyUpdateCount: 1, tileInteriorSize: 16);
		var settled = DdgiUtilities.GetVisibilityFilterExponent(64, DdgiUtilities.WarmUpUpdateLimit, tileInteriorSize: 16);
		var settledHalf = DdgiUtilities.GetVisibilityFilterExponent(64, DdgiUtilities.WarmUpUpdateLimit, tileInteriorSize: 8);

		Assert.That(second, Is.GreaterThan(first));
		Assert.That(settled, Is.GreaterThan(second));
		Assert.That(settledHalf, Is.LessThan(settled));
		Assert.That(first, Is.GreaterThanOrEqualTo(8.0f));

		// Settled, a ray 30 degrees off a texel's direction no longer counts towards it.
		Assert.That(MathF.Pow(MathF.Cos(MathF.PI / 6.0f), settled), Is.LessThan(0.002f));
	}

	[Test]
	public void LightingDefaultsAndSettingsRoundTripThroughAssetJson()
	{
		var defaults = new RenderConfig().Lighting;
		Assert.That(defaults.DiffuseIndirectMultiplier, Is.EqualTo(1.0f));
		Assert.That(defaults.SpecularIndirectMultiplier, Is.EqualTo(1.0f));
		Assert.That(defaults.IndirectLightMinimum, Is.EqualTo(0.0f));

		var config = new RenderConfig
		{
			Lighting = new LightingConfig
			{
				DiffuseIndirectMultiplier = 0.4f,
				SpecularIndirectMultiplier = 1.6f,
				IndirectLightMinimum = 0.02f
			}
		};
		var roundTripped = JsonSerializer.Deserialize<RenderConfig>(
			JsonSerializer.Serialize(config, AssetJson.SerializerOptions),
			AssetJson.SerializerOptions)!;

		Assert.That(roundTripped.Lighting.DiffuseIndirectMultiplier, Is.EqualTo(0.4f));
		Assert.That(roundTripped.Lighting.SpecularIndirectMultiplier, Is.EqualTo(1.6f));
		Assert.That(roundTripped.Lighting.IndirectLightMinimum, Is.EqualTo(0.02f));
	}

	[Test]
	public void DdgiProbeWeightKeepsProbesThatSeeTheSurface()
	{
		Assert.That(DdgiUtilities.GetProbeWeight(1.0f, visibility: 1.0f), Is.EqualTo(1.0f));
		Assert.That(DdgiUtilities.GetProbeWeight(0.0f, visibility: 1.0f), Is.EqualTo(0.25f));
	}

	[Test]
	public void DdgiProbeWeightCrushesNearlyRejectedProbes()
	{
		// Sky-lit probes outside a wall are thousands of times brighter than a dark room inside it.
		const float outsideBrightness = 10000.0f;
		var behindSurface = DdgiUtilities.GetProbeWeight(-0.9f, visibility: 1.0f);
		var throughWall = DdgiUtilities.GetProbeWeight(0.0f, visibility: 0.01f);

		Assert.That(behindSurface * outsideBrightness, Is.LessThan(0.01f));
		Assert.That(throughWall * outsideBrightness, Is.LessThan(0.01f));
		Assert.That(throughWall, Is.GreaterThan(0.0f), "a corner every probe nearly rejects must still find the best one");
	}

	[Test]
	public void DdgiProbeSampleTrustKeepsSurfacesFacingTheRoom()
	{
		// On an open wall half of the probes stand in front of the surface and see it, and half stand behind it.
		var inFront = DdgiUtilities.GetProbeWeight(0.7f, visibility: 1.0f);
		var behind = DdgiUtilities.GetProbeWeight(-0.7f, visibility: 0.0f);
		var confidence = (inFront + behind) * 0.5f;

		Assert.That(DdgiUtilities.GetProbeSampleTrust(confidence), Is.EqualTo(1.0f));
	}

	[Test]
	public void DdgiProbeSampleTrustRejectsSurfacesFacingACloseWall()
	{
		// The back of a shelf: the room's probes stand behind the surface, the probes it faces are behind the wall.
		var roomSide = DdgiUtilities.GetProbeWeight(-0.7f, visibility: 0.0f);
		var throughWall = DdgiUtilities.GetProbeWeight(0.7f, visibility: 0.1f);
		var confidence = (roomSide + throughWall) * 0.5f;

		Assert.That(confidence, Is.GreaterThan(0.0f), "normalizing such a blend lights the gap at full strength");
		Assert.That(DdgiUtilities.GetProbeSampleTrust(confidence), Is.EqualTo(0.0f));
	}

	[Test]
	public void DdgiVisibilityMomentBlendRemovesBetweenPopulationVariance()
	{
		var allMoments = new Vector2(0.6f, 0.52f);
		var hitMoments = new Vector2(0.2f, 0.041f);
		Assert.That(DdgiUtilities.BlendVisibilityMoments(allMoments, hitMoments, 0.0f), Is.EqualTo(allMoments));
		var hitDominant = DdgiUtilities.BlendVisibilityMoments(allMoments, hitMoments, 1.0f);
		Assert.That(hitDominant.X, Is.EqualTo(hitMoments.X).Within(1e-6f));
		Assert.That(hitDominant.Y, Is.EqualTo(hitMoments.Y).Within(1e-6f));

		var mixed = DdgiUtilities.BlendVisibilityMoments(allMoments, hitMoments, 0.4f);
		var unclusteredVisibility = DdgiUtilities.EvaluateVisibility(allMoments.X, allMoments.Y, 0.4f);
		var clusteredVisibility = DdgiUtilities.EvaluateVisibility(mixed.X, mixed.Y, 0.4f);
		Assert.That(unclusteredVisibility, Is.EqualTo(1.0f));
		Assert.That(clusteredVisibility, Is.LessThan(0.5f));
	}

	[Test]
	public void DdgiOctahedralProjectionWeightsDistortedDirectionsBySolidAngle()
	{
		var centerWeight = DdgiUtilities.GetOctahedralSolidAngleWeight(Vector2.Zero);
		var diagonalWeight = DdgiUtilities.GetOctahedralSolidAngleWeight(new Vector2(0.5f, 0.5f));

		Assert.That(centerWeight, Is.EqualTo(1.0f).Within(1e-6f));
		Assert.That(diagonalWeight, Is.GreaterThan(centerWeight));
	}

	[Test]
	public void DdgiVisibilityStronglyRejectsSamplesBehindOccluders()
	{
		const float meanDistance = 0.25f;
		const float meanDistanceSquared = 0.065f;

		Assert.That(
			DdgiUtilities.EvaluateVisibility(meanDistance, meanDistanceSquared, 0.2f),
			Is.EqualTo(1.0f));
		Assert.That(
			DdgiUtilities.EvaluateVisibility(meanDistance, meanDistanceSquared, 0.5f),
			Is.LessThan(0.001f));
	}

	[Test]
	public void DdgiVisibilityRejectsNearReceiversBehindLowVarianceOccluders()
	{
		const float meanDistance = 0.25f;
		const float meanDistanceSquared = meanDistance * meanDistance;

		Assert.That(
			DdgiUtilities.EvaluateVisibility(meanDistance, meanDistanceSquared, 0.26f),
			Is.LessThan(0.001f));
	}

	[Test]
	public void DdgiDiffuseHitUsesLambertianDirectNormalization()
	{
		var shaded = DdgiUtilities.ShadeDiffuseHit(
			Vector3.One,
			new Vector3(MathF.PI),
			normalDotLight: 1.0f,
			visibility: 1.0f,
			previousDdgi: Vector3.Zero,
			emissive: Vector3.Zero,
			historyValid: false);

		AssertVector3(shaded, Vector3.One);
	}

	[Test]
	public void DdgiDiffuseHitPreservesWhiteSurfaceColorRatios()
	{
		var shaded = DdgiUtilities.ShadeDiffuseHit(
			Vector3.One,
			new Vector3(1.0f, 2.0f, 4.0f),
			normalDotLight: 1.0f,
			visibility: 1.0f,
			previousDdgi: Vector3.Zero,
			emissive: Vector3.Zero,
			historyValid: false);

		Assert.That(shaded.Y / shaded.X, Is.EqualTo(2.0f).Within(1e-6f));
		Assert.That(shaded.Z / shaded.X, Is.EqualTo(4.0f).Within(1e-6f));
	}

	[Test]
	public void DdgiDiffuseHitAlbedoTintsDirectAndRecursiveRadiance()
	{
		var shaded = DdgiUtilities.ShadeDiffuseHit(
			new Vector3(1.0f, 0.25f, 0.0f),
			new Vector3(MathF.PI),
			normalDotLight: 1.0f,
			visibility: 1.0f,
			previousDdgi: Vector3.One,
			emissive: Vector3.Zero,
			historyValid: true);

		var expectedX = 1.0f + DdgiUtilities.DefaultRecursiveBounceEnergy;
		Assert.That(shaded.X, Is.EqualTo(expectedX).Within(1e-6f));
		Assert.That(shaded.Y, Is.EqualTo(expectedX * 0.25f).Within(1e-6f));
		Assert.That(shaded.Z, Is.EqualTo(0.0f).Within(1e-6f));
	}

	[Test]
	public void DdgiDiffuseHitAddsEmissiveIndependentlyOfAlbedo()
	{
		var emissive = new Vector3(3.0f, 1.0f, 0.5f);
		var shaded = DdgiUtilities.ShadeDiffuseHit(
			Vector3.Zero,
			new Vector3(100.0f),
			normalDotLight: 1.0f,
			visibility: 1.0f,
			previousDdgi: new Vector3(100.0f),
			emissive,
			historyValid: true);

		AssertVector3(shaded, emissive);
	}

	[Test]
	public void DdgiDiffuseHitIgnoresRecursiveRadianceWithoutHistory()
	{
		var shaded = DdgiUtilities.ShadeDiffuseHit(
			Vector3.One,
			Vector3.Zero,
			normalDotLight: 0.0f,
			visibility: 0.0f,
			previousDdgi: new Vector3(10.0f),
			emissive: Vector3.Zero,
			historyValid: false);

		AssertVector3(shaded, Vector3.Zero);
	}

	[Test]
	public void DdgiDiffuseHitDoesNotNormalizeAlreadyConvolvedHistoryTwice()
	{
		var shaded = DdgiUtilities.ShadeDiffuseHit(
			Vector3.One,
			Vector3.Zero,
			normalDotLight: 0.0f,
			visibility: 0.0f,
			previousDdgi: Vector3.One,
			emissive: Vector3.Zero,
			historyValid: true);

		AssertVector3(shaded, new Vector3(DdgiUtilities.DefaultRecursiveBounceEnergy));
	}

	[Test]
	public void DdgiRecursiveBounceEnergyClampsToPhysicalRange()
	{
		Assert.That(
			DdgiUtilities.GetRecursiveBounceEnergy(new DiffuseGlobalIlluminationConfig
			{
				RecursiveBounceEnergy = -1.0f
			}),
			Is.EqualTo(0.0f));
		Assert.That(
			DdgiUtilities.GetRecursiveBounceEnergy(new DiffuseGlobalIlluminationConfig
			{
				RecursiveBounceEnergy = 2.0f
			}),
			Is.EqualTo(1.0f));
	}

	[Test]
	public void DdgiRelocationDirectionsAreDeterministicNormalizedAndBalanced()
	{
		var sum = Vector3.Zero;
		var directions = new HashSet<Vector3>();
		for (var index = 0; index < DdgiUtilities.RelocationRayCount; index++)
		{
			var first = DdgiUtilities.GetRelocationRayDirection(index);
			var second = DdgiUtilities.GetRelocationRayDirection(index);
			AssertVector3(first, second);
			Assert.That(first.Length(), Is.EqualTo(1.0f).Within(1e-5f));
			Assert.That(directions.Add(first), Is.True);
			sum += first;
		}

		Assert.That(sum.Length(), Is.LessThan(0.2f));
	}

	[Test]
	public void DdgiRelocationBackfaceThresholdIsStrict()
	{
		var hits = CreateRelocationMisses();
		for (var index = 0; index < 4; index++)
		{
			hits[index] = new DdgiRelocationHit(Vector3.UnitY, 0.1f, Backface: true);
		}

		var boundary = DdgiUtilities.SolveProbeRelocation(hits, 0.2f, 1.0f, 10.0f);
		hits[4] = new DdgiRelocationHit(Vector3.UnitY, 0.1f, Backface: true);
		var above = DdgiUtilities.SolveProbeRelocation(hits, 0.2f, 1.0f, 10.0f);

		Assert.That(boundary.State, Is.EqualTo(DdgiProbeState.Stable));
		Assert.That(above.State, Is.EqualTo(DdgiProbeState.Stable));
		Assert.That(above.Decision, Is.EqualTo(DdgiProbeRelocationDecision.BackfaceEscape));
	}

	[Test]
	public void DdgiRelocationEscapesClosestBackfaceImmediately()
	{
		var hits = CreateRelocationMisses();
		for (var index = 0; index < 5; index++)
		{
			hits[index] = new DdgiRelocationHit(Vector3.UnitY, index == 0 ? 0.1f : 0.4f, Backface: true);
		}

		var result = DdgiUtilities.SolveProbeRelocation(
			hits,
			keepDistance: 0.2f,
			maxRelocationDistance: 1.0f,
			maxRayDistance: 10.0f,
			previousOffset: new Vector3(0.1f, 0.0f, 0.0f));

		AssertVector3(result.Offset, new Vector3(0.1f, 0.2f, 0.0f));
		Assert.That(result.State, Is.EqualTo(DdgiProbeState.Stable));
	}

	[Test]
	public void DdgiRelocationPreservesEscapeWhenRelocatedPositionIsClear()
	{
		var hits = CreateRelocationMisses();
		for (var index = 0; index < 5; index++)
		{
			hits[index] = new DdgiRelocationHit(Vector3.UnitY, 0.1f, Backface: true);
		}

		var escaped = DdgiUtilities.SolveProbeRelocation(hits, 0.2f, 1.0f, 10.0f);
		var settled = DdgiUtilities.SolveProbeRelocation(
			CreateRelocationMisses(),
			keepDistance: 0.2f,
			maxRelocationDistance: 1.0f,
			maxRayDistance: 10.0f,
			previousOffset: escaped.Offset);

		AssertVector3(settled.Offset, escaped.Offset);
		Assert.That(settled.State, Is.EqualTo(DdgiProbeState.Stable));
		Assert.That(settled.Decision, Is.EqualTo(DdgiProbeRelocationDecision.None));
	}

	[Test]
	public void DdgiRelocationBacksAwayFromACloseSurfaceWithinItsRange()
	{
		// A probe 6 cm from a wall in an open room, on a grid of 1 m, which lets it move 45 cm.
		var hits = new[]
		{
			new DdgiRelocationHit(Vector3.UnitX, 0.06f),
			new DdgiRelocationHit(-Vector3.UnitX, 4.0f),
			new DdgiRelocationHit(Vector3.UnitY, 5.0f)
		};
		var result = DdgiUtilities.SolveProbeRelocation(
			hits,
			keepDistance: 0.25f,
			maxRelocationDistance: 0.45f,
			maxRayDistance: 10.0f);

		AssertVector3(result.Offset, new Vector3(-0.19f, 0.0f, 0.0f));
		Assert.That(result.State, Is.EqualTo(DdgiProbeState.Stable));
		Assert.That(result.Decision, Is.EqualTo(DdgiProbeRelocationDecision.FrontfaceSeparation));
	}

	[TestCase(0.05f)]
	[TestCase(0.1f)]
	[TestCase(0.15f)]
	[TestCase(0.22f)]
	public void DdgiRelocationSettlesInAGapTooNarrowForItsClearance(float startX)
	{
		// Two walls 30 cm apart, where keeping 25 cm from both is impossible.
		const float gapWidth = 0.3f;
		var offset = Vector3.Zero;
		var settledOffset = Vector3.Zero;
		for (var update = 0; update < 64; update++)
		{
			var x = startX + offset.X;
			var hits = CreateRelocationMisses();
			for (var ray = 0; ray < hits.Length; ray++)
			{
				var direction = DdgiUtilities.GetRelocationRayDirection(ray);
				var distance = direction.X > 0.0f ? (gapWidth - x) / direction.X : -x / direction.X;
				hits[ray] = new DdgiRelocationHit(direction, distance, Valid: distance < 10.0f);
			}

			offset = DdgiUtilities.SolveProbeRelocation(hits, 0.25f, 0.45f, 10.0f, offset).Offset;
			if (update == 16)
			{
				settledOffset = offset;
			}

			if (update > 16)
			{
				AssertVector3(offset, settledOffset);
			}
		}

		Assert.That(startX + offset.X, Is.InRange(0.1f, 0.2f));
	}

	[Test]
	public void DdgiRelocationStepsOffAWallSurfaceInsteadOfThroughIt()
	{
		// A probe exactly on the outer face of a 40 cm wall: open to one side, the wall's far face on the other.
		var hits = CreateRelocationMisses();
		for (var ray = 0; ray < hits.Length; ray++)
		{
			var direction = DdgiUtilities.GetRelocationRayDirection(ray);
			hits[ray] = direction.X > 0.0f
				? new DdgiRelocationHit(direction, 0.4f / direction.X, Backface: true)
				: new DdgiRelocationHit(direction, 10.0f, Valid: false);
		}

		var result = DdgiUtilities.SolveProbeRelocation(
			hits,
			keepDistance: 0.25f,
			maxRelocationDistance: 0.45f,
			maxRayDistance: 10.0f);

		Assert.That(result.Offset.X, Is.LessThan(-0.2f));
		Assert.That(result.State, Is.EqualTo(DdgiProbeState.Stable));
	}

	[Test]
	public void DdgiProbeKeepsItsViewBiasClearOfSurfaces()
	{
		var raised = DdgiUtilities.GetProbeMinFrontfaceDistance(new DiffuseGlobalIlluminationConfig
		{
			ProbeSpacing = 1.0f,
			ViewBias = 0.1f,
			ProbeMinFrontfaceDistance = 0.1f
		});
		var configured = DdgiUtilities.GetProbeMinFrontfaceDistance(new DiffuseGlobalIlluminationConfig
		{
			ProbeSpacing = 1.0f,
			ViewBias = 0.1f,
			ProbeMinFrontfaceDistance = 0.4f
		});

		Assert.That(raised, Is.EqualTo(0.25f).Within(1e-6f));
		Assert.That(configured, Is.EqualTo(0.4f));
	}

	[Test]
	public void DdgiRelocationBackfaceEscapeIncludesHalfFrontfaceMargin()
	{
		var hits = CreateRelocationMisses();
		for (var index = 0; index < 5; index++)
		{
			hits[index] = new DdgiRelocationHit(Vector3.UnitY, 0.1f, Backface: true);
		}

		var withoutHint = DdgiUtilities.SolveProbeRelocation(
			hits,
			keepDistance: 0.0f,
			maxRelocationDistance: 2.0f,
			maxRayDistance: 10.0f);
		var withHint = DdgiUtilities.SolveProbeRelocation(
			hits,
			keepDistance: 1.0f,
			maxRelocationDistance: 2.0f,
			maxRayDistance: 10.0f);

		AssertVector3(withoutHint.Offset, new Vector3(0.0f, 0.1f, 0.0f));
		AssertVector3(withHint.Offset, new Vector3(0.0f, 0.6f, 0.0f));
	}

	[Test]
	public void DdgiRelocationStableProbeAppliesFrontfaceHintWithoutBlocking()
	{
		var previousOffset = new Vector3(0.4f, 0.2f, -0.1f);
		var result = DdgiUtilities.SolveProbeRelocation(
			[
				new DdgiRelocationHit(Vector3.UnitX, 0.01f),
				new DdgiRelocationHit(-Vector3.UnitX, 1.0f)
			],
			keepDistance: 0.5f,
			maxRelocationDistance: 1.0f,
			maxRayDistance: 10.0f,
			previousOffset: previousOffset);

		AssertVector3(result.Offset, previousOffset - Vector3.UnitX * 0.49f);
		Assert.That(result.State, Is.EqualTo(DdgiProbeState.Stable));
		Assert.That(result.Decision, Is.EqualTo(DdgiProbeRelocationDecision.FrontfaceSeparation));
	}

	[Test]
	public void DdgiRelocationRepeatedStableRevalidationPreservesClearOffset()
	{
		var originalOffset = new Vector3(0.4f, -0.2f, 0.1f);
		var offset = originalOffset;
		for (var revalidation = 0; revalidation < 64; revalidation++)
		{
			var result = DdgiUtilities.SolveProbeRelocation(
				CreateRelocationMisses(),
				keepDistance: 0.2f,
				maxRelocationDistance: 1.0f,
				maxRayDistance: 10.0f,
				previousOffset: offset);

			offset = result.Offset;
			Assert.That(result.State, Is.EqualTo(DdgiProbeState.Stable));
			Assert.That(
				result.Decision,
				Is.EqualTo(DdgiProbeRelocationDecision.None));
		}

		AssertVector3(offset, originalOffset);
	}

	[Test]
	public void DdgiRelocationSettlesOutsideStaticWallWithoutReturningIntoIt()
	{
		var latticePosition = new Vector3(-0.05f, 0.0f, 0.0f);
		var offset = Vector3.Zero;
		var settledOffset = Vector3.Zero;
		for (var update = 0; update < 128; update++)
		{
			var position = latticePosition + offset;
			var hits = CreateRelocationMisses();
			for (var ray = 0; ray < hits.Length; ray++)
			{
				var direction = DdgiUtilities.GetRelocationRayDirection(ray);
				var distance = -position.X / direction.X;
				if (distance > 0.001f && distance < 10.0f)
					hits[ray] = new DdgiRelocationHit(direction, distance, Backface: direction.X > 0.0f);
			}
			var result = DdgiUtilities.SolveProbeRelocation(hits, 0.2f, 1.35f, 10.0f, offset);
			offset = result.Offset;
			if (update == 63) settledOffset = offset;
			if (update > 63) AssertVector3(offset, settledOffset);
		}
		Assert.That((latticePosition + offset).X, Is.GreaterThan(0.0f));
	}

	[Test]
	public void DdgiRelocationIgnoresSubQuantizationFrontfaceCorrection()
	{
		var hits = CreateRelocationMisses();
		hits[0] = new DdgiRelocationHit(Vector3.UnitX, 0.199f);
		var previousOffset = new Vector3(1.5f, 0.0f, 0.0f);

		var result = DdgiUtilities.SolveProbeRelocation(
			hits,
			keepDistance: 0.2f,
			maxRelocationDistance: 2.0f,
			maxRayDistance: 10.0f,
			previousOffset: previousOffset);

		AssertVector3(result.Offset, previousOffset);
		Assert.That(result.State, Is.EqualTo(DdgiProbeState.Stable));
		Assert.That(result.Decision, Is.EqualTo(DdgiProbeRelocationDecision.None));
	}

	[Test]
	public void DdgiBackfaceHitHelperClassifiesRayBehindSurfaceNormal()
	{
		Assert.That(DdgiUtilities.IsBackfaceHit(Vector3.UnitY, Vector3.UnitY), Is.True);
		Assert.That(DdgiUtilities.IsBackfaceHit(Vector3.UnitY, -Vector3.UnitY), Is.False);
	}

	[Test]
	public void DdgiRelocationFrontfaceHintDoesNotBlockWithoutClearance()
	{
		var result = DdgiUtilities.SolveProbeRelocation(
			[
				new DdgiRelocationHit(Vector3.UnitX, 0.05f),
				new DdgiRelocationHit(-Vector3.UnitX, 0.2f)
			],
			keepDistance: 0.2f,
			maxRelocationDistance: 1.0f,
			maxRayDistance: 0.2f);

		AssertVector3(result.Offset, -Vector3.UnitX * 0.075f);
		Assert.That(result.State, Is.EqualTo(DdgiProbeState.Stable));
		Assert.That(result.Decision, Is.EqualTo(DdgiProbeRelocationDecision.FrontfaceSeparation));
	}

	[Test]
	public void DdgiRelocationUsesRadialDistanceLimit()
	{
		var clamped = DdgiUtilities.ClampProbeRelocationOffset(new Vector3(1.0f, 1.0f, 1.0f), 0.25f);

		Assert.That(clamped.Length(), Is.EqualTo(0.25f).Within(1e-6f));
		AssertVector3(Vector3.Normalize(clamped), Vector3.Normalize(Vector3.One));
	}

	[Test]
	public void DdgiRelocationTurnsOffAProbeThatCannotLeaveGeometry()
	{
		var hits = CreateRelocationMisses();
		for (var index = 0; index < 5; index++)
		{
			hits[index] = new DdgiRelocationHit(Vector3.UnitX, 0.1f, Backface: true);
		}

		var result = DdgiUtilities.SolveProbeRelocation(
			hits,
			keepDistance: 0.2f,
			maxRelocationDistance: 0.5f,
			maxRayDistance: 10.0f,
			previousOffset: new Vector3(0.5f, 0.0f, 0.0f));

		AssertVector3(result.Offset, new Vector3(0.5f, 0.0f, 0.0f));
		Assert.That(result.State, Is.EqualTo(DdgiProbeState.InsideGeometry));
	}

	[Test]
	public void DdgiRelocationEscapesFloorThenWallWithinTwoIterations()
	{
		var floorHits = CreateRelocationMisses();
		var wallHits = CreateRelocationMisses();
		for (var index = 0; index < 5; index++)
		{
			floorHits[index] = new DdgiRelocationHit(Vector3.UnitY, 0.1f, Backface: true);
			wallHits[index] = new DdgiRelocationHit(Vector3.UnitX, 0.15f, Backface: true);
		}

		var floorResult = DdgiUtilities.SolveProbeRelocation(floorHits, 0.2f, 2.0f, 10.0f);
		var wallResult = DdgiUtilities.SolveProbeRelocation(
			wallHits,
			0.2f,
			2.0f,
			10.0f,
			floorResult.Offset);

		Assert.That(floorResult.Offset.Y, Is.GreaterThan(0.0f));
		Assert.That(wallResult.Offset.Y, Is.EqualTo(floorResult.Offset.Y).Within(1e-6f));
		Assert.That(wallResult.Offset.X, Is.GreaterThan(0.0f));
	}

	[Test]
	public void DdgiRelocationSchedulingUsesHistoryAndFrameSchedule()
	{
		Assert.That(
			DdgiUtilities.IsProbeRelocationUpdateActive(
				enabled: true, hasHistory: true, scheduled: false),
			Is.False);
		Assert.That(
			DdgiUtilities.IsProbeRelocationUpdateActive(
				enabled: true, hasHistory: true, scheduled: true),
			Is.True);
		Assert.That(DdgiUtilities.CanProbeContribute(DdgiProbeState.Stable, enabled: true), Is.True);
		Assert.That(DdgiUtilities.CanProbeContribute(DdgiProbeState.Disabled, enabled: true), Is.False);
		Assert.That(DdgiUtilities.CanProbeContribute(DdgiProbeState.InsideGeometry, enabled: true), Is.False);
	}

	[Test]
	public void DdgiRelocationUsesSinglePass()
	{
		Assert.That(DdgiUtilities.RelocationIterationCount, Is.EqualTo(1));
	}

	[Test]
	public void DdgiRelocationDistanceFactorClampsToSafeGridLimit()
	{
		var distance = DdgiUtilities.GetProbeMaxRelocationDistance(new DiffuseGlobalIlluminationConfig
		{
			ProbeSpacing = 2.0f,
			ProbeMaxRelocationDistanceFactor = 1.0f
		});

		Assert.That(distance, Is.EqualTo(0.9f));
	}

	[Test]
	public void DdgiRelocationDistanceFactorClampsAboveSafeGridLimit()
	{
		var distance = DdgiUtilities.GetProbeMaxRelocationDistance(new DiffuseGlobalIlluminationConfig
		{
			ProbeSpacing = 2.0f,
			ProbeMaxRelocationDistanceFactor = 4.0f
		});

		Assert.That(distance, Is.EqualTo(0.9f));
	}

	[Test]
	public void DdgiRelocationInactiveProbePreservesPreviousOffset()
	{
		var previous = new Vector3(0.2f, -0.1f, 0.05f);
		var updated = DdgiUtilities.UpdateProbeRelocation(
			previous,
			new Vector3(-0.9f),
			maxRelocationDistance: 0.9f,
			active: false);

		Assert.That(updated, Is.EqualTo(previous));
	}

	[Test]
	public void RenderPipeline_DdgiProbeDebugToggleInjectsSpherePrimitives()
	{
		var config = new RenderConfig
		{
			DiffuseGlobalIllumination = new DiffuseGlobalIlluminationConfig
			{
				Enabled = true,
				Mode = DiffuseGlobalIlluminationMode.RayTracedDdgi,
				ProbeCounts = new DdgiProbeCounts { X = 2, Y = 1, Z = 2 },
				ProbeSpacing = 3.0f,
				DebugProbeSpheres = true,
				DebugProbeSphereRadius = 0.25f
			}
		};
		var database = new GpuDrawDatabase();
		var meshFactory = new DebugPrimitiveMeshFactory();
		var cameraPosition = new Vector3(4.6f, 0.0f, 1.5f);

		database.BeginSync();
		RenderPipeline.CollectDdgiProbeDebugPrimitives(config, cameraPosition, database, meshFactory);
		database.EndSync();

		var entries = new List<GpuDrawEntry>();
		database.CollectDrawEntries(entries);

		Assert.That(entries, Has.Count.EqualTo(4));
		Assert.That(entries.Select(entry => entry.DrawKind), Is.All.EqualTo(GpuDrawKind.DebugPrimitive));
		Assert.That(entries.Select(entry => entry.Material.AlphaMode), Is.All.EqualTo(AlphaMode.AlphaBlend));
		Assert.That(entries.Select(entry => entry.Material.Color), Is.All.EqualTo(ColorRGBA.White));
		Assert.That(
			entries.Select(entry => entry.TerrainInstanceData.ChunkOriginSize.X),
			Is.EquivalentTo(new[] { 0.0f, 1.0f, 2.0f, 3.0f }));
		Assert.That(
			entries.Select(entry => entry.TerrainInstanceData.ChunkOriginSize.Y),
			Is.All.EqualTo(1.0f));
		Assert.That(entries.Select(entry => entry.World.M11), Is.All.EqualTo(0.5f).Within(0.0001f));
		Assert.That(entries.Select(entry => entry.World.M41).Distinct(), Is.EquivalentTo(new[] { 3.0f, 6.0f }));
		Assert.That(entries.Select(entry => entry.World.M43).Distinct(), Is.EquivalentTo(new[] { 0.0f, 3.0f }));
	}

	[Test]
	public void RecordUpdate_BootstrapBuildsOpaqueMeshAndTerrainSceneAndReportsSkippedDraws()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Terrain ray tracing BLAS tests only run on macOS.");
		}

		var database = new GpuDrawDatabase();
		var opaqueMesh = CreateTestMesh();
		var alphaMesh = CreateTestMesh();
		var terrainMesh = CreateTestMesh();
		var opaqueMaterial = new Material("opaque");
		var alphaMaterial = new Material("alpha") { AlphaMode = AlphaMode.AlphaBlend };
		var terrainMaterial = new Material("__terrain__");
		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), opaqueMesh, opaqueMaterial, Matrix4x4.Identity);
		database.TouchMesh(new Entity(2, 1), alphaMesh, alphaMaterial, Matrix4x4.Identity);
		database.TouchTerrainChunk(
			new Entity(3, 1),
			0,
			terrainMesh,
			terrainMaterial,
			terrainMesh.BoundingSphere,
			CreateTerrainInstanceData(),
			CreateTerrainSurface(),
			Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));

		resources.RecordUpdate(context, new TestRenderer(new TestDevice()), updates);

		Assert.That(resources.LastStats.BottomLevelAccelerationStructureCount, Is.EqualTo(2));
		Assert.That(resources.LastStats.TopLevelInstanceCount, Is.EqualTo(2));
		Assert.That(resources.LastStats.PendingBottomLevelBuildCount, Is.EqualTo(2));
		Assert.That(resources.LastStats.TopLevelRebuildCount, Is.EqualTo(1));
		Assert.That(resources.LastStats.TopLevelRebuildReason, Is.EqualTo(RayTracingSceneRebuildReason.Bootstrap));
		Assert.That(resources.LastStats.SkippedTerrainCount, Is.EqualTo(0));
		Assert.That(resources.LastStats.SkippedTransparentCount, Is.EqualTo(1));
		Assert.That(resources.LastStats.SidecarHitShadingAvailable, Is.True);
		Assert.That(resources.InstanceIndexToInstanceHandleBuffer, Is.Not.Null);
		Assert.That(commandList.BottomLevelBuildCount, Is.EqualTo(2));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(1));
		var terrainBuild = commandList.BottomLevelBuilds.Single(build =>
			(build.Descriptor.VertexBuffer.Descriptor.Usage & BufferUsage.Structured) != 0);
		Assert.That(terrainBuild.Descriptor.VertexStrideBytes, Is.EqualTo(12));
		Assert.That(terrainBuild.Descriptor.VertexCount, Is.EqualTo(17 * 17));

		// Terrain vertices are sub-allocated from pooled pages, so the chunk's slot only has to fit inside its page.
		var vertexBytes = (ulong)terrainBuild.Descriptor.VertexCount * terrainBuild.Descriptor.VertexStrideBytes;
		Assert.That(terrainBuild.Descriptor.VertexBufferOffsetBytes % 256UL, Is.EqualTo(0UL));
		Assert.That(
			terrainBuild.Descriptor.VertexBufferOffsetBytes + vertexBytes,
			Is.LessThanOrEqualTo(terrainBuild.Descriptor.VertexBuffer.Descriptor.SizeInBytes));
	}

	[Test]
	public void RecordUpdate_MaterialOnlyUpdateDoesNotRebuildTlas()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var materialA = new Material("a");
		var materialB = new Material("b");
		var entity = new Entity(1, 1);
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());

		database.BeginSync();
		database.TouchMesh(entity, mesh, materialA, Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		Assert.That(commandList.TopLevelInstances.Single().Mask, Is.EqualTo(0x02u));
		database.ConsumeUpdates(updates);

		database.BeginSync();
		database.TouchMesh(entity, mesh, materialB, Matrix4x4.Identity);
		database.EndSync();
		database.CopyUpdates(updates);
		commandList.ResetCounts();

		resources.RecordUpdate(context, renderer, updates);

		Assert.That(resources.LastStats.TopLevelRebuildCount, Is.EqualTo(0));
		Assert.That(resources.LastStats.TopLevelRebuildReason, Is.EqualTo(RayTracingSceneRebuildReason.None));
		Assert.That(commandList.BottomLevelBuildCount, Is.EqualTo(0));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(0));
	}

	[Test]
	public void RecordUpdate_AddReplayedByTheOtherSnapshotDoesNotRebuildTlas()
	{
		// Frame snapshots rotate, each with its own draw database, so a mesh that comes into the world is reported
		// as an Add by one snapshot and then again by the other. The second report changes nothing.
		var snapshotA = new GpuDrawDatabase();
		var snapshotB = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("opaque");
		var entity = new Entity(1, 1);
		var world = Matrix4x4.CreateTranslation(3, 0, 5);
		var commandList = new TestCommandList();
		var renderer = new TestRenderer(new TestDevice());
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var updates = new List<GpuDrawUpdate>();
		resources.RecordUpdate(CreateContext(snapshotA, commandList), renderer, updates);

		snapshotA.BeginSync();
		snapshotA.TouchMesh(entity, mesh, material, world);
		snapshotA.EndSync();
		snapshotA.CopyUpdates(updates);
		resources.RecordUpdate(CreateContext(snapshotA, commandList), renderer, updates);
		Assert.That(resources.LastStats.TopLevelRebuildCount, Is.EqualTo(1));

		snapshotB.BeginSync();
		snapshotB.TouchMesh(entity, mesh, material, world);
		snapshotB.EndSync();
		snapshotB.CopyUpdates(updates);
		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Add }));
		commandList.ResetCounts();

		resources.RecordUpdate(CreateContext(snapshotB, commandList), renderer, updates);

		Assert.That(resources.LastStats.TopLevelRebuildCount, Is.EqualTo(0));
		Assert.That(resources.LastStats.TopLevelInstanceCount, Is.EqualTo(1));
		Assert.That(commandList.BottomLevelBuildCount, Is.EqualTo(0));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(0));
	}

	[Test]
	public void RecordUpdate_AlphaTestedMeshIsNonOpaqueOnItsOwnMaskBits()
	{
		var database = new GpuDrawDatabase();
		var opaqueMaterial = new Material("opaque");
		var alphaTestedMaterial = new Material("leaves") { AlphaMode = AlphaMode.AlphaTest };
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));

		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), CreateTestMesh(), opaqueMaterial, Matrix4x4.Identity);
		database.TouchMesh(new Entity(2, 1), CreateTestMesh(), alphaTestedMaterial, Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);

		resources.RecordUpdate(context, new TestRenderer(new TestDevice()), updates);

		Assert.That(resources.LastStats.TopLevelInstanceCount, Is.EqualTo(2));
		Assert.That(resources.LastStats.SkippedTransparentCount, Is.EqualTo(0));
		var opaqueInstance = commandList.TopLevelInstances.Single(instance => instance.Opaque);
		var alphaTestedInstance = commandList.TopLevelInstances.Single(instance => instance.Opaque == false);
		Assert.That(opaqueInstance.Mask, Is.EqualTo(0x02u));
		Assert.That(alphaTestedInstance.Mask, Is.EqualTo(0x08u));
	}

	[Test]
	public void RecordUpdate_MaterialUpdateThatChangesAlphaTestingRebuildsTlas()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var opaqueMaterial = new Material("opaque");
		var alphaTestedMaterial = new Material("leaves") { AlphaMode = AlphaMode.AlphaTest };
		var entity = new Entity(1, 1);
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());

		database.BeginSync();
		database.TouchMesh(entity, mesh, opaqueMaterial, Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		Assert.That(commandList.TopLevelInstances.Single().Opaque, Is.True);
		database.ConsumeUpdates(updates);

		database.BeginSync();
		database.TouchMesh(entity, mesh, alphaTestedMaterial, Matrix4x4.Identity);
		database.EndSync();
		database.CopyUpdates(updates);
		commandList.ResetCounts();

		resources.RecordUpdate(context, renderer, updates);

		Assert.That(resources.LastStats.TopLevelRebuildCount, Is.EqualTo(1));
		Assert.That(commandList.TopLevelInstances.Single().Opaque, Is.False);
		Assert.That(commandList.TopLevelInstances.Single().Mask, Is.EqualTo(0x08u));
	}

	[Test]
	public void RecordUpdate_MaterialUpdateToAlphaBlendRemovesInstance()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var alphaTestedMaterial = new Material("leaves") { AlphaMode = AlphaMode.AlphaTest };
		var alphaBlendedMaterial = new Material("glass") { AlphaMode = AlphaMode.AlphaBlend };
		var entity = new Entity(1, 1);
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());

		database.BeginSync();
		database.TouchMesh(entity, mesh, alphaTestedMaterial, Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		Assert.That(resources.LastStats.TopLevelInstanceCount, Is.EqualTo(1));
		database.ConsumeUpdates(updates);

		database.BeginSync();
		database.TouchMesh(entity, mesh, alphaBlendedMaterial, Matrix4x4.Identity);
		database.EndSync();
		database.CopyUpdates(updates);

		resources.RecordUpdate(context, renderer, updates);

		Assert.That(resources.LastStats.TopLevelInstanceCount, Is.EqualTo(0));
		Assert.That(resources.LastStats.TopLevelRebuildReason & RayTracingSceneRebuildReason.Remove, Is.Not.EqualTo(RayTracingSceneRebuildReason.None));
	}

	[Test]
	public void RecordUpdate_TerrainGeometryRevisionRebuildsBlasAndTlas()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Terrain ray tracing BLAS tests only run on macOS.");
		}

		var database = new GpuDrawDatabase();
		var terrainMesh = CreateTestMesh();
		var terrainMaterial = new Material("__terrain__");
		var entity = new Entity(1, 1);
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());
		var instanceData = CreateTerrainInstanceData();
		var surface = CreateTerrainSurface();

		database.BeginSync();
		database.TouchTerrainChunk(
			entity,
			0,
			terrainMesh,
			terrainMaterial,
			terrainMesh.BoundingSphere,
			instanceData,
			surface,
			new TerrainRayTracingChunkData(0, 16, 1, instanceData.ChunkOriginSize, instanceData.HeightmapUvScaleOffset),
			Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		database.ConsumeUpdates(updates);

		database.BeginSync();
		database.TouchTerrainChunk(
			entity,
			0,
			terrainMesh,
			terrainMaterial,
			terrainMesh.BoundingSphere,
			instanceData,
			surface,
			new TerrainRayTracingChunkData(0, 16, 2, instanceData.ChunkOriginSize, instanceData.HeightmapUvScaleOffset),
			Matrix4x4.Identity);
		database.EndSync();
		database.CopyUpdates(updates);
		commandList.ResetCounts();

		resources.RecordUpdate(context, renderer, updates);

		// The TLAS holds the chunk's bounds and, once the structure is compacted, the address a rebuild moves it from.
		Assert.That(resources.LastStats.PendingBottomLevelBuildCount, Is.EqualTo(1));
		Assert.That(resources.LastStats.TopLevelRebuildCount, Is.EqualTo(1));
		Assert.That(commandList.BottomLevelBuildCount, Is.EqualTo(1));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(1));
	}

	[Test]
	public void RecordUpdate_CompactsStaticMeshStructureOnceItsBuildHasFinished()
	{
		var database = new GpuDrawDatabase();
		var material = new Material("opaque");
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());
		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), CreateTestMesh(), material, Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		database.ConsumeUpdates(updates);
		var structure = (TestBottomLevelAccelerationStructure)commandList.BottomLevelBuilds.Single();
		Assert.That(structure.Descriptor.AllowCompaction, Is.True);
		Assert.That(commandList.Compactions, Is.Empty);

		// The build has not finished on the GPU yet.
		structure.CompactionState = AccelerationStructureCompactionState.Pending;
		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());
		Assert.That(commandList.Compactions, Is.Empty);
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(0));

		structure.MakeReady(4096);
		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());
		Assert.That(commandList.Compactions, Is.EqualTo(new[] { structure }));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(1), "The structure moved, so the TLAS is built again.");
		Assert.That(commandList.TopLevelInstances.Single().AccelerationStructure, Is.SameAs(structure));

		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());
		Assert.That(commandList.Compactions, Is.Empty);
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(0));
	}

	[Test]
	public void RecordUpdate_DoesNotCompactSkinnedMeshStructures()
	{
		var database = new GpuDrawDatabase();
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());
		var skinnedMesh = new Mesh(
			[
				new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(1.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(0.0f, 1.0f, 0.0f, 1.0f)
			],
			[0u, 1u, 2u],
			boneIndices: new uint[3 * Mesh.InfluencesPerVertex],
			boneWeights: Enumerable.Repeat(0.25f, 3 * Mesh.InfluencesPerVertex).ToArray());
		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), skinnedMesh, new Material("opaque"), Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);

		resources.RecordUpdate(context, renderer, updates);

		Assert.That(commandList.BottomLevelBuilds.Single().Descriptor.AllowCompaction, Is.False);
	}

	[Test]
	public void RecordUpdate_RefitsDeformedSkinnedStructureAfterItsFirstBuild()
	{
		var database = new GpuDrawDatabase();
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var device = new TestDevice();
		var renderer = new TestRenderer(device);
		var skinnedMesh = new Mesh(
			[
				new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(1.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(0.0f, 1.0f, 0.0f, 1.0f)
			],
			[0u, 1u, 2u],
			boneIndices: new uint[3 * Mesh.InfluencesPerVertex],
			boneWeights: Enumerable.Repeat(0.25f, 3 * Mesh.InfluencesPerVertex).ToArray());
		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), skinnedMesh, new Material("opaque"), Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);

		// A deformation queued before the structure's first build is the build.
		resources.QueueSkinnedInstanceUpdate(skinnedMesh, device);
		resources.RecordUpdate(context, renderer, updates);
		var structure = commandList.BottomLevelBuilds.Single();
		Assert.That(structure.Descriptor.AllowUpdate, Is.True);
		Assert.That(commandList.Refits, Is.Empty);

		commandList.ResetCounts();
		resources.QueueSkinnedInstanceUpdate(skinnedMesh, device);
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());

		Assert.That(commandList.BottomLevelBuilds, Is.Empty);
		Assert.That(commandList.Refits, Is.EqualTo(new[] { structure }));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(1), "The TLAS holds the refitted structure's bounds.");

		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());
		Assert.That(commandList.Refits, Is.Empty, "A frame without deformation leaves the structure alone.");
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(0));
	}

	[Test]
	public void RecordUpdate_DoesNotCompactStructureOfRemovedInstance()
	{
		var database = new GpuDrawDatabase();
		var entity = new Entity(1, 1);
		var mesh = CreateTestMesh();
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());
		database.BeginSync();
		database.TouchMesh(entity, mesh, new Material("opaque"), Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		database.ConsumeUpdates(updates);
		var structure = (TestBottomLevelAccelerationStructure)commandList.BottomLevelBuilds.Single();

		database.BeginSync();
		database.EndSync();
		database.CopyUpdates(updates);
		structure.MakeReady(4096);
		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, updates);

		Assert.That(resources.LastStats.TopLevelInstanceCount, Is.EqualTo(0));
		Assert.That(structure.IsDisposed, Is.False, "Retired, not yet freed: the GPU may still use it.");
		Assert.That(commandList.Compactions, Is.Empty);
	}

	[Test]
	public void RecordUpdate_CompactsWithinTheBytesOfOneFrame()
	{
		var database = new GpuDrawDatabase();
		var material = new Material("opaque");
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());
		database.BeginSync();
		for (var i = 0; i < 3; i++)
		{
			database.TouchMesh(new Entity(i + 1, 1), CreateTestMesh(), material, Matrix4x4.Identity);
		}

		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		database.ConsumeUpdates(updates);
		var structures = commandList.BottomLevelBuilds.Cast<TestBottomLevelAccelerationStructure>().ToArray();
		Assert.That(structures, Has.Length.EqualTo(3));
		foreach (var structure in structures)
		{
			structure.MakeReady(RayTracingSceneResources.CompactionBytesPerFrame / 2);
		}

		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());
		Assert.That(commandList.Compactions, Is.EqualTo(structures.Take(2)), "Oldest builds first, within the frame's bytes.");

		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());
		Assert.That(commandList.Compactions, Is.EqualTo(structures.Skip(2)));
	}

	[Test]
	public void RecordUpdate_TransformAndMeshSwapMarkTlasDirtyButCameraFreeFrameDoesNot()
	{
		var database = new GpuDrawDatabase();
		var meshA = CreateTestMesh();
		var meshB = CreateOffsetMesh();
		var material = new Material("opaque");
		var entity = new Entity(1, 1);
		var commandList = new TestCommandList();
		var context = CreateContext(database, commandList);
		var resources = new RayTracingSceneResources(new ShaderSource(new ShaderCompiler()));
		var renderer = new TestRenderer(new TestDevice());

		database.BeginSync();
		database.TouchMesh(entity, meshA, material, Matrix4x4.Identity);
		database.EndSync();
		var updates = new List<GpuDrawUpdate>();
		database.CopyUpdates(updates);
		resources.RecordUpdate(context, renderer, updates);
		Assert.That(commandList.TopLevelInstances.Single().Mask, Is.EqualTo(0x02u));
		database.ConsumeUpdates(updates);

		database.BeginSync();
		database.TouchMesh(entity, meshA, material, Matrix4x4.CreateTranslation(1.0f, 0.0f, 0.0f));
		database.EndSync();
		database.CopyUpdates(updates);
		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, updates);
		Assert.That(resources.LastStats.TopLevelRebuildReason, Is.EqualTo(RayTracingSceneRebuildReason.Transform));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(1));
		Assert.That(commandList.TopLevelInstances.Single().Mask, Is.EqualTo(0x01u));
		database.ConsumeUpdates(updates);

		database.BeginSync();
		database.TouchMesh(entity, meshB, material, Matrix4x4.CreateTranslation(1.0f, 0.0f, 0.0f));
		database.EndSync();
		database.CopyUpdates(updates);
		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, updates);
		Assert.That(resources.LastStats.TopLevelRebuildReason.HasFlag(RayTracingSceneRebuildReason.Mesh), Is.True);
		Assert.That(resources.LastStats.PendingBottomLevelBuildCount, Is.EqualTo(1));
		Assert.That(commandList.BottomLevelBuildCount, Is.EqualTo(1));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(1));
		Assert.That(commandList.TopLevelInstances.Single().Mask, Is.EqualTo(0x01u));
		database.ConsumeUpdates(updates);

		commandList.ResetCounts();
		resources.RecordUpdate(context, renderer, Array.Empty<GpuDrawUpdate>());
		Assert.That(resources.LastStats.TopLevelRebuildCount, Is.EqualTo(0));
		Assert.That(resources.LastStats.TopLevelRebuildReason, Is.EqualTo(RayTracingSceneRebuildReason.None));
		Assert.That(commandList.TopLevelBuildCount, Is.EqualTo(0));
	}

	private static RenderGraphContext CreateContext(GpuDrawDatabase database, TestCommandList commandList)
	{
		var context = new RenderGraphContext(new RenderGraphResourceRegistry(), "RayTracingSceneResourcesTest")
		{
			CommandList = commandList,
			GpuDrawDatabase = database
		};
		return context;
	}

	private static Mesh CreateTestMesh()
	{
		return new Mesh(
			[
				new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(1.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(0.0f, 1.0f, 0.0f, 1.0f)
			],
			[0u, 1u, 2u]);
	}

	private static Mesh CreateOffsetMesh()
	{
		return new Mesh(
			[
				new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(2.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(0.0f, 2.0f, 0.0f, 1.0f)
			],
			[0u, 1u, 2u]);
	}

	private static TerrainDrawSurface CreateTerrainSurface()
	{
		var heightmap = new Texture(
			"terrain-height",
			2,
			2,
			false,
			TextureFormat.Rgba8Unorm,
			[new TextureMipData(2, 2, new byte[16])]);
		heightmap.MarkGpuResourcesCreated(new TestTextureResources());
		return TerrainDrawSurface.ForSingleTile(
			heightmap,
			layerIndexMap: null,
			layerWeightMap: null,
			heightScale: 16.0f,
			layerCount: 1,
			heightBlendSharpness: 4.0f,
			autoMaterialBlendDegrees: 6.0f,
			layers:
			[
				new TerrainResolvedLayer(null, null, null, null, 8.0f)
			]);
	}

	private static TerrainChunkInstanceData CreateTerrainInstanceData()
	{
		return new TerrainChunkInstanceData(
			new Vector4(0.0f, 0.0f, 8.0f, 8.0f),
			new Vector4(0.25f, 0.25f, 0.0f, 0.0f));
	}

	private static Vector3 SphericalFibonacci(int sampleIndex, int sampleCount)
	{
		const float goldenAngle = 2.39996322973f;
		var sample = sampleIndex + 0.5f;
		var cosTheta = 1.0f - 2.0f * sample / sampleCount;
		var sinTheta = MathF.Sqrt(MathF.Max(0.0f, 1.0f - cosTheta * cosTheta));
		var phi = sampleIndex * goldenAngle;
		return new Vector3(MathF.Cos(phi) * sinTheta, cosTheta, MathF.Sin(phi) * sinTheta);
	}

	private static DdgiRelocationHit[] CreateRelocationMisses()
	{
		var hits = new DdgiRelocationHit[DdgiUtilities.RelocationRayCount];
		for (var index = 0; index < hits.Length; index++)
		{
			hits[index] = new DdgiRelocationHit(
				DdgiUtilities.GetRelocationRayDirection(index),
				10.0f,
				Valid: false);
		}

		return hits;
	}

	private static void AssertVector3(Vector3 actual, Vector3 expected, float tolerance = 1e-6f)
	{
		Assert.That(actual.X, Is.EqualTo(expected.X).Within(tolerance));
		Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(tolerance));
		Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(tolerance));
	}

	private sealed class TestRenderer : IRenderer
	{
		private readonly IGfxDevice _device;
		private readonly TestBuffer _vertexBuffer = new(BufferUsage.Vertex);
		private readonly TestBuffer _indexBuffer = new(BufferUsage.Index);

		public TestRenderer(IGfxDevice device)
		{
			_device = device;
		}

		public void Run(Action startup, Action<float> update, Action<float> render) => throw new NotSupportedException();
		public IMaterialResources CreateMaterialResources(Material material) => throw new NotSupportedException();
		public ITextureResources CreateTextureResources(Texture texture) => throw new NotSupportedException();
		public IGfxDevice GetGfxDevice() => _device;
		public Int2 GetFrameBufferSize() => throw new NotSupportedException();
		public Int2 GetWindowSize() => throw new NotSupportedException();
		public bool VSyncEnabled { get; set; } = true;
		public void BeginFrame() => throw new NotSupportedException();
		public void Render(RenderGraphResourceRegistry resourceRegistry, RenderGraphResourceHandle finalColor) => throw new NotSupportedException();
		public RenderGraphResourceHandle ImportBackbuffer(RenderGraphResourceRegistry registry, int width, int height) => throw new NotSupportedException();
		public void ReleaseMeshResources(Mesh mesh) { }
		public IGfxBuffer GetPackedMeshVertexBuffer() => _vertexBuffer;
		public IGfxBuffer GetPackedMeshIndexBuffer() => _indexBuffer;
		public ulong PackedGeometryGeneration => 0;
		public uint GetPackedMeshVertexStride() => throw new NotSupportedException();
		public bool SupportsGpuCapture => false;
		public bool IsGpuCaptureActive => false;
		public string LastGpuCapturePath => string.Empty;
		public bool TryStartGpuCapture(string outputPath, out string error)
		{
			error = string.Empty;
			return false;
		}
		public bool TryStopGpuCapture(out string error)
		{
			error = string.Empty;
			return false;
		}

		public void EnsureMeshResources(Mesh mesh)
		{
			mesh.VertexBuffer ??= _vertexBuffer;
			mesh.IndexBuffer ??= _indexBuffer;
			mesh.StrideInBytes = 48;
			mesh.IndexCount = (uint)mesh.Indices.Length;
		}
	}

	private sealed class TestDevice : IGfxDevice, IGpuSubmissionTimeline
	{
		private readonly GpuRetirementQueue _retirementQueue = new();
		private readonly object _retirementTokenOwner = new();
		public GraphicsBackendKind BackendKind => GraphicsBackendKind.Metal;
		public bool SupportsRayTracing => true;
		public ulong LastSubmittedId { get; set; }
		public ulong CompletedId { get; set; }
		public GpuRetirementStats RetirementStats => _retirementQueue.Stats;
		public GpuSubmissionToken LastPrimarySubmission { get; private set; }
		public void PumpCompleted() => _retirementQueue.ReleaseCompleted(CompletedId);
		public void Retire(Action release, string? name = null) => _retirementQueue.Retire(release, name);
		public void RetireAfter(GpuSubmissionToken submission, Action release, string? name = null)
		{
			if (submission.BelongsTo(_retirementTokenOwner) == false)
			{
				throw new InvalidOperationException("Foreign submission token.");
			}

			_retirementQueue.RetireAfterSubmission(release, name, submission.Value);
		}
		public IGfxDescriptorTable GlobalTable { get; } = new TestDescriptorTable();
		public IGfxCommandList BeginGraphics() => throw new NotSupportedException();
		public IGfxCommandList BeginCompute() => throw new NotSupportedException();
		public void Submit(IGfxCommandList commandList, GpuSubmissionKind submissionKind = GpuSubmissionKind.Auxiliary) =>
			throw new NotSupportedException();
		public void WaitForIdle() => _retirementQueue.ReleaseAllAfterIdle();
		public IGfxTexture CreateTexture(in TextureDescriptor descriptor) => throw new NotSupportedException();
		public IGfxBuffer CreateBuffer(in BufferDescriptor descriptor) => new TestBuffer(descriptor);
		public IGfxIndirectCommandBuffer CreateIndirectCommandBuffer(in IndirectCommandBufferDescriptor descriptor) => throw new NotSupportedException();
		public IGfxBottomLevelAccelerationStructure CreateBottomLevelAccelerationStructure(in BottomLevelAccelerationStructureDescriptor descriptor) => new TestBottomLevelAccelerationStructure(descriptor);
		public IGfxTopLevelAccelerationStructure CreateTopLevelAccelerationStructure(in TopLevelAccelerationStructureDescriptor descriptor) => new TestTopLevelAccelerationStructure(descriptor);
		public IGfxPipeline GetOrCreatePipeline(PipelineKey key, in ShaderBytecodeSet shaders) => new TestPipeline(key);
		public IGfxDescriptorSetBuilder CreateDescriptorSetBuilder() => throw new NotSupportedException();
	}

	private sealed class TestCommandList : IGfxCommandList
	{
		public int BottomLevelBuildCount { get; private set; }
		public int TopLevelBuildCount { get; private set; }
		public List<IGfxBottomLevelAccelerationStructure> BottomLevelBuilds { get; } = new();
		public List<IGfxBottomLevelAccelerationStructure> Compactions { get; } = new();
		public List<IGfxBottomLevelAccelerationStructure> Refits { get; } = new();
		public RayTracingInstanceDescription[] TopLevelInstances { get; private set; } = [];
		public GraphicsBackendKind BackendKind => GraphicsBackendKind.Metal;
		public void ResetCounts()
		{
			BottomLevelBuildCount = 0;
			TopLevelBuildCount = 0;
			BottomLevelBuilds.Clear();
			Compactions.Clear();
			Refits.Clear();
			TopLevelInstances = [];
		}

		public void BuildBottomLevelAccelerationStructure(IGfxBottomLevelAccelerationStructure accelerationStructure)
		{
			BottomLevelBuildCount++;
			BottomLevelBuilds.Add(accelerationStructure);
		}

		public void RefitBottomLevelAccelerationStructure(IGfxBottomLevelAccelerationStructure accelerationStructure) =>
			Refits.Add(accelerationStructure);

		public bool CompactBottomLevelAccelerationStructure(IGfxBottomLevelAccelerationStructure accelerationStructure)
		{
			if (accelerationStructure.CompactionState != AccelerationStructureCompactionState.Ready)
			{
				return false;
			}

			Compactions.Add(accelerationStructure);
			((TestBottomLevelAccelerationStructure)accelerationStructure).CompactionState =
				AccelerationStructureCompactionState.Compacted;
			return true;
		}
		public void BuildTopLevelAccelerationStructure(IGfxTopLevelAccelerationStructure accelerationStructure, ReadOnlySpan<RayTracingInstanceDescription> instances)
		{
			TopLevelBuildCount++;
			TopLevelInstances = instances.ToArray();
		}
		public void SynchronizeAccelerationStructureBuildForComputeRead(IGfxTopLevelAccelerationStructure accelerationStructure) { }
		public void BeginPass(in PassTargets targets, in Viewport viewport) => throw new NotSupportedException();
		public void EndPass() => throw new NotSupportedException();
		public void BindPipeline(IGfxPipeline pipeline) { }
		public void SetPrimitiveTopology(PrimitiveTopology topology) => throw new NotSupportedException();
		public void SetScissorRect(in RectInt rect) => throw new NotSupportedException();
		public void ClearColorAttachment(uint index, ColorRGBA color) => throw new NotSupportedException();
		public void ClearDepthStencil(float depth) => throw new NotSupportedException();
		public void BindGraphicsDescriptorSet(uint slot, IGfxDescriptorSet descriptorSet) => throw new NotSupportedException();
		public void BindComputeDescriptorSet(uint slot, IGfxDescriptorSet descriptorSet) => throw new NotSupportedException();
		public void SetBindlessTable(IGfxDescriptorTable table) => throw new NotSupportedException();
		public void BindConstantBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0) => throw new NotSupportedException();
		public void SetGraphicsConstants(uint slot, ReadOnlySpan<byte> data) => throw new NotSupportedException();
		public void SetComputeConstants(uint slot, ReadOnlySpan<byte> data) { }
		public void SetComputeBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0) { }
		public void SetComputeReadOnlyBuffer(uint slot, IGfxBuffer buffer, ulong offset = 0) { }
		public void PushConstants<T>(in T data) where T : unmanaged => throw new NotSupportedException();
		public void SetVertexBuffer(in VertexBufferView vertexBuffer) => throw new NotSupportedException();
		public void SetVertexBuffers(ReadOnlySpan<VertexBufferView> vertexBuffers) => throw new NotSupportedException();
		public void SetIndexBuffer(in IndexBufferView indexBuffer) => throw new NotSupportedException();
		public void Draw(in DrawArguments arguments) => throw new NotSupportedException();
		public void DrawIndexedIndirect(in IndexBufferView indexBuffer, IGfxBuffer indirectArgsBuffer, ulong indirectArgsOffset) => throw new NotSupportedException();
		public void ExecuteIndirectCommandBuffer(IGfxIndirectCommandBuffer commandBuffer, uint maxCommandCount) => throw new NotSupportedException();
		public void ExecuteIndirectCommandBufferRange(IGfxIndirectCommandBuffer commandBuffer, IGfxBuffer commandRangeBuffer, ulong commandRangeOffsetBytes) => throw new NotSupportedException();
		public void ExecuteCompactedIndirectCommandBuffer(IGfxIndirectCommandBuffer commandBuffer, IGfxBuffer countBuffer, ulong countOffsetBytes) => throw new NotSupportedException();
		public void SetComputeAccelerationStructure(uint slot, IGfxTopLevelAccelerationStructure accelerationStructure) => throw new NotSupportedException();
		public void Dispatch(uint groupCountX, uint groupCountY, uint groupCountZ) { }
		public void CopyBuffer(IGfxBuffer source, ulong sourceOffset, IGfxBuffer destination, ulong destinationOffset, ulong sizeInBytes) => throw new NotSupportedException();
		public void Barrier(in ResourceBarrierDescription barrier) { }
	}

	private sealed class TestBottomLevelAccelerationStructure : IGfxBottomLevelAccelerationStructure, IDisposable
	{
		public TestBottomLevelAccelerationStructure(in BottomLevelAccelerationStructureDescriptor descriptor)
		{
			Descriptor = descriptor;
		}

		public string? Name => null;
		public BottomLevelAccelerationStructureDescriptor Descriptor { get; }
		public bool IsDisposed { get; private set; }
		public AccelerationStructureCompactionState CompactionState { get; set; } = AccelerationStructureCompactionState.Pending;
		public ulong CompactedSizeInBytes { get; private set; }
		public void Dispose() => IsDisposed = true;

		/// <summary>As when the GPU has finished the build and its compacted size has been read back.</summary>
		public void MakeReady(ulong compactedSizeInBytes)
		{
			CompactionState = AccelerationStructureCompactionState.Ready;
			CompactedSizeInBytes = compactedSizeInBytes;
		}
	}

	private sealed class TestTopLevelAccelerationStructure : IGfxTopLevelAccelerationStructure
	{
		public TestTopLevelAccelerationStructure(in TopLevelAccelerationStructureDescriptor descriptor)
		{
			Descriptor = descriptor;
		}

		public string? Name => null;
		public TopLevelAccelerationStructureDescriptor Descriptor { get; }
	}

	private sealed class TestPipeline(PipelineKey key) : IGfxPipeline
	{
		public string? Name => null;
		public PipelineKey Key { get; } = key;
	}

	private sealed class TestBuffer : IGfxBuffer
	{
		public TestBuffer(BufferUsage usage)
		{
			Descriptor = new BufferDescriptor(256, usage);
		}

		public TestBuffer(in BufferDescriptor descriptor)
		{
			Descriptor = descriptor;
		}

		public string? Name => null;
		public BufferDescriptor Descriptor { get; }
	}

	private sealed class TestTextureResources : ITextureResources
	{
		public IGfxTexture Texture { get; } = new TestTexture();
		public DescriptorHandle ShaderResourceView { get; } = new(DescriptorKind.ShaderResourceView, 42);
	}

	private sealed class TestTexture : IGfxTexture
	{
		public string? Name => null;
		public TextureDescriptor Descriptor { get; } = new(2, 2, TextureFormat.Rgba8Unorm, TextureUsage.ShaderResource);
		public DescriptorHandle ShaderResourceView { get; } = new(DescriptorKind.ShaderResourceView, 42);
		public DescriptorHandle DepthShaderResourceView => DescriptorHandle.Invalid;
		public DescriptorHandle UnorderedAccessView => DescriptorHandle.Invalid;
	}

	private sealed class TestDescriptorTable : IGfxDescriptorTable
	{
		public DescriptorHandle AllocateShaderResourceView(IGfxResource resource) => throw new NotSupportedException();
		public DescriptorHandle AllocateDepthShaderResourceView(IGfxTexture texture) => throw new NotSupportedException();
		public DescriptorHandle AllocateUnorderedAccessView(IGfxResource resource) => throw new NotSupportedException();
		public DescriptorHandle AllocateConstantBufferView(IGfxBuffer buffer) => throw new NotSupportedException();
		public DescriptorHandle AllocateSampler(in SamplerDescriptor sampler) => throw new NotSupportedException();
		public BindlessFallbackHandles GetOrCreateFallbackHandles() => throw new NotSupportedException();
		public void Free(DescriptorHandle handle) => throw new NotSupportedException();
		public ulong Generation => 0;
	}
}
