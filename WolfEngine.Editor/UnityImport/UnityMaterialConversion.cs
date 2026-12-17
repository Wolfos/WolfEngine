using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UnityImport;

/// <summary>How a Unity mask map becomes an ORM map: each channel remapped from 0..1 into its range.</summary>
internal sealed record UnityMaskConversion(
	string Path,
	Vector2 MetallicRange,
	Vector2 OcclusionRange,
	Vector2 SmoothnessRange);

/// <summary>What a prefab is in the scene, which decides how its foliage materials shade and move.</summary>
internal enum UnityPrefabRole
{
	/// <summary>A tree, bush or prop: leaves sway with the tree and shade as one crown.</summary>
	Tree = 0,

	/// <summary>Terrain detail such as grass, ferns and flowers: plants bend from their base and shade like the ground.</summary>
	GroundCover = 1
}

/// <summary>A Unity material as a WolfEngine material, before any texture is written.</summary>
/// <param name="BaseColor">Linear RGBA.</param>
/// <param name="UvOffsetScale">The UV offset in XY and scale in ZW, for UVs whose V runs down, as the exporter writes them.</param>
/// <param name="Foliage">The foliage shading settings, for a <see cref="MaterialAssetType.Foliage"/> material; null otherwise.</param>
/// <param name="Wind">How the material moves in the scene's wind.</param>
/// <param name="Approximations">What the WolfEngine material leaves out or simplifies, for the import report.</param>
internal sealed record UnityMaterialPlan(
	string Name,
	MaterialAssetType Type,
	float AlphaCutoff,
	bool DoubleSided,
	Vector4 BaseColor,
	Vector4 UvOffsetScale,
	float NormalScale,
	float MetallicFactor,
	float RoughnessFactor,
	string? AlbedoPath,
	string? NormalPath,
	UnityMaskConversion? Mask,
	FoliageMaterialSettings? Foliage,
	MaterialWind Wind,
	IReadOnlyList<string> Approximations);

/// <summary>
/// Reads a Unity material's exported properties as a WolfEngine material. HDRP Lit, Layered Lit and NatureManufacture's
/// foliage, bark and cover shaders follow HDRP Lit's property names, optionally with a layer prefix
/// (<c>_TrunkBaseColorMap</c>, <c>_BaseNormalMap</c>) or a layer suffix (<c>_BaseColorMap0</c>). The first layer is found
/// from the textures present and converted; other layers are reported as approximations. The Visual Engine's geometry
/// shaders name their main layer <c>_Main</c> and keep their render settings apart; see <see cref="IsVisualEngine"/>.
/// </summary>
/// <remarks>
/// HDRP mask maps hold metallic, occlusion, a detail mask and smoothness in R, G, B and A, each remapped into the
/// material's range. With no mask map, the material's metallic and smoothness values are used as factors.
/// </remarks>
internal static class UnityMaterialConversion
{
	private const string VisualEngineGeometryShaderPrefix = "BOXOPHOBIC/The Visual Engine/Geometry/";

