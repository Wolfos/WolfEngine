using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;
using WolfEngine.Runtime;

namespace WolfEngine.Tests;

/// <summary>
/// A built game creates its materials from the cooked material asset rather than through the editor's resolver, so
/// every surface setting the editor applies must be read on this path too.
/// </summary>
public sealed class RuntimeMaterialTests
{
	private static readonly Guid MaterialId = Guid.Parse("3a7e0000-0000-0000-0000-000000000001");

	[Test]
	public void Load_KeepsTheCookedMaterialsUvOffsetAndScale()
	{
		// An atlas material that shows one quarter of its texture, as detail foliage cut from an atlas does. Without
		// the offset and scale, every quad shows the whole atlas.
		var asset = new MaterialAsset
		{
			MaterialType = MaterialAssetType.Foliage,
			DoubleSided = true,
			UvOffsetScale = new Vector4(0.5f, 0.0f, 0.5f, 0.5f)
		};

		var material = LoadCooked(asset);

		Assert.That(material.UvOffsetScale, Is.EqualTo(new Vector4(0.5f, 0.0f, 0.5f, 0.5f)));
		Assert.That(material.DoubleSided, Is.True);
		Assert.That(material.Foliage, Is.Not.Null);
	}

	private static Material LoadCooked(MaterialAsset asset)
	{
		var root = Path.Combine(Path.GetTempPath(), "RuntimeMaterialTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			var packPath = Path.Combine(root, "materials.wolfpack");
			WolfPackFile.Write(packPath,
			[
				new WolfPackSource(
					MaterialId,
					nameof(AssetType.Material),
					JsonSerializer.SerializeToUtf8Bytes(asset, AssetJson.SerializerOptions),
					[])
			]);

			var packBytes = File.ReadAllBytes(packPath);
			var manifestPath = Path.Combine(root, "bootstrap.wolfmanifest");
			File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(new WolfBootstrapManifest
			{
				Target = "test",
				Packs =
				[
					new WolfManifestPack
					{
						Name = "materials",
						FileName = "materials.wolfpack",
						ByteSize = packBytes.Length,
						Sha256 = Convert.ToHexString(SHA256.HashData(packBytes))
					}
				]
			}, AssetJson.SerializerOptions));

			using var catalog = new WolfPackCatalog(manifestPath);
			var store = new RuntimeAssetStore(catalog, null!, new CpuMaterialFactory(), new MaterialTypeRegistry());

			return store.Load<Material>(MaterialId)
			       ?? throw new InvalidOperationException("The cooked material did not load.");
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}

	/// <summary>Builds the material as <see cref="MaterialFactory"/> does, without creating its GPU resources.</summary>
	private sealed class CpuMaterialFactory : IMaterialFactory
	{
		public Material GetMaterial(
			string shader,
			ColorRGBA color,
			float metallicFactor = 1.0f,
			float roughnessFactor = 1.0f,
			float normalScale = 1.0f,
			Vector3? emissiveFactor = null,
			float emissiveIntensity = 1.0f,
			Texture? albedoTexture = null,
			Texture? ormTexture = null,
			Texture? normalTexture = null,
			Texture? emissiveTexture = null,
			AlphaMode alphaMode = AlphaMode.Opaque,
			float alphaCutoff = 0.5f,
			Vector4? uvOffsetScale = null,
			bool doubleSided = false,
			FoliageShading? foliage = null,
			MaterialWind? wind = null,
			WaterShading? water = null,
			bool tracedReflections = false,
			ImpostorShading? impostor = null,
			ClearCoatShading? clearCoat = null,
			GlintShading? glints = null)
		{
			return new Material(shader)
			{
				Color = color,
				UvOffsetScale = uvOffsetScale ?? new Vector4(0.0f, 0.0f, 1.0f, 1.0f),
				AlphaMode = alphaMode,
				AlphaCutoff = alphaCutoff,
				DoubleSided = doubleSided,
				Foliage = foliage,
				Water = water,
				Impostor = impostor,
				ClearCoat = clearCoat,
				Glints = glints,
				TracedReflections = tracedReflections,
				Wind = wind ?? new MaterialWind()
			};
		}
	}
}
