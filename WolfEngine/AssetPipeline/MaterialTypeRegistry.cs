namespace WolfEngine.AssetPipeline;

internal enum MaterialPropertyKind
{
	BaseColor,
	MetallicFactor,
	RoughnessFactor,
	NormalScale,
	EmissiveFactor,
	EmissiveIntensity,
	AlphaCutoff,
	DoubleSided,
	AlbedoTexture,
	OrmTexture,
	NormalTexture,
	EmissiveTexture,
	FoliageTranslucency,
	FoliageNormalMode,
	FoliageNormalBlend,
	FoliageTintVariation,
	FoliageHealthyTint,
	FoliageDryTint,
	WaterAbsorption,
	WaterFoamAmount,
	WaterNormalTiling,
	WaterRefractionStrength,
	WaterShoreFade,
	WaterFlowNormalStrength,
	TracedReflections,
	ImpostorFrames,
	ClearCoat,
	Glints
}

internal sealed class MaterialPropertyDefinition
{
	public required MaterialPropertyKind Kind { get; init; }
	public required string DisplayName { get; init; }
}

internal sealed class MaterialTypeDescriptor
{
	public required MaterialAssetType Type { get; init; }
	public required string DisplayName { get; init; }
	public required string ShaderPath { get; init; }
	public required AlphaMode RuntimeAlphaMode { get; init; }
	public required IReadOnlyList<MaterialPropertyDefinition> Properties { get; init; }
}

internal interface IMaterialTypeRegistry
{
	internal IReadOnlyList<MaterialTypeDescriptor> GetAll();
	internal MaterialTypeDescriptor GetDescriptor(MaterialAssetType type);
	internal IReadOnlyList<MaterialPropertyDefinition> GetPropertiesForMaterialType(MaterialAssetType type);
}

internal sealed class MaterialTypeRegistry : IMaterialTypeRegistry
{
	private static readonly IReadOnlyList<MaterialPropertyDefinition> SharedProperties =
	[
		new() { Kind = MaterialPropertyKind.BaseColor, DisplayName = "Base Color" },
		new() { Kind = MaterialPropertyKind.MetallicFactor, DisplayName = "Metallic" },
		new() { Kind = MaterialPropertyKind.RoughnessFactor, DisplayName = "Roughness" },
		new() { Kind = MaterialPropertyKind.NormalScale, DisplayName = "Normal Strength" },
		new() { Kind = MaterialPropertyKind.EmissiveFactor, DisplayName = "Emissive Factor" },
		new() { Kind = MaterialPropertyKind.EmissiveIntensity, DisplayName = "Emissive Intensity" },
		new() { Kind = MaterialPropertyKind.DoubleSided, DisplayName = "Double Sided" },
		new() { Kind = MaterialPropertyKind.ClearCoat, DisplayName = "Clear Coat" },
		new() { Kind = MaterialPropertyKind.Glints, DisplayName = "Glints" },
		new() { Kind = MaterialPropertyKind.AlbedoTexture, DisplayName = "Albedo" },
		new() { Kind = MaterialPropertyKind.OrmTexture, DisplayName = "ORM" },
		new() { Kind = MaterialPropertyKind.NormalTexture, DisplayName = "Normal" },
		new() { Kind = MaterialPropertyKind.EmissiveTexture, DisplayName = "Emissive" }
	];
	
	private static readonly IReadOnlyList<MaterialPropertyDefinition> AlphaTestProperties =
	[
		new() { Kind = MaterialPropertyKind.BaseColor, DisplayName = "Base Color" },
		new() { Kind = MaterialPropertyKind.MetallicFactor, DisplayName = "Metallic" },
		new() { Kind = MaterialPropertyKind.RoughnessFactor, DisplayName = "Roughness" },
		new() { Kind = MaterialPropertyKind.NormalScale, DisplayName = "Normal Strength" },
		new() { Kind = MaterialPropertyKind.EmissiveFactor, DisplayName = "Emissive Factor" },
		new() { Kind = MaterialPropertyKind.EmissiveIntensity, DisplayName = "Emissive Intensity" },
		new() { Kind = MaterialPropertyKind.AlphaCutoff, DisplayName = "Alpha Cutoff" },
		new() { Kind = MaterialPropertyKind.DoubleSided, DisplayName = "Double Sided" },
		new() { Kind = MaterialPropertyKind.ClearCoat, DisplayName = "Clear Coat" },
		new() { Kind = MaterialPropertyKind.Glints, DisplayName = "Glints" },
		new() { Kind = MaterialPropertyKind.AlbedoTexture, DisplayName = "Albedo" },
		new() { Kind = MaterialPropertyKind.OrmTexture, DisplayName = "ORM" },
		new() { Kind = MaterialPropertyKind.NormalTexture, DisplayName = "Normal" },
		new() { Kind = MaterialPropertyKind.EmissiveTexture, DisplayName = "Emissive" }
	];

