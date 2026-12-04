using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Editor.Tooling.Impostors;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class ImpostorTests
{
	[TestCase(ImpostorProjection.Hemisphere)]
	[TestCase(ImpostorProjection.Sphere)]
	public void Octahedron_EncodeThenDecode_ReturnsTheSameDirection(ImpostorProjection projection)
	{
		// The full octahedron's four corners are all straight down, so compare directions rather than grid points.
		for (var y = 0; y <= 10; y++)
		{
			for (var x = 0; x <= 10; x++)
			{
				var direction = ImpostorOctahedron.Decode(new Vector2(x / 10.0f, y / 10.0f), projection);
				var again = ImpostorOctahedron.Decode(ImpostorOctahedron.Encode(direction, projection), projection);

				Assert.That(direction.Length(), Is.EqualTo(1.0f).Within(1e-5f));
				Assert.That(Vector3.Distance(direction, again), Is.LessThan(1e-4f), $"{direction} came back as {again}.");
			}
		}
	}

	[Test]
	public void Octahedron_HemisphereFramesCoverTheHorizonAndStraightUp()
	{
		var corner = ImpostorOctahedron.GetFrameDirection(0, 0, 12, ImpostorProjection.Hemisphere);
		var centre = ImpostorOctahedron.Decode(new Vector2(0.5f), ImpostorProjection.Hemisphere);

		Assert.That(corner.Y, Is.EqualTo(0.0f).Within(1e-5f));
		Assert.That(centre.Y, Is.EqualTo(1.0f).Within(1e-5f));
	}

	[Test]
	public void Octahedron_ViewingAlongAFrame_SelectsOnlyThatFrame()
	{
		var direction = ImpostorOctahedron.GetFrameDirection(4, 7, 12, ImpostorProjection.Hemisphere);

		var selection = ImpostorOctahedron.SelectFrames(direction, 12, ImpostorProjection.Hemisphere);

		Assert.That(selection.First, Is.EqualTo((4, 7)));
		Assert.That(selection.Weights.X, Is.EqualTo(1.0f).Within(1e-4f));
	}

	[Test]
	public void Octahedron_FrameWeightsAreBarycentric()
	{
		var random = new Random(3);
		for (var i = 0; i < 200; i++)
		{
			var direction = Vector3.Normalize(new Vector3(
				random.NextSingle() * 2.0f - 1.0f,
				random.NextSingle(),
				random.NextSingle() * 2.0f - 1.0f));

			var selection = ImpostorOctahedron.SelectFrames(direction, 9, ImpostorProjection.Hemisphere);

			Assert.That(selection.Weights.X + selection.Weights.Y + selection.Weights.Z, Is.EqualTo(1.0f).Within(1e-5f));
			Assert.That(selection.Weights.X, Is.GreaterThanOrEqualTo(0.0f));
			Assert.That(selection.Weights.Y, Is.GreaterThanOrEqualTo(0.0f));
			Assert.That(selection.Weights.Z, Is.GreaterThanOrEqualTo(0.0f));
		}
	}

	[Test]
	public void Baker_FrameFromAbove_SeesTheTopFaceFacingUpAtItsDepth()
	{
		var result = ImpostorBaker.Bake([CreateBox(new Vector3(1.0f, 0.5f, 1.0f), Vector4.One)], SmallSettings());
		var frameResolution = result.AlbedoAlpha.Width * result.AtlasCoverage / result.FramesPerSide;
		var centreFrame = (result.FramesPerSide - 1) / 2;
		// The hemisphere's centre frame looks straight down only for an odd frame count, so use one.
		Assert.That(result.FramesPerSide % 2, Is.EqualTo(1));

		var texelX = (int)((centreFrame + 0.5f) * frameResolution);
		var texelY = (int)((centreFrame + 0.5f) * frameResolution);
		var albedo = result.AlbedoAlpha[texelX, texelY];
		var normalDepth = result.NormalDepth[texelX, texelY];
		var normal = new Vector3(normalDepth.R, normalDepth.G, normalDepth.B) / 255.0f * 2.0f - Vector3.One;
		var height = normalDepth.A / 255.0f * 2.0f - 1.0f;

		Assert.That(albedo.A, Is.EqualTo(255));
		Assert.That(normal.Y, Is.GreaterThan(0.98f));
		Assert.That(height, Is.EqualTo(0.5f / result.Radius).Within(0.02f));
		Assert.That(result.Center, Is.EqualTo(Vector3.Zero));
	}

	[Test]
	public void Baker_NormalsAgainstTheWinding_AreKeptOnTheFrontFace()
	{
		// Foliage cards often carry normals that disagree with their winding. The rasteriser still treats the
		// clockwise side as the front and the G-buffer keeps that face's normal as it is, so the bake must too.
		var box = CreateBox(new Vector3(1.0f, 0.5f, 1.0f), Vector4.One);
		var inward = new ImpostorBakeMesh
		{
			Positions = box.Mesh.Positions,
			Normals = box.Mesh.Normals.Select(normal => -normal).ToArray(),
			Uvs = box.Mesh.Uvs,
			Indices = box.Mesh.Indices
		};

		var result = ImpostorBaker.Bake([box with { Mesh = inward }], SmallSettings());

		var frameResolution = result.AlbedoAlpha.Width * result.AtlasCoverage / result.FramesPerSide;
		var centreFrame = (result.FramesPerSide - 1) / 2;
		var texelX = (int)((centreFrame + 0.5f) * frameResolution);
		var texelY = (int)((centreFrame + 0.5f) * frameResolution);
		var normalDepth = result.NormalDepth[texelX, texelY];
		var normal = new Vector3(normalDepth.R, normalDepth.G, normalDepth.B) / 255.0f * 2.0f - Vector3.One;

		Assert.That(result.AlbedoAlpha[texelX, texelY].A, Is.EqualTo(255), "The top face winds toward the viewer above, so it is not culled.");
		Assert.That(normal.Y, Is.LessThan(-0.98f));
	}

	[Test]
	public void Baker_CoverageAndDilation_LeaveTheBackgroundTransparentButColoured()
	{
		var colour = new Vector4(0.2f, 0.6f, 0.1f, 1.0f);

		var result = ImpostorBaker.Bake([CreateBox(new Vector3(0.3f, 0.3f, 0.3f), colour)], SmallSettings());

		var corner = result.AlbedoAlpha[0, 0];
		Assert.That(corner.A, Is.EqualTo(0));
		Assert.That(corner.G, Is.GreaterThan(corner.R), "The background should take the object's colour, not black.");
		Assert.That(result.Coverage, Is.GreaterThan(0.05f).And.LessThan(0.9f));
	}

	[Test]
	public void Baker_AlphaTestedTexels_AreCutOut()
	{
		var cutout = new RgbaImage(4, 4, new RgbaPixel(255, 255, 255, 0));
		var material = new ImpostorBakeMaterial
		{
			AlphaCutoff = 0.5f,
			DoubleSided = true,
			Albedo = new ImpostorBakeTexture(cutout, srgb: true)
		};

		var result = ImpostorBaker.Bake([CreateBox(new Vector3(1.0f), Vector4.One) with { Material = material }], SmallSettings());

		Assert.That(result.Coverage, Is.EqualTo(0.0f));
	}

	[Test]
	public void Baker_SameInput_GivesTheSameBytes()
	{
		var first = ImpostorBaker.Bake([CreateBox(new Vector3(1.0f, 2.0f, 0.5f), Vector4.One)], SmallSettings());
		var second = ImpostorBaker.Bake([CreateBox(new Vector3(1.0f, 2.0f, 0.5f), Vector4.One)], SmallSettings());

		Assert.That(second.AlbedoAlpha.Pixels, Is.EqualTo(first.AlbedoAlpha.Pixels));
		Assert.That(second.NormalDepth.Pixels, Is.EqualTo(first.NormalDepth.Pixels));
		Assert.That(second.Orm.Pixels, Is.EqualTo(first.Orm.Pixels));
	}

	[Test]
	public void Baker_FoliageMaterial_WritesItsTranslucency()
	{
		var foliage = new ImpostorBakeMaterial
		{
			Foliage = new FoliageShading(0.6f, FoliageNormalMode.Mesh, 0.0f, 0.0f, ColorRGBA.White, ColorRGBA.White)
		};

		var result = ImpostorBaker.Bake([CreateBox(new Vector3(1.0f), Vector4.One) with { Material = foliage }], SmallSettings());

		var centre = result.Orm[result.Orm.Width / 2, result.Orm.Height / 2];
		Assert.That((centre.A - 1) / 254.0f, Is.EqualTo(0.6f).Within(0.01f));
	}

	[Test]
	public void Material_ImpostorShading_ReachesItsOwnLaneAndShadingWords()
	{
		var material = new Material("impostor_gbuffer.slang")
		{
			AlphaMode = AlphaMode.AlphaTest,
			Impostor = new ImpostorShading(16, ImpostorProjection.Sphere, 0.75f)
		};

		var lane = GpuDrawClassification.ResolveExecutionLane(GpuDrawKind.Mesh, material);
		var shading = GpuShadingModelBlock.FromMaterial(material);

		Assert.That(lane.BucketId, Is.EqualTo(GpuDrawBucketId.Impostor));
		Assert.That(lane.Sidedness, Is.EqualTo(GpuDrawSidedness.DoubleSided));
		Assert.That(lane.SupportsPass(DrawPassParticipation.GBuffer), Is.True);
		Assert.That(lane.SupportsPass(DrawPassParticipation.ShadowCaster), Is.True);
		Assert.That(GpuMaterialFlags.FromMaterial(material) & GpuMaterialFlags.Impostor, Is.EqualTo(GpuMaterialFlags.Impostor));
		Assert.That(shading.Word0, Is.EqualTo(16u));
		Assert.That(shading.Word1, Is.EqualTo((uint)ImpostorProjection.Sphere));
		Assert.That(shading.Parameters.X, Is.EqualTo(0.75f));
	}

	[Test]
	public void MaterialAsset_OtherTypes_LeaveTheImpostorSettingsOutOfTheirFile()
	{
		var opaque = new MaterialAsset { MaterialType = MaterialAssetType.Opaque };
		var impostor = new MaterialAsset
		{
			MaterialType = MaterialAssetType.Impostor,
			Impostor = new ImpostorMaterialSettings { FramesPerSide = 14 }
		};

		var opaqueJson = JsonSerializer.Serialize(opaque, AssetJson.SerializerOptions);
		var roundTripped = JsonSerializer.Deserialize<MaterialAsset>(
			JsonSerializer.Serialize(impostor, AssetJson.SerializerOptions),
			AssetJson.SerializerOptions)!;

		Assert.That(opaqueJson, Does.Not.Contain("\"Impostor\""));
		Assert.That(opaque.GetImpostorShading(), Is.Null);
		Assert.That(roundTripped.GetImpostorShading()?.FramesPerSide, Is.EqualTo(14));
		Assert.That(roundTripped.RendersDoubleSided(), Is.True);
	}

	[Test]
	public void Shaders_CompileForMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Metal shader validation only runs on macOS.");
		}

		var compiler = new ShaderCompiler();
		var gbuffer = compiler.GetGraphicsShaderWithReflection(
			ShaderPath("Geometry/impostor_gbuffer.slang"),
			"vertexShader",
			"fragmentShader",
			GraphicsBackendKind.Metal);
		Assert.That(gbuffer.ReflectionLayout.GetResource("g_InstanceTable").RegisterIndex, Is.EqualTo(10u));
		for (var cascade = 0; cascade < 3; cascade++)
		{
			var shadow = compiler.GetGraphicsShaderWithReflection(
				ShaderPath("Geometry/impostor_shadow.slang"),
				"vertexShader",
				"fragmentShader",
				GraphicsBackendKind.Metal,
				$"WOLF_SHADOW_CASCADE_INDEX={cascade}");
			Assert.That(shadow.ReflectionLayout.GetResource("g_VisibleInstances").RegisterIndex, Is.EqualTo(9u));
		}
	}

	private static string ShaderPath(string relativePath) => Path.GetFullPath(Path.Combine(
		TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "WolfEngine", "Shaders", relativePath));

	private static ImpostorBakeSettings SmallSettings()
	{
		return new ImpostorBakeSettings
		{
			FramesPerSide = 5,
			AtlasResolution = 160,
			Supersampling = 2
		};
	}

	/// <summary>An axis-aligned box centred on the origin, wound outward, with an untextured opaque material.</summary>
	private static ImpostorBakeRenderer CreateBox(Vector3 halfExtents, Vector4 colour)
	{
		var positions = new List<Vector3>();
		var normals = new List<Vector3>();
		var indices = new List<uint>();
		Vector3[] axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
		foreach (var normal in axes)
		{
			var tangent = MathF.Abs(normal.Y) > 0.5f ? Vector3.UnitX : Vector3.UnitY;
			var bitangent = Vector3.Cross(normal, tangent);
			var start = (uint)positions.Count;
			foreach (var (u, v) in new[] { (-1.0f, -1.0f), (1.0f, -1.0f), (1.0f, 1.0f), (-1.0f, 1.0f) })
			{
				positions.Add((normal + tangent * u + bitangent * v) * halfExtents);
				normals.Add(normal);
			}

			indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
		}

		var mesh = new ImpostorBakeMesh
		{
			Positions = positions.ToArray(),
			Normals = normals.ToArray(),
			Uvs = positions.Select(_ => Vector2.Zero).ToArray(),
			Indices = indices.ToArray()
		};

		return new ImpostorBakeRenderer(mesh, new ImpostorBakeMaterial { BaseColor = colour }, Matrix4x4.Identity);
	}
}
