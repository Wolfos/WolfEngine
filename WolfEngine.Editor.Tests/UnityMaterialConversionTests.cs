using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class UnityMaterialConversionTests
{
	private const string SubsurfaceShader = "BOXOPHOBIC/The Visual Engine/Geometry/General Subsurface Lit";
	private const string StandardShader = "BOXOPHOBIC/The Visual Engine/Geometry/General Standard Lit";
	private const string LeafTexture = "Assets/Synty/leafPatch_01.tga";
	private const string BarkTexture = "Assets/Synty/PolygonNature_01.png";

	[Test]
	public void VisualEngineLeaves_AlphaTestAsTwoSidedFoliage()
	{
		// As exported from By Coin and Blade: the clip is on through the Visual Engine's own settings, while HDRP's
		// alpha-test and double-sided properties stay off.
		var leaves = VisualEngineMaterial(SubsurfaceShader, LeafTexture, clip: true, cull: 0.0f, clipValue: 0.35f);
		leaves.Keywords.Add("TVE_SUBSURFACE");
		leaves.Floats["_SubsurfaceIntensityValue"] = 0.5f;

		var plan = UnityMaterialConversion.Describe(leaves, UnityPrefabRole.Tree, (_, _) => true);

		Assert.Multiple(() =>
		{
			Assert.That(plan.Type, Is.EqualTo(MaterialAssetType.Foliage));
			Assert.That(plan.AlphaCutoff, Is.EqualTo(0.35f));
			Assert.That(plan.DoubleSided, Is.True);
			Assert.That(plan.AlbedoPath, Is.EqualTo(LeafTexture));
			Assert.That(plan.Foliage!.Translucency, Is.EqualTo(0.3f).Within(1e-5f));
			Assert.That(plan.Foliage.NormalMode, Is.EqualTo(FoliageNormalMode.Spherical));
		});
	}

	[Test]
	public void VisualEngineLeaves_OnAStandardShader_LetNoLightThrough()
	{
		var leaves = VisualEngineMaterial(StandardShader, LeafTexture, clip: true, cull: 0.0f);

		var plan = UnityMaterialConversion.Describe(leaves, UnityPrefabRole.GroundCover, (_, _) => true);

		Assert.Multiple(() =>
		{
			Assert.That(plan.Type, Is.EqualTo(MaterialAssetType.Foliage));
			Assert.That(plan.Foliage!.Translucency, Is.Zero);
			Assert.That(plan.Foliage.NormalMode, Is.EqualTo(FoliageNormalMode.Up));
		});
	}

	[Test]
	public void VisualEngineClip_WithAnAlbedoThatNeverCutsOut_DrawsOpaque()
	{
		// Synty's trunks share the leaves' clipped, two-sided shader, but their atlas is opaque.
		var trunk = VisualEngineMaterial(SubsurfaceShader, BarkTexture, clip: true, cull: 0.0f);

		var plan = UnityMaterialConversion.Describe(trunk, UnityPrefabRole.Tree, (_, _) => false);

		Assert.Multiple(() =>
		{
			Assert.That(plan.Type, Is.EqualTo(MaterialAssetType.Opaque));
			Assert.That(plan.Foliage, Is.Null);
		});
	}

	[Test]
	public void VisualEngineClip_OneSided_AlphaTestsWithoutFoliageShading()
	{
		var bush = VisualEngineMaterial(SubsurfaceShader, LeafTexture, clip: true, cull: 2.0f);

		var plan = UnityMaterialConversion.Describe(bush, UnityPrefabRole.Tree, (_, _) => true);

		Assert.Multiple(() =>
		{
			Assert.That(plan.Type, Is.EqualTo(MaterialAssetType.AlphaTest));
			Assert.That(plan.DoubleSided, Is.False);
		});
	}

	[Test]
	public void VisualEngineWithoutClip_IsOpaque()
	{
		var trunk = VisualEngineMaterial(StandardShader, BarkTexture, clip: false, cull: 2.0f);

		var plan = UnityMaterialConversion.Describe(trunk, UnityPrefabRole.Tree, (_, _) => true);

		Assert.That(plan.Type, Is.EqualTo(MaterialAssetType.Opaque));
	}

	[Test]
	public void VisualEngine_ReadsTheMainLayersColourAndSmoothness()
	{
		var leaves = VisualEngineMaterial(SubsurfaceShader, LeafTexture, clip: true, cull: 0.0f);
		leaves.Colors["_MainColor"] = [0.5f, 1.0f, 0.25f, 1.0f];
		leaves.Floats["_MainSmoothnessValue"] = 0.2f;

		var plan = UnityMaterialConversion.Describe(leaves, UnityPrefabRole.Tree, (_, _) => true);

		Assert.Multiple(() =>
		{
			Assert.That(plan.BaseColor.X, Is.EqualTo(0.5f).Within(1e-5f));
			Assert.That(plan.BaseColor.Y, Is.EqualTo(1.0f).Within(1e-5f));
			Assert.That(plan.RoughnessFactor, Is.EqualTo(0.8f).Within(1e-5f));
		});
	}

	[Test]
	public void VisualEngineMainColor_IsHdrAndAlreadyLinear()
	{
		// By Coin and Blade's Grass_Dunes: Unity renders this tint golden. Linearised a second time it read dark olive.
		var grass = VisualEngineMaterial(StandardShader, LeafTexture, clip: true, cull: 0.0f);
		grass.Colors["_MainColor"] = [0.253f, 0.273f, 0.079f, 1.0f];
		grass.Colors["_Color"] = [0.253f, 0.273f, 0.079f, 1.0f];

		var plan = UnityMaterialConversion.Describe(grass, UnityPrefabRole.GroundCover, (_, _) => true);

		Assert.That(plan.BaseColor, Is.EqualTo(new System.Numerics.Vector4(0.253f, 0.273f, 0.079f, 1.0f)));
	}

	[Test]
	public void HdrpLitBaseColor_IsStoredInSrgbAndLinearised()
	{
		var material = new UnityMaterialExport
		{
			Name = "Stone",
			Shader = "HDRP/Lit",
			Colors = { ["_BaseColor"] = [0.5f, 0.25f, 1.0f, 1.0f] }
		};

		var plan = UnityMaterialConversion.Describe(material);

		Assert.Multiple(() =>
		{
			Assert.That(plan.BaseColor.X, Is.EqualTo(UnityMaterialConversion.SrgbToLinear(0.5f)).Within(1e-5f));
			Assert.That(plan.BaseColor.Y, Is.EqualTo(UnityMaterialConversion.SrgbToLinear(0.25f)).Within(1e-5f));
			Assert.That(plan.BaseColor.Z, Is.EqualTo(1.0f).Within(1e-5f));
		});
	}

	[Test]
	public void AlbedoCutout_IsTestedAgainstTheCutoffOverTheColoursAlpha()
	{
		// Albedo alpha times the colour's alpha is compared with the cutoff, so the albedo alone must fall under 0.5 / 0.8.
		var material = new UnityMaterialExport
		{
			Name = "Leaves",
			Shader = "HDRP/Lit",
			Keywords = ["_ALPHATEST_ON"],
			Floats = { ["_AlphaCutoff"] = 0.5f },
			Colors = { ["_BaseColor"] = [1.0f, 1.0f, 1.0f, 0.8f] },
			Textures = { ["_BaseColorMap"] = new UnityMaterialTextureExport { Path = LeafTexture } }
		};
		string? queriedPath = null;
		var queriedCutoff = 0.0f;

		var plan = UnityMaterialConversion.Describe(
			material,
			UnityPrefabRole.Tree,
			(path, cutoff) =>
			{
				queriedPath = path;
				queriedCutoff = cutoff;
				return true;
			});

		Assert.Multiple(() =>
		{
			Assert.That(plan.Type, Is.EqualTo(MaterialAssetType.AlphaTest));
			Assert.That(queriedPath, Is.EqualTo(LeafTexture));
			Assert.That(queriedCutoff, Is.EqualTo(0.625f).Within(1e-5f));
		});
	}

	[Test]
	public void HdrpLit_KeepsItsAlphaTestWhenNoTextureCheckIsGiven()
	{
		var material = new UnityMaterialExport
		{
			Name = "Leaves",
			Shader = "HDRP/Lit",
			Keywords = ["_ALPHATEST_ON", "_DOUBLESIDED_ON"],
			Floats = { ["_AlphaCutoff"] = 0.6f },
			Textures = { ["_BaseColorMap"] = new UnityMaterialTextureExport { Path = LeafTexture } }
		};

		var plan = UnityMaterialConversion.Describe(material);

		Assert.Multiple(() =>
		{
			Assert.That(plan.Type, Is.EqualTo(MaterialAssetType.AlphaTest));
			Assert.That(plan.AlphaCutoff, Is.EqualTo(0.6f));
			Assert.That(plan.DoubleSided, Is.True);
		});
	}

	[Test]
	public void HdrpLit_TakesItsBaseColorMapsTilingForVRunningDown()
	{
		var material = HdrpLitMaterial([2.0f, 0.5f], [0.25f, 0.125f]);

		var plan = UnityMaterialConversion.Describe(material);

		Assert.That(plan.UvOffsetScale, Is.EqualTo(new Vector4(0.25f, 0.375f, 2.0f, 0.5f)));
	}

	[TestCase(4.0f)]
	[TestCase(5.0f)]
	public void HdrpLit_MappedByWorldPosition_KeepsTheMeshsUvs(float uvBase)
	{
		var material = HdrpLitMaterial([2.0f, 2.0f], [0.0f, 0.0f]);
		material.Floats["_UVBase"] = uvBase;

		var plan = UnityMaterialConversion.Describe(material);

		Assert.Multiple(() =>
		{
			Assert.That(plan.UvOffsetScale, Is.EqualTo(new Vector4(0.0f, 0.0f, 1.0f, 1.0f)));
			Assert.That(plan.Approximations, Has.Some.Contains("world position"));
		});
	}

	[Test]
	public void VisualEngine_TakesItsMainCoordinates()
	{
		// As exported from By Coin and Blade's Shrub_02, which uses the top right quarter of its texture.
		var shrub = VisualEngineMaterial(StandardShader, LeafTexture, clip: true, cull: 0.0f);
		shrub.Vectors["_main_coord_value"] = [0.5f, 0.5f, 0.5f, 0.5f];

		var plan = UnityMaterialConversion.Describe(shrub, UnityPrefabRole.Tree, (_, _) => true);

		Assert.That(plan.UvOffsetScale, Is.EqualTo(new Vector4(0.5f, 0.0f, 0.5f, 0.5f)));
	}

	[TestCase(TextureSemantic.BaseColor, true)]
	[TestCase(TextureSemantic.BaseColorTransparent, true)]
	[TestCase(TextureSemantic.Emissive, true)]
	[TestCase(TextureSemantic.Normal, false)]
	[TestCase(TextureSemantic.MetallicRoughness, false)]
	[TestCase(TextureSemantic.Occlusion, false)]
	[TestCase(TextureSemantic.Unknown, false)]
	public void AlbedoWithOrWithoutAlpha_ImportsAsSrgb(TextureSemantic semantic, bool srgb)
	{
		Assert.That(StbImageLoader.IsSrgb(semantic), Is.EqualTo(srgb));
	}

	private static UnityMaterialExport HdrpLitMaterial(float[] scale, float[] offset)
	{
		return new UnityMaterialExport
		{
			Name = "Tiled",
			Shader = "HDRP/Lit",
			Textures =
			{
				["_BaseColorMap"] = new UnityMaterialTextureExport
				{
					Path = BarkTexture,
					Scale = scale,
					Offset = offset
				}
			}
		};
	}

	private static UnityMaterialExport VisualEngineMaterial(
		string shader,
		string albedoPath,
		bool clip,
		float cull,
		float clipValue = 0.5f)
	{
		var material = new UnityMaterialExport
		{
			Name = "Visual Engine Material",
			Shader = shader,
			Keywords = ["TVE_PIPELINE_HD"],
			Floats =
			{
				["_RenderClip"] = clip ? 1.0f : 0.0f,
				["_RenderCull"] = cull,
				["_MainAlphaClipValue"] = clipValue,
				["_AlphaCutoff"] = 0.5f,
				["_AlphaCutoffEnable"] = 0.0f,
				["_DoubleSidedEnable"] = 0.0f,
				["_SubsurfaceIntensityValue"] = 1.0f
			},
			Colors =
			{
				["_MainColor"] = [1.0f, 1.0f, 1.0f, 1.0f]
			},
			Textures =
			{
				["_MainTex"] = new UnityMaterialTextureExport { Path = albedoPath },
				["_MainAlbedoTex"] = new UnityMaterialTextureExport { Path = albedoPath }
			}
		};
		if (clip)
		{
			material.Keywords.Add("TVE_ALPHA_CLIP");
		}

		return material;
	}
}
