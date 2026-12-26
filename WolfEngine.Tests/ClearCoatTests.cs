using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Tooling;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Tests;

/// <summary>
/// A material's clear coat on its way from the asset to the GPU material table, and the choice between the lighting
/// kernels with and without coats. See docs/clear-coat.md.
/// </summary>
[TestFixture]
public sealed class ClearCoatTests
{
	private static readonly (ShaderProgramId Program, string EntryPoint)[] LightingKernels =
	[
		(EngineShaderPrograms.DeferredLighting, "DeferredLightingCS"),
		(EngineShaderPrograms.ReflectionsRayTraced, "ReflectionsRayTracedCS")
	];

	[Test]
	public void Material_ClearCoat_ReachesItsFlagAndShadingBlock()
	{
		var material = new Material("gbuffer.slang")
		{
			ClearCoat = new ClearCoatShading(0.75f, 0.1f)
		};

		var flags = GpuMaterialFlags.FromMaterial(material);
		var shading = GpuShadingModelBlock.FromMaterial(material);

		Assert.That(flags & GpuMaterialFlags.ClearCoat, Is.EqualTo(GpuMaterialFlags.ClearCoat));
		Assert.That(shading.Word0, Is.Zero);
		Assert.That(shading.Word1, Is.Zero);
		Assert.That(shading.Parameters, Is.EqualTo(new Vector4(0.75f, 0.1f, 0.0f, 0.0f)));
	}

	[Test]
	public void Material_ClearCoatOutOfRange_IsClamped()
	{
		var material = new Material("gbuffer.slang")
		{
			ClearCoat = new ClearCoatShading(4.0f, -1.0f)
		};

		var shading = GpuShadingModelBlock.FromMaterial(material);

		Assert.That(shading.Parameters, Is.EqualTo(new Vector4(1.0f, 0.0f, 0.0f, 0.0f)));
	}

	[Test]
	public void Material_WithoutAVisibleCoat_IsAStandardSurface()
	{
		var uncoated = new Material("gbuffer.slang");
		var zeroStrength = new Material("gbuffer.slang")
		{
			ClearCoat = new ClearCoatShading(0.0f, 0.1f)
		};

		foreach (var material in new[] { uncoated, zeroStrength })
		{
			Assert.That(GpuMaterialFlags.FromMaterial(material) & GpuMaterialFlags.ClearCoat, Is.Zero);
			Assert.That(GpuShadingModelBlock.FromMaterial(material).Parameters, Is.EqualTo(Vector4.Zero));
		}
	}

	[Test]
	public void Material_ClearCoatOnAnotherShadingModel_LeavesThatModelItsBlock()
	{
		var impostor = new ImpostorShading(16, ImpostorProjection.Sphere, 0.5f);
		var plain = new Material("impostor_gbuffer.slang")
		{
			Impostor = impostor
		};
		var coated = new Material("impostor_gbuffer.slang")
		{
			Impostor = impostor,
			ClearCoat = new ClearCoatShading(1.0f, 0.1f)
		};

		var expected = GpuShadingModelBlock.FromMaterial(plain);
		var actual = GpuShadingModelBlock.FromMaterial(coated);

		Assert.That(GpuMaterialFlags.FromMaterial(coated), Is.EqualTo(GpuMaterialFlags.FromMaterial(plain)));
		Assert.That(actual.Word0, Is.EqualTo(expected.Word0));
		Assert.That(actual.Word1, Is.EqualTo(expected.Word1));
		Assert.That(actual.Parameters, Is.EqualTo(expected.Parameters));
	}

	[Test]
	public void MaterialFlag_MatchesTheShaders()
	{
		var source = File.ReadAllText(Path.Combine(ResolveShaderDirectory(), "Common", "draw_data.slang"));
		var match = Regex.Match(source, @"GPU_MATERIAL_FLAG_CLEAR_COAT\s*=\s*1u\s*<<\s*(\d+)\s*;");

		Assert.That(match.Success, Is.True);
		Assert.That(1u << int.Parse(match.Groups[1].Value), Is.EqualTo(GpuMaterialFlags.ClearCoat));
	}

	[Test]
	public void MaterialAsset_ClearCoat_RoundTripsAndIsLeftOutWithoutOne()
	{
		var uncoated = new MaterialAsset
		{
			MaterialType = MaterialAssetType.Opaque
		};
		var coated = new MaterialAsset
		{
			MaterialType = MaterialAssetType.Opaque,
			ClearCoat = new ClearCoatMaterialSettings
			{
				Strength = 0.6f,
				Roughness = 0.2f
			}
		};

		var uncoatedJson = JsonSerializer.Serialize(uncoated, AssetJson.SerializerOptions);
		var roundTripped = JsonSerializer.Deserialize<MaterialAsset>(
			JsonSerializer.Serialize(coated, AssetJson.SerializerOptions),
			AssetJson.SerializerOptions)!;

		Assert.That(uncoatedJson, Does.Not.Contain("ClearCoat").IgnoreCase);
		Assert.That(uncoated.GetClearCoatShading(), Is.Null);
		Assert.That(roundTripped.GetClearCoatShading(), Is.EqualTo(new ClearCoatShading(0.6f, 0.2f)));
	}