	private static readonly IReadOnlyList<MaterialPropertyDefinition> AlphaBlendProperties =
	[
		new() { Kind = MaterialPropertyKind.TracedReflections, DisplayName = "Traced Reflections" },
		new() { Kind = MaterialPropertyKind.BaseColor, DisplayName = "Base Color" },
		new() { Kind = MaterialPropertyKind.MetallicFactor, DisplayName = "Metallic" },
		new() { Kind = MaterialPropertyKind.RoughnessFactor, DisplayName = "Roughness" },
		new() { Kind = MaterialPropertyKind.NormalScale, DisplayName = "Normal Strength" },
		new() { Kind = MaterialPropertyKind.EmissiveFactor, DisplayName = "Emissive Factor" },
		new() { Kind = MaterialPropertyKind.EmissiveIntensity, DisplayName = "Emissive Intensity" },
		new() { Kind = MaterialPropertyKind.DoubleSided, DisplayName = "Double Sided" },
		new() { Kind = MaterialPropertyKind.ClearCoat, DisplayName = "Clear Coat" },
		new() { Kind = MaterialPropertyKind.AlbedoTexture, DisplayName = "Albedo" },
		new() { Kind = MaterialPropertyKind.OrmTexture, DisplayName = "ORM" },
		new() { Kind = MaterialPropertyKind.NormalTexture, DisplayName = "Normal" },
		new() { Kind = MaterialPropertyKind.EmissiveTexture, DisplayName = "Emissive" }
	];

	// Foliage is always double-sided, so it has no Double Sided toggle.
	private static readonly IReadOnlyList<MaterialPropertyDefinition> FoliageProperties =
	[
		new() { Kind = MaterialPropertyKind.BaseColor, DisplayName = "Base Color" },
		new() { Kind = MaterialPropertyKind.MetallicFactor, DisplayName = "Metallic" },
		new() { Kind = MaterialPropertyKind.RoughnessFactor, DisplayName = "Roughness" },
		new() { Kind = MaterialPropertyKind.NormalScale, DisplayName = "Normal Strength" },
		new() { Kind = MaterialPropertyKind.EmissiveFactor, DisplayName = "Emissive Factor" },
		new() { Kind = MaterialPropertyKind.EmissiveIntensity, DisplayName = "Emissive Intensity" },
		new() { Kind = MaterialPropertyKind.AlphaCutoff, DisplayName = "Alpha Cutoff" },
		new() { Kind = MaterialPropertyKind.FoliageTranslucency, DisplayName = "Translucency" },
		new() { Kind = MaterialPropertyKind.FoliageNormalMode, DisplayName = "Normal Mode" },
		new() { Kind = MaterialPropertyKind.FoliageNormalBlend, DisplayName = "Normal Blend" },
		new() { Kind = MaterialPropertyKind.FoliageTintVariation, DisplayName = "Tint Variation" },
		new() { Kind = MaterialPropertyKind.FoliageHealthyTint, DisplayName = "Healthy Tint" },
		new() { Kind = MaterialPropertyKind.FoliageDryTint, DisplayName = "Dry Tint" },
		new() { Kind = MaterialPropertyKind.AlbedoTexture, DisplayName = "Albedo" },
		new() { Kind = MaterialPropertyKind.OrmTexture, DisplayName = "ORM" },
		new() { Kind = MaterialPropertyKind.NormalTexture, DisplayName = "Normal" },
		new() { Kind = MaterialPropertyKind.EmissiveTexture, DisplayName = "Emissive" }
	];

