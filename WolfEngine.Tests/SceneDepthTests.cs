using System.Numerics;
using NUnit.Framework;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

public class SceneDepthTests
{
	private const float NearPlane = 0.03f;
	private const float FarPlane = 10000.0f;

	[Test]
	public void CreatePerspective_MapsTheClipPlanesToNearAndFar()
	{
		var projection = CreateProjection();

		Assert.Multiple(() =>
		{
			Assert.That(GetDepth(projection, NearPlane), Is.EqualTo(SceneDepth.Near).Within(1e-6f));
			Assert.That(GetDepth(projection, FarPlane), Is.EqualTo(SceneDepth.Far).Within(1e-9f));
		});
	}

	[TestCase(100.0f)]
	[TestCase(1000.0f)]
	[TestCase(5000.0f)]
	public void CreatePerspective_KeepsSurfacesOneCentimetreApartDistinct(float distance)
	{
		var projection = CreateProjection();

		Assert.That(GetDepth(projection, distance), Is.GreaterThan(GetDepth(projection, distance + 0.01f)));
	}

	[Test]
	public void GetRenderProjection_CoversTheSameViewAsGetPerspective()
	{
		var camera = new Camera { Fov = 55.0f, NearPlane = 0.2f, FarPlane = 800.0f };
		var size = new Int2(1600, 900);
		var standard = camera.GetPerspective(size);
		var render = camera.GetRenderProjection(size);

		Assert.Multiple(() =>
		{
			Assert.That(render.M11, Is.EqualTo(standard.M11));
			Assert.That(render.M22, Is.EqualTo(standard.M22));
			Assert.That(render.M34, Is.EqualTo(standard.M34));
			Assert.That(GetDepth(render, 50.0f), Is.EqualTo(1.0f - GetDepth(standard, 50.0f)).Within(1e-6f));
		});
	}

	[Test]
	public void GetRenderProjection_UsesTheDefaultClipPlanesWhenTheyAreInvalid()
	{
		var camera = new Camera { Fov = 70.0f, NearPlane = 5.0f, FarPlane = 2.0f };

		Assert.Multiple(() =>
		{
			Assert.That(camera.EffectiveNearPlane, Is.EqualTo(5.0f));
			Assert.That(camera.EffectiveFarPlane, Is.EqualTo(Camera.DefaultFarPlane));
			Assert.That(GetDepth(camera.GetRenderProjection(new Int2(8, 8)), 5.0f), Is.EqualTo(1.0f).Within(1e-6f));
		});
	}

	[TestCase(0.05f)]
	[TestCase(10.0f)]
	[TestCase(4000.0f)]
	public void Fsr3DeviceToViewDepth_InvertsTheSceneProjection(float distance)
	{
		var factors = Fsr3Constants.BuildDeviceToViewDepth(NearPlane, FarPlane, 1.0f, 1.0f, inverted: true);
		var viewDepth = factors.Y / (GetDepth(CreateProjection(), distance) - factors.X);

		Assert.That(viewDepth, Is.EqualTo(distance).Within(distance * 1e-4f));
	}

	[Test]
	public void RenderStateDescriptor_DistinguishesDepthCompare()
	{
		var shadow = CreateState(DepthCompare.Less);
		var scene = CreateState(DepthCompare.Greater);

		Assert.That(scene, Is.Not.EqualTo(shadow));
	}

	private static RenderStateDescriptor CreateState(DepthCompare compare)
	{
		return new RenderStateDescriptor(
			FillMode.Solid,
			CullMode.Back,
			depthTestEnabled: true,
			depthWriteEnabled: true,
			BlendMode.Opaque,
			depthCompare: compare);
	}

	private static Matrix4x4 CreateProjection()
	{
		return SceneDepth.CreatePerspective(1.0f, 1.0f, NearPlane, FarPlane);
	}

	private static float GetDepth(in Matrix4x4 projection, float distance)
	{
		var clip = Vector4.Transform(new Vector4(0.0f, 0.0f, distance, 1.0f), projection);
		return clip.Z / clip.W;
	}
}
