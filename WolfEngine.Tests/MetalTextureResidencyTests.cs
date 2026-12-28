using System.Runtime.Versioning;
using SharpMetal.Metal;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Backend.Metal;

namespace WolfEngine.Tests;

[TestFixture]
[SupportedOSPlatform("macos")]
public sealed class MetalTextureResidencyTests
{
	[Test]
	public void ReadOnlyAllocationRemainsResidentUntilLastViewIsRemoved()
	{
		if (OperatingSystem.IsMacOSVersionAtLeast(15) == false)
		{
			Assert.Ignore("Requires Metal residency sets.");
			return;
		}

		var device = MTLDevice.CreateSystemDefaultDevice();
		if (device.NativePtr == 0)
		{
			Assert.Ignore("No Metal device available.");
			return;
		}

		using var ownedDevice = device;

		var set = MetalTextureResidency.CreateSet(ownedDevice);
		if (set.NativePtr == 0)
		{
			Assert.Ignore("Residency sets are disabled or unavailable on this device.");
			return;
		}

		using var descriptor = new MTLTextureDescriptor
		{
			Width = 1,
			Height = 1,
			PixelFormat = MTLPixelFormat.RGBA8Unorm,
			Usage = MTLTextureUsage.ShaderRead
		};
		using var texture = ownedDevice.NewTexture(descriptor);
		using var residency = new MetalTextureResidency(set);
		var allocation = new MTLAllocation(texture.NativePtr);

		residency.AddView(1, texture, TextureUsage.ShaderResource);
		residency.AddView(2, texture, TextureUsage.ShaderResource);
		Assert.That(residency.EncoderReads, Is.Empty);

		residency.RemoveView(1, texture);
		Assert.That(set.ContainsAllocation(allocation), Is.True);

		residency.RemoveView(2, texture);
		Assert.That(set.ContainsAllocation(allocation), Is.False);

		residency.AddView(1, texture, TextureUsage.ShaderResource | TextureUsage.RenderTarget);
		Assert.That(residency.EncoderReads, Has.Count.EqualTo(1));
		Assert.That(set.ContainsAllocation(allocation), Is.False);
	}

	[Test]
	public void WithoutASetAllLiveViewsUseEncoderDeclarations()
	{
		if (OperatingSystem.IsMacOS() == false) return;

		using var residency = new MetalTextureResidency(default);
		residency.AddView(1, default, TextureUsage.ShaderResource);
		residency.AddView(2, default, TextureUsage.ShaderResource | TextureUsage.UnorderedAccess);
		Assert.That(residency.EncoderReads, Has.Count.EqualTo(2));

		residency.RemoveView(1, default);
		Assert.That(residency.EncoderReads, Has.Count.EqualTo(1));
	}
}