	// Water's colour is the light it scatters back, its albedo the foam and its normal the ripples. It is always
	// two-sided and never metallic or emissive.
	private static readonly IReadOnlyList<MaterialPropertyDefinition> WaterProperties =
	[
		new() { Kind = MaterialPropertyKind.TracedReflections, DisplayName = "Traced Reflections" },
		new() { Kind = MaterialPropertyKind.BaseColor, DisplayName = "Scatter Color" },
		new() { Kind = MaterialPropertyKind.RoughnessFactor, DisplayName = "Roughness" },
		new() { Kind = MaterialPropertyKind.NormalScale, DisplayName = "Normal Strength" },
		new() { Kind = MaterialPropertyKind.WaterAbsorption, DisplayName = "Absorption Per Meter" },
		new() { Kind = MaterialPropertyKind.WaterFoamAmount, DisplayName = "Foam Amount" },
		new() { Kind = MaterialPropertyKind.WaterNormalTiling, DisplayName = "Normal Tiling" },
		new() { Kind = MaterialPropertyKind.WaterRefractionStrength, DisplayName = "Refraction Strength" },
		new() { Kind = MaterialPropertyKind.WaterShoreFade, DisplayName = "Shore Fade" },
		new() { Kind = MaterialPropertyKind.WaterFlowNormalStrength, DisplayName = "Flow Normal Strength" },
		new() { Kind = MaterialPropertyKind.AlbedoTexture, DisplayName = "Foam" },
		new() { Kind = MaterialPropertyKind.NormalTexture, DisplayName = "Normal" }
	];

	// An impostor's textures and frames are written by the baker; only its factors and cutoff are tuned by hand.
	private static readonly IReadOnlyList<MaterialPropertyDefinition> ImpostorProperties =
	[
		new() { Kind = MaterialPropertyKind.BaseColor, DisplayName = "Base Color" },
		new() { Kind = MaterialPropertyKind.MetallicFactor, DisplayName = "Metallic" },
		new() { Kind = MaterialPropertyKind.RoughnessFactor, DisplayName = "Roughness" },
		new() { Kind = MaterialPropertyKind.AlphaCutoff, DisplayName = "Alpha Cutoff" },
		new() { Kind = MaterialPropertyKind.ImpostorFrames, DisplayName = "Frames" },
		new() { Kind = MaterialPropertyKind.AlbedoTexture, DisplayName = "Albedo and Coverage" },
		new() { Kind = MaterialPropertyKind.OrmTexture, DisplayName = "ORM and Translucency" },
		new() { Kind = MaterialPropertyKind.NormalTexture, DisplayName = "Normal and Depth" }
	];

	private readonly IReadOnlyList<MaterialTypeDescriptor> _descriptors =
	[
		new()
		{
			Type = MaterialAssetType.Opaque,
			DisplayName = "Opaque",
			ShaderPath = "gbuffer.slang",
			RuntimeAlphaMode = AlphaMode.Opaque,
			Properties = SharedProperties
		},
		new()
		{
			Type = MaterialAssetType.AlphaTest,
			DisplayName = "AlphaTest",
			ShaderPath = "gbuffer.slang",
			RuntimeAlphaMode = AlphaMode.AlphaTest,
			Properties = AlphaTestProperties
		},
		new()
		{
			Type = MaterialAssetType.AlphaBlend,
			DisplayName = "AlphaBlend",
			ShaderPath = "gbuffer.slang",
			RuntimeAlphaMode = AlphaMode.AlphaBlend,
			Properties = AlphaBlendProperties
		},
		new()
		{
			Type = MaterialAssetType.Foliage,
			DisplayName = "Foliage",
			ShaderPath = "gbuffer.slang",
			RuntimeAlphaMode = AlphaMode.AlphaTest,
			Properties = FoliageProperties
		},
		new()
		{
			Type = MaterialAssetType.Water,
			DisplayName = "Water",
			ShaderPath = "transparent_forward.slang",
			RuntimeAlphaMode = AlphaMode.AlphaBlend,
			Properties = WaterProperties
		},
		new()
		{
			Type = MaterialAssetType.Impostor,
			DisplayName = "Impostor",
			ShaderPath = "impostor_gbuffer.slang",
			RuntimeAlphaMode = AlphaMode.AlphaTest,
			Properties = ImpostorProperties
		}
	];

	IReadOnlyList<MaterialTypeDescriptor> IMaterialTypeRegistry.GetAll() => _descriptors;

	MaterialTypeDescriptor IMaterialTypeRegistry.GetDescriptor(MaterialAssetType type)
	{
		for (var i = 0; i < _descriptors.Count; i++)
		{
			if (_descriptors[i].Type == type)
			{
				return _descriptors[i];
			}
		}

		throw new InvalidOperationException($"Unsupported material asset type '{type}'.");
	}

	IReadOnlyList<MaterialPropertyDefinition> IMaterialTypeRegistry.GetPropertiesForMaterialType(MaterialAssetType type)
	{
		IMaterialTypeRegistry registry = this;

		return registry.GetDescriptor(type).Properties;
	}
}