	/// <param name="albedoCutsOut">
	/// Whether the albedo texture at a Unity path has a texel whose alpha falls under a cutoff. An alpha-tested material
	/// whose albedo never cuts out draws as opaque, which renders the same at less cost and keeps bark that shares a
	/// leaf shader from shading as foliage. Null assumes every albedo cuts out.
	/// </param>
	public static UnityMaterialPlan Describe(
		UnityMaterialExport material,
		UnityPrefabRole role = UnityPrefabRole.Tree,
		Func<string, float, bool>? albedoCutsOut = null)
	{
		ArgumentNullException.ThrowIfNull(material);

		var approximations = new List<string>();
		var visualEngine = IsVisualEngine(material);
		var layer = FindLayer(material);
		var albedo = FindTexture(material, layer.Name("BaseColorMap"), "_BaseColorMap", "_MainAlbedoTex", "_MainTex", "_BaseMap");
		var normal = FindTexture(material, layer.Name("NormalMap"), "_NormalMap", "_MainNormalTex", "_BumpMap");
		var mask = FindTexture(material, layer.Name("MaskMap"), "_MaskMap");

		var linearColor = FindBaseColor(material, layer, visualEngine);

		var alphaTest = visualEngine
			? material.Keywords.Contains("TVE_ALPHA_CLIP") || FindFloat(material, "_RenderClip") > 0.5f
			: material.Keywords.Contains("_ALPHATEST_ON") || FindFloat(material, "_AlphaCutoffEnable") > 0.5f;
		var alphaCutoff = visualEngine
			? FindFloat(material, "_MainAlphaClipValue", "_AlphaCutoff", "_Cutoff") ?? 0.5f
			: FindFloat(material, "_AlphaCutoff", "_Cutoff") ?? 0.5f;
		if (alphaTest && albedoCutsOut is not null && CutsOut(albedo, linearColor.W, alphaCutoff, albedoCutsOut) == false)
		{
			alphaTest = false;
		}

		var transparent = FindFloat(material, "_SurfaceType") > 0.5f;
		var type = transparent
			? MaterialAssetType.AlphaBlend
			: alphaTest ? MaterialAssetType.AlphaTest : MaterialAssetType.Opaque;
		// The Visual Engine's cull setting is 0 for off, 1 for front and 2 for back; its HDRP double-sided properties
		// stay at their defaults.
		var doubleSided = visualEngine
			? FindFloat(material, "_RenderCull") is 0.0f
			: material.Keywords.Contains("_DOUBLESIDED_ON") ||
			  FindFloat(material, "_DoubleSidedEnable") > 0.5f;

		UnityMaskConversion? maskConversion = null;
		var metallicFactor = 1.0f;
		var roughnessFactor = 1.0f;
		if (mask is not null)
		{
			maskConversion = new UnityMaskConversion(
				mask.Path,
				FindRange(material, layer, "Metallic"),
				FindRange(material, layer, "AO"),
				FindRange(material, layer, "Smoothness"));
		}
		else
		{
			metallicFactor = FindFloat(material, layer.Name("Metallic"), "_Metallic", "_MainMetallicValue") ?? 0.0f;
			roughnessFactor = 1.0f - (FindFloat(material, layer.Name("Smoothness"), "_Smoothness", "_Glossiness", "_MainSmoothnessValue") ?? 0.5f);
		}

		var uvOffsetScale = DescribeUvs(material, visualEngine, albedo, approximations);

		if (layer.OtherLayers.Count > 0)
		{
			approximations.Add($"only the {layer.Description} layer is converted; {string.Join(", ", layer.OtherLayers)} left out");
		}

		var shader = material.Shader ?? string.Empty;
		var isFoliage = shader.EndsWith("/Foliage/Foliage", StringComparison.Ordinal) ||
		                shader.EndsWith("/Foliage/Cross", StringComparison.Ordinal);
		var isBark = shader.EndsWith("/Foliage/Bark", StringComparison.Ordinal);
		FoliageMaterialSettings? foliage = null;
		if (isFoliage)
		{
			type = MaterialAssetType.Foliage;
			foliage = DescribeFoliage(material, role, linearColor);
		}
		else if (visualEngine && type == MaterialAssetType.AlphaTest && doubleSided)
		{
			type = MaterialAssetType.Foliage;
			foliage = DescribeVisualEngineFoliage(material, role);
		}
		else if (material.Colors.ContainsKey("_DryColor") && material.Colors.ContainsKey("_HealthyColor"))
		{
			approximations.Add("tinted with the healthy colour only; Unity varies it towards the dry colour per instance");
		}

		if (visualEngine)
		{
			approximations.Add("The Visual Engine's wind, colour variation, dryness, overlay and subsurface colour are left out");
		}

		var wind = DescribeWind(material, role, isFoliage, isBark);

		return new UnityMaterialPlan(
			material.Name,
			type,
			alphaCutoff,
			doubleSided,
			linearColor,
			uvOffsetScale,
			FindFloat(material, layer.Name("NormalScale"), "_NormalScale", "_BumpScale", "_MainNormalValue") ?? 1.0f,
			metallicFactor,
			roughnessFactor,
			albedo?.Path,
			normal?.Path,
			maskConversion,
			foliage,
			wind,
			approximations);
	}

	/// <summary>
	/// The material's UV offset and scale. HDRP Lit maps every texture by its base colour map's tiling and offset; the
	/// Visual Engine's shaders by a vector of their own.
	/// </summary>
	private static Vector4 DescribeUvs(
		UnityMaterialExport material,
		bool visualEngine,
		UnityMaterialTextureExport? albedo,
		List<string> approximations)
	{
		var identity = new Vector4(0.0f, 0.0f, 1.0f, 1.0f);
		if (visualEngine)
		{
			// The resolved vector: _MainCoordValue may hold the scale's inverse, depending on _MainCoordMode.
			return material.Vectors.TryGetValue("_main_coord_value", out var coords) && coords.Length >= 4
				? ConvertUvs(new Vector2(coords[0], coords[1]), new Vector2(coords[2], coords[3]))
				: identity;
		}

		// 4 is planar and 5 triplanar, which take their UVs from the position in the world rather than from the mesh.
		if (FindFloat(material, "_UVBase") is 4.0f or 5.0f)
		{
			approximations.Add("mapped by world position in Unity (planar or triplanar); drawn with the mesh's own UVs");

			return identity;
		}

		return albedo is { Scale.Length: >= 2, Offset.Length: >= 2 }
			? ConvertUvs(new Vector2(albedo.Scale[0], albedo.Scale[1]), new Vector2(albedo.Offset[0], albedo.Offset[1]))
			: identity;
	}

