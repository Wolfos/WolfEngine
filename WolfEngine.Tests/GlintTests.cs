using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Tooling;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Tests;

/// <summary>
/// The glints of materials and terrain layers on their way from the asset to the GPU tables, and the choice between
/// G-buffer shaders with and without them. The shading itself is tested by <see cref="GlintShaderTests"/>. See docs/glints.md.
/// </summary>
[TestFixture]
public sealed class GlintTests
{
	private static readonly GlintShading Glints = new(0.5f, 30.0f);

	[Test]
	public void Pack_KeepsTheSettingsWithinHalfFloatPrecision()
	{
		var packed = GpuGlints.Pack(new GlintShading(0.3f, 250.0f));

		Assert.That((float)BitConverter.UInt16BitsToHalf((ushort)packed), Is.EqualTo(0.3f).Within(0.1).Percent);
		Assert.That((float)BitConverter.UInt16BitsToHalf((ushort)(packed >> 16)), Is.EqualTo(250.0f).Within(0.1).Percent);
		Assert.That(GpuGlints.Pack(null), Is.Zero);
	}

	[Test]
	public void Pack_SettingsOutOfRange_AreClampedToOnesThatWork()
	{
		var packed = GpuGlints.Pack(new GlintShading(0.0f, 0.0f));

		Assert.That((float)BitConverter.UInt16BitsToHalf((ushort)packed), Is.EqualTo(GpuGlints.MinFlakeSize).Within(0.1).Percent);
		Assert.That((float)BitConverter.UInt16BitsToHalf((ushort)(packed >> 16)), Is.EqualTo(GpuGlints.MinBrightness));
	}

	[Test]
	public void Material_WithGlintsAndAClearCoat_KeepsBoth()
	{
		var material = new Material("gbuffer.slang")
		{
			Glints = Glints,
			ClearCoat = new ClearCoatShading(0.75f, 0.1f)
		};

		var flags = GpuMaterialFlags.FromMaterial(material);
		var shading = GpuShadingModelBlock.FromMaterial(material);

		Assert.That(flags & GpuMaterialFlags.Glints, Is.EqualTo(GpuMaterialFlags.Glints));
		Assert.That(flags & GpuMaterialFlags.ClearCoat, Is.EqualTo(GpuMaterialFlags.ClearCoat));
		Assert.That(shading.Word0, Is.EqualTo(GpuGlints.Pack(Glints)));
		Assert.That(shading.Parameters, Is.EqualTo(new Vector4(0.75f, 0.1f, 0.0f, 0.0f)));
	}

	[Test]
	public void Material_ThatCannotHaveGlints_IgnoresThem()
	{
		var transparent = new Material("transparent_forward.slang")
		{
			AlphaMode = AlphaMode.AlphaBlend,
			Glints = Glints
		};
		var foliage = new Material("gbuffer.slang")
		{
			Foliage = new FoliageShading(0.5f, FoliageNormalMode.Mesh, 0.0f, 0.0f, ColorRGBA.White, ColorRGBA.White),
			Glints = Glints
		};

		Assert.That(GpuMaterialFlags.FromMaterial(transparent) & GpuMaterialFlags.Glints, Is.Zero);
		Assert.That(GpuShadingModelBlock.FromMaterial(transparent).Word0, Is.Zero);
		Assert.That(GpuMaterialFlags.FromMaterial(foliage) & GpuMaterialFlags.Glints, Is.Zero);
		Assert.That(
			GpuShadingModelBlock.FromMaterial(foliage).Word0,
			Is.EqualTo(GpuFoliageMaterial.FromMaterial(foliage).Word0),
			"the word still holds the foliage tint");
	}

	[Test]
	public void MaterialFlag_MatchesTheShaders()
	{
		var source = File.ReadAllText(Path.Combine(ResolveShaderDirectory(), "Common", "draw_data.slang"));
		var match = Regex.Match(source, @"GPU_MATERIAL_FLAG_GLINTS\s*=\s*1u\s*<<\s*(\d+)\s*;");

		Assert.That(match.Success, Is.True);
		Assert.That(1u << int.Parse(match.Groups[1].Value), Is.EqualTo(GpuMaterialFlags.Glints));
	}

