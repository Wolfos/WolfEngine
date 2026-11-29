using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class TransparentReflectionTests
{
	[TestCase(AlphaMode.AlphaBlend, true, true)]
	[TestCase(AlphaMode.AlphaBlend, false, false)]
	[TestCase(AlphaMode.Opaque, true, false)]
	[TestCase(AlphaMode.AlphaTest, true, false)]
	public void MaterialFlag_IsSetOnlyForTransparentMaterialsThatAskForIt(AlphaMode alphaMode, bool requested, bool expected)
	{
		var material = new Material("glass")
		{
			AlphaMode = alphaMode,
			TracedReflections = requested
		};

		var flags = GpuMaterialFlags.FromMaterial(material);

		Assert.That((flags & GpuMaterialFlags.TracedReflections) != 0, Is.EqualTo(expected));
	}

	[TestCase(MaterialAssetType.AlphaBlend, true)]
	[TestCase(MaterialAssetType.Water, true)]
	[TestCase(MaterialAssetType.Opaque, false)]
	[TestCase(MaterialAssetType.Foliage, false)]
	public void MaterialAsset_TracesOnlyForTransparentTypes(MaterialAssetType type, bool expected)
	{
		var asset = new MaterialAsset
		{
			MaterialType = type,
			TracedReflections = true
		};

		Assert.That(asset.UsesTracedReflections(), Is.EqualTo(expected));
	}
}