	/// <summary>
	/// Unity's V runs up and the exported meshes' runs down. With <c>v = 1 - unityV</c>, sampling Unity's
	/// <c>unityV * scale + offset</c> takes <c>v * scale + (1 - scale - offset)</c>.
	/// </summary>
	private static Vector4 ConvertUvs(Vector2 scale, Vector2 offset)
	{
		return new Vector4(offset.X, 1.0f - scale.Y - offset.Y, scale.X, scale.Y);
	}

	/// <summary>
	/// NatureManufacture's foliage and cross shaders as the foliage shading model. Their thickness (0 thin, 1 thick)
	/// lowers translucency. The base colour is already the healthy colour, so the tints are white and the dry colour
	/// relative to it, varied fully per instance as Unity does.
	/// </summary>
	private static FoliageMaterialSettings DescribeFoliage(UnityMaterialExport material, UnityPrefabRole role, Vector4 linearHealthy)
	{
		var thickness = Math.Clamp(FindFloat(material, "_Thickness") ?? 0.5f, 0.0f, 1.0f);
		var settings = new FoliageMaterialSettings
		{
			Translucency = 0.6f * (1.0f - (0.5f * thickness)),
			NormalMode = role == UnityPrefabRole.GroundCover ? FoliageNormalMode.Up : FoliageNormalMode.Spherical,
			NormalBlend = role == UnityPrefabRole.GroundCover ? 0.7f : 0.5f
		};

		if (FindColor(material, "_DryColor") is { } dry && material.Colors.ContainsKey("_HealthyColor"))
		{
			settings.TintVariation = 1.0f;
			settings.HealthyTint = ColorRGBA.White;
			settings.DryTint = new ColorRGBA(
				Ratio(SrgbToLinear(dry.X), linearHealthy.X),
				Ratio(SrgbToLinear(dry.Y), linearHealthy.Y),
				Ratio(SrgbToLinear(dry.Z), linearHealthy.Z),
				1.0f);
		}

		return settings;
	}

	/// <summary>
	/// The Visual Engine's alpha-clipped, two-sided leaves, branch cards and grass as the foliage shading model. Its
	/// subsurface shaders light leaves from behind by their subsurface intensity, on the scale NatureManufacture's thin
	/// leaves use; its standard shaders let no light through.
	/// </summary>
	private static FoliageMaterialSettings DescribeVisualEngineFoliage(UnityMaterialExport material, UnityPrefabRole role)
	{
		var subsurface = material.Keywords.Contains("TVE_SUBSURFACE")
			? Math.Clamp(FindFloat(material, "_SubsurfaceIntensityValue") ?? 1.0f, 0.0f, 1.0f)
			: 0.0f;

		return new FoliageMaterialSettings
		{
			Translucency = 0.6f * subsurface,
			NormalMode = role == UnityPrefabRole.GroundCover ? FoliageNormalMode.Up : FoliageNormalMode.Spherical,
			NormalBlend = role == UnityPrefabRole.GroundCover ? 0.7f : 0.5f
		};
	}

	/// <summary>
	/// Whether the albedo's alpha, times the base colour's, falls under the cutoff anywhere. Without an albedo the base
	/// colour's alpha alone decides.
	/// </summary>
	private static bool CutsOut(
		UnityMaterialTextureExport? albedo,
		float colorAlpha,
		float cutoff,
		Func<string, float, bool> albedoCutsOut)
	{
		if (cutoff <= 0.0f) return false;
		if (colorAlpha < cutoff) return true;
		if (albedo is null) return false;

		return albedoCutsOut(albedo.Path, cutoff / colorAlpha);
	}

	/// <summary>
	/// The Visual Engine's geometry shaders, which Synty trees and grass were converted to. They keep HDRP's alpha-test and
	/// double-sided properties at their defaults and alpha clip, cull and tint through their own render and main-layer
	/// settings.
	/// </summary>
	public static bool IsVisualEngine(UnityMaterialExport material)
	{
		ArgumentNullException.ThrowIfNull(material);

		return material.Shader?.StartsWith(VisualEngineGeometryShaderPrefix, StringComparison.Ordinal) == true;
	}

	private static float Ratio(float value, float reference)
	{
		return reference > 1e-4f ? Math.Clamp(value / reference, 0.0f, 1.0f) : 1.0f;
	}