	[TestCase(MaterialAssetType.Opaque, true)]
	[TestCase(MaterialAssetType.AlphaTest, true)]
	[TestCase(MaterialAssetType.AlphaBlend, false)]
	[TestCase(MaterialAssetType.Foliage, false)]
	public void MaterialAsset_Glints_RoundTripForTheTypesThatTakeThem(MaterialAssetType type, bool expected)
	{
		var material = new MaterialAsset
		{
			MaterialType = type,
			Glints = new GlintSettings
			{
				FlakeSize = 0.25f,
				Brightness = 60.0f
			}
		};

		var roundTripped = RoundTrip(material);

		Assert.That(roundTripped.GetGlintShading(), Is.EqualTo(expected ? new GlintShading(0.25f, 60.0f) : null));
	}

	[Test]
	public void TerrainLayer_Glints_RoundTripAndAreLeftOutWithoutAny()
	{
		var layers = new TerrainLayerSet
		{
			ActiveLayerCount = 2,
			Layers =
			[
				new TerrainLayerDefinition { Glints = new GlintSettings { FlakeSize = 1.0f, Brightness = 200.0f } },
				new TerrainLayerDefinition()
			]
		};

		var roundTripped = RoundTrip(layers);

		Assert.That(roundTripped.Layers[0].Glints?.ToShading(), Is.EqualTo(new GlintShading(1.0f, 200.0f)));
		Assert.That(roundTripped.Layers[1].Glints, Is.Null);
		Assert.That(
			JsonSerializer.Serialize(new TerrainLayerDefinition(), AssetJson.SerializerOptions),
			Does.Not.Contain(nameof(TerrainLayerDefinition.Glints)));
	}

	[Test]
	public void ResolvedTerrainLayer_WithOtherGlints_IsNotTheSame()
	{
		var plain = new TerrainResolvedLayer(null, null, null, null, 8.0f);
		var sparkling = new TerrainResolvedLayer(null, null, null, null, 8.0f, glints: Glints);

		Assert.That(sparkling.IsSameAs(sparkling), Is.True);
		Assert.That(sparkling.IsSameAs(plain), Is.False, "the layer has to be uploaded again");
	}

	[Test]
	public void MaterialFeatures_TrackMeshesAndTerrainApart()
	{
		var features = new GpuMaterialFeatures();
		var mesh = GpuDrawHandle.Create(1, 1);
		var terrain = GpuDrawHandle.Create(2, 1);

		features.SetMaterial(mesh, GpuMaterialFlags.Glints);
		Assert.That(features.UsesGlints, Is.True);
		Assert.That(features.UsesTerrainGlints, Is.False);
		Assert.That(features.UsesClearCoat, Is.False);

		features.SetTerrain(terrain, hasGlints: true);
		features.SetMaterial(mesh, 0u);
		Assert.That(features.UsesGlints, Is.False);
		Assert.That(features.UsesTerrainGlints, Is.True);

		features.SetTerrain(terrain, hasGlints: false);
		Assert.That(features.UsesTerrainGlints, Is.False);
	}