	[TestCase(MaterialAssetType.Opaque, true)]
	[TestCase(MaterialAssetType.AlphaTest, true)]
	[TestCase(MaterialAssetType.AlphaBlend, true)]
	[TestCase(MaterialAssetType.Foliage, false)]
	[TestCase(MaterialAssetType.Water, false)]
	[TestCase(MaterialAssetType.Impostor, false)]
	public void MaterialAsset_OnlyStandardTypes_TakeAClearCoat(MaterialAssetType type, bool expected)
	{
		var material = new MaterialAsset
		{
			MaterialType = type,
			ClearCoat = new ClearCoatMaterialSettings()
		};

		Assert.That(material.GetClearCoatShading() is not null, Is.EqualTo(expected));
	}

	[Test]
	public void MaterialFeatures_ClearCoat_IsInUseWhileAMaterialHasOne()
	{
		var features = new GpuMaterialFeatures();
		var first = GpuDrawHandle.Create(1, 1);
		var second = GpuDrawHandle.Create(2, 1);

		Assert.That(features.UsesClearCoat, Is.False);

		features.SetMaterial(first, GpuMaterialFlags.ClearCoat);
		features.SetMaterial(first, GpuMaterialFlags.ClearCoat);
		features.SetMaterial(second, GpuMaterialFlags.ClearCoat);
		features.SetMaterial(first, 0u);
		Assert.That(features.UsesClearCoat, Is.True, "the second material still has a coat");

		features.SetMaterial(second, 0u);
		Assert.That(features.UsesClearCoat, Is.False);
	}

	[Test]
	public void MaterialFeatures_ReleasedMaterial_NoLongerCounts()
	{
		var database = new GpuDrawDatabase();
		var features = new GpuMaterialFeatures();
		var material = new Material("gbuffer.slang")
		{
			ClearCoat = new ClearCoatShading(1.0f, 0.05f)
		};

		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), CreateMesh(), material, Matrix4x4.Identity);
		database.EndSync();
		Assert.That(database.TryGetMaterialHandle(material, out var handle), Is.True);
		features.SetMaterial(handle, GpuMaterialFlags.FromMaterial(material));
		features.ForgetReleased(database);
		Assert.That(features.UsesClearCoat, Is.True, "the material is still drawn");

		database.BeginSync();
		database.EndSync();
		features.ForgetReleased(database);

		Assert.That(features.UsesClearCoat, Is.False);
	}

	[Test]
	public void LightingKernels_AreDeclaredWithAndWithoutClearCoat()
	{
		var catalog = new EngineShaderCatalog();
		var requests = catalog.GetDeclaredRuntimeRequests(GraphicsBackendKind.Metal);

		foreach (var (program, entryPoint) in LightingKernels)
		{
			var without = ShaderRequest.Compute(
				program,
				entryPoint,
				GraphicsBackendKind.Metal,
				ClearCoatKernel.WithoutClearCoatDefine);

			Assert.That(() => catalog.ValidateRequest(without), Throws.Nothing);
			Assert.That(requests, Does.Contain(without), "a build has to include the variant");
			Assert.That(requests, Does.Contain(ShaderRequest.Compute(program, entryPoint, GraphicsBackendKind.Metal)));
		}
	}

	[Test]
	public void LightingKernels_WithoutClearCoat_LeaveItsCodeOut()
	{
		if (OperatingSystem.IsMacOS() == false && OperatingSystem.IsWindows() == false)
		{
			Assert.Ignore("Requires a Metal or D3D12 shader compiler.");
		}

		// The define has to reach the imported modules, where the coat's code is, and not only the kernel's own file.
		var backend = OperatingSystem.IsMacOS()
			? GraphicsBackendKind.Metal
			: GraphicsBackendKind.D3D12;
		var compiler = new ShaderCompiler();

		foreach (var (program, entryPoint) in LightingKernels)
		{
			var with = compiler.GetComputeShaderWithReflection(program, entryPoint, backend);
			var without = compiler.GetComputeShaderWithReflection(
				program,
				entryPoint,
				backend,
				ClearCoatKernel.WithoutClearCoatDefine);

			TestContext.Out.WriteLine(
				$"{entryPoint}: {with.Bytecode.Length} bytes with clear coat, {without.Bytecode.Length} without.");
			Assert.That(without.Bytecode.Length, Is.LessThan(with.Bytecode.Length), entryPoint);
		}
	}

	private static Mesh CreateMesh()
	{
		return new Mesh(
			[new Vector4(0, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, 1)],
			[0, 1, 2]);
	}

	private static string ResolveShaderDirectory() => Path.GetFullPath(Path.Combine(
		TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "WolfEngine", "Shaders"));
}