	/// <summary>
	/// Leaves and cross cards sway with their tree and flutter; bark sways without fluttering so trunks carry the
	/// crown; ground cover bends from its base. The pack's <c>_no_wind</c> variants stay still.
	/// </summary>
	private static MaterialWind DescribeWind(UnityMaterialExport material, UnityPrefabRole role, bool isFoliage, bool isBark)
	{
		if ((isFoliage || isBark) == false ||
		    material.Name.Contains("no_wind", StringComparison.OrdinalIgnoreCase))
		{
			return new MaterialWind();
		}

		if (isBark)
		{
			return new MaterialWind
			{
				Mode = WindMode.Tree,
				FlutterScale = 0.0f
			};
		}

		return new MaterialWind
		{
			Mode = role == UnityPrefabRole.GroundCover ? WindMode.Grass : WindMode.Tree
		};
	}

	/// <summary>
	/// The base colour in linear RGB. Unity stores a colour property in sRGB and linearises it for the shader, except one
	/// the shader declares <c>[HDR]</c>, which it stores and passes on linear. The Visual Engine's geometry shaders
	/// declare <c>_MainColor</c> HDR, so it is used as it is; linearising it again darkened a mid-tone tint about fivefold,
	/// turning By Coin and Blade's golden dune grass dark olive.
	/// </summary>
	private static Vector4 FindBaseColor(UnityMaterialExport material, LayerNaming layer, bool visualEngine)
	{
		if (visualEngine && FindColor(material, "_MainColor") is { } hdrColor) return hdrColor;

		var color = FindColor(material, layer.Name("BaseColor"), "_HealthyColor", "_BaseColor", "_MainColor", "_Color") ?? Vector4.One;

		return new Vector4(SrgbToLinear(color.X), SrgbToLinear(color.Y), SrgbToLinear(color.Z), color.W);
	}

	public static float SrgbToLinear(float value)
	{
		return value <= 0.04045f
			? value / 12.92f
			: MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
	}

	/// <summary>The layer the material's base colour map belongs to, and which other layers it has.</summary>
	private static LayerNaming FindLayer(UnityMaterialExport material)
	{
		var textures = material.Textures.Keys.ToList();
		if (material.Textures.ContainsKey("_TrunkBaseColorMap"))
		{
			var others = textures.Any(name => name.StartsWith("_Bark", StringComparison.Ordinal)) ? new List<string> { "bark" } : [];
			return new LayerNaming("Trunk", string.Empty, "trunk", others);
		}

		if (material.Textures.ContainsKey("_BaseColorMap0"))
		{
			var others = Enumerable.Range(1, 3)
				.Where(index => material.Textures.ContainsKey($"_BaseColorMap{index}"))
				.Select(index => $"layer {index}")
				.ToList();
			return new LayerNaming(string.Empty, "0", "first", others);
		}

		if (material.Textures.ContainsKey("_BaseNormalMap") || material.Textures.ContainsKey("_BaseMaskMap"))
		{
			var others = textures.Any(name => name.StartsWith("_Cover", StringComparison.Ordinal)) ||
			             material.Colors.ContainsKey("_CoverBaseColor")
				? new List<string> { "the top cover" }
				: [];
			return new LayerNaming("Base", string.Empty, "base", others);
		}

		return new LayerNaming(string.Empty, string.Empty, "only", []);
	}

	private static Vector2 FindRange(UnityMaterialExport material, LayerNaming layer, string channel)
	{
		var min = FindFloat(material, layer.Name($"{channel}RemapMin"), $"_{channel}RemapMin") ?? 0.0f;
		var max = FindFloat(material, layer.Name($"{channel}RemapMax"), $"_{channel}RemapMax") ?? 1.0f;

		return new Vector2(min, max);
	}

	private static UnityMaterialTextureExport? FindTexture(UnityMaterialExport material, params string[] names)
	{
		foreach (var name in names)
		{
			if (material.Textures.TryGetValue(name, out var texture) && string.IsNullOrWhiteSpace(texture.Path) == false)
			{
				return texture;
			}
		}

		return null;
	}

	private static Vector4? FindColor(UnityMaterialExport material, params string[] names)
	{
		foreach (var name in names)
		{
			if (material.Colors.TryGetValue(name, out var color) && color.Length >= 4)
			{
				return new Vector4(color[0], color[1], color[2], color[3]);
			}
		}

		return null;
	}

	private static float? FindFloat(UnityMaterialExport material, params string[] names)
	{
		foreach (var name in names)
		{
			if (material.Floats.TryGetValue(name, out var value))
			{
				return value;
			}
		}

		return null;
	}

	/// <param name="Prefix">Inserted after the underscore: <c>Trunk</c> gives <c>_TrunkNormalMap</c>.</param>
	/// <param name="Suffix">Appended: <c>0</c> gives <c>_NormalMap0</c>.</param>
	private sealed record LayerNaming(string Prefix, string Suffix, string Description, List<string> OtherLayers)
	{
		public string Name(string property) => $"_{Prefix}{property}{Suffix}";
	}
}