	[Test]
	public void GBufferShaders_AreDeclaredWithGlints()
	{
		var catalog = new EngineShaderCatalog();
		var requests = catalog.GetDeclaredRuntimeRequests(GraphicsBackendKind.Metal);
		(ShaderProgramId Program, string[] Defines)[] variants =
		[
			(EngineShaderPrograms.GBuffer, []),
			(EngineShaderPrograms.GBuffer, ["WOLF_ALPHA_CLIP"]),
			(EngineShaderPrograms.GBuffer, ["WOLF_GBUFFER_SKINNED"]),
			(EngineShaderPrograms.GBuffer, ["WOLF_GBUFFER_SKINNED", "WOLF_ALPHA_CLIP"]),
			(EngineShaderPrograms.TerrainSharedGBuffer, []),
			(EngineShaderPrograms.TerrainSharedGBuffer, ["WOLF_ALPHA_CLIP"])
		];

		foreach (var (program, defines) in variants)
		{
			var request = ShaderRequest.Graphics(
				program,
				"vertexShader",
				"fragmentShader",
				GraphicsBackendKind.Metal,
				[.. defines, GpuDrawPass.GlintsDefine]);

			Assert.That(() => catalog.ValidateRequest(request), Throws.Nothing);
			Assert.That(requests, Does.Contain(request), "a build has to include the variant");
		}
	}

	[Test]
	public void SunDirection_PointsTowardTheFirstDirectionalLight()
	{
		var shining = Vector3.Normalize(new Vector3(0.3f, -0.8f, 0.2f));
		var point = new LightPacket(new Light { Type = LightType.Point }, Matrix4x4.Identity);
		// A light shines along its positive z axis, and CreateWorld takes the negative one.
		var sun = new LightPacket(
			new Light { Type = LightType.Directional },
			Matrix4x4.CreateWorld(Vector3.Zero, -shining, Vector3.UnitY));
		var second = new LightPacket(new Light { Type = LightType.Directional }, Matrix4x4.Identity);

		var direction = CreateScene(point, sun, second).GetSunDirection();

		Assert.That(Vector3.Distance(new Vector3(direction.X, direction.Y, direction.Z), -shining), Is.LessThan(1e-5f));
		Assert.That(direction.W, Is.EqualTo(1.0f));
		Assert.That(CreateScene(point).GetSunDirection(), Is.EqualTo(Vector4.Zero));
	}

	private static SceneDrawData CreateScene(params LightPacket[] lights)
	{
		return new SceneDrawData(
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Vector3.Zero,
			Vector3.Zero,
			new Int2(1920, 1080),
			0.1f,
			1000.0f,
			Vector2.Zero,
			Vector2.Zero,
			Vector2.Zero,
			resetHistory: false,
			lights,
			Array.Empty<DecalProjectorPacket>(),
			Array.Empty<FogVolumePacket>(),
			Array.Empty<OutlinePacket>());
	}

	[Test]
	public void GBufferShaders_WithGlints_Compile()
	{
		if (OperatingSystem.IsMacOS() == false && OperatingSystem.IsWindows() == false)
		{
			Assert.Ignore("Requires a Metal or D3D12 shader compiler.");
		}

		var backend = OperatingSystem.IsMacOS()
			? GraphicsBackendKind.Metal
			: GraphicsBackendKind.D3D12;
		var compiler = new ShaderCompiler();

		foreach (var program in new[] { EngineShaderPrograms.GBuffer, EngineShaderPrograms.TerrainSharedGBuffer })
		{
			var plain = compiler.GetArtifact(ShaderRequest.Graphics(program, "vertexShader", "fragmentShader", backend));
			var glints = compiler.GetArtifact(
				ShaderRequest.Graphics(program, "vertexShader", "fragmentShader", backend, GpuDrawPass.GlintsDefine));

			// They share one camera buffer, which is sized from the plain G-buffer shader.
			Assert.That(
				glints.ReflectionLayout.GetConstantBuffer("CameraParams").SizeInBytes,
				Is.EqualTo(plain.ReflectionLayout.GetConstantBuffer("CameraParams").SizeInBytes),
				program.ToString());
		}
	}

	private static T RoundTrip<T>(T value)
	{
		return JsonSerializer.Deserialize<T>(
			JsonSerializer.Serialize(value, AssetJson.SerializerOptions),
			AssetJson.SerializerOptions)!;
	}

	private static string ResolveShaderDirectory() => Path.GetFullPath(Path.Combine(
		TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "WolfEngine", "Shaders"));
}
