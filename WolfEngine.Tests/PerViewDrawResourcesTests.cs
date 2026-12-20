using Moq;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class PerViewDrawResourcesTests
{
	[Test]
	public void CpuWrittenBuffers_AreSeparatePerView()
	{
		// The frame is one command list submitted at the end, so a buffer the CPU fills in two views' passes would
		// hold the second view's data by the time the GPU ran the first view's.
		var device = CreateDevice(out _);
		var resources = new GpuDrawResources(new ShaderSource(new Mock<IShaderProvider>().Object));

		resources.ActiveViewIndex = 0;
		resources.EnsureDecalCapacity(device, 4);
		var primary = resources.DecalProjectorBuffer;
		resources.ActiveViewIndex = 1;
		resources.EnsureDecalCapacity(device, 4);
		var second = resources.DecalProjectorBuffer;
		resources.ActiveViewIndex = 0;

		Assert.Multiple(() =>
		{
			Assert.That(primary, Is.Not.Null);
			Assert.That(second, Is.Not.Null);
			Assert.That(second, Is.Not.SameAs(primary));
			Assert.That(resources.DecalProjectorBuffer, Is.SameAs(primary), "switching back must return the first view's buffer");
		});
	}

	[Test]
	public void ReleaseView_RetiresThatViewsBuffersAndKeepsThePrimarys()
	{
		var device = CreateDevice(out var deviceMock);
		var resources = new GpuDrawResources(new ShaderSource(new Mock<IShaderProvider>().Object));
		resources.ActiveViewIndex = 0;
		resources.EnsureDecalCapacity(device, 4);
		var primary = resources.DecalProjectorBuffer;
		resources.ActiveViewIndex = 1;
		resources.EnsureDecalCapacity(device, 4);

		resources.ReleaseView(device, 1);

		Assert.Multiple(() =>
		{
			// Retired, not disposed: frames still in flight may read them.
			deviceMock.Verify(
				d => d.Retire(It.IsAny<Action>(), It.IsAny<string?>()),
				Times.Exactly(GpuDrawResources.MaxFramesInFlight));
			Assert.That(resources.ActiveViewIndex, Is.Zero, "releasing the active view falls back to the primary");
			Assert.That(resources.DecalProjectorBuffer, Is.SameAs(primary));
		});

		resources.ReleaseView(device, 0);
		Assert.That(resources.DecalProjectorBuffer, Is.SameAs(primary), "the primary view's buffers are never released");
	}

	[Test]
	public void PerViewIndirectCommandSets_AreDistinctPerViewAndPerSet_AndStartFreshAfterTheViewIsReleased()
	{
		var lanesPerSet = new ILaneBindingProvider[]
		{
			new FakeLaneBindingProvider(),
			new FakeLaneBindingProvider(),
			new FakeLaneBindingProvider()
		};
		var sets = new PerViewIndirectCommandSets(DrawRecordFakes.CreateRecords(), DrawPassParticipation.ShadowCaster, lanesPerSet);
		var primaryCascade0 = sets.Get(0, 0);

		Assert.Multiple(() =>
		{
			Assert.That(sets.Get(0, 0), Is.SameAs(primaryCascade0));
			Assert.That(sets.Get(0, 1), Is.Not.SameAs(primaryCascade0));
			Assert.That(sets.Get(1, 0), Is.Not.SameAs(primaryCascade0));
			Assert.That(sets.Get(0, 2).Participation, Is.EqualTo(DrawPassParticipation.ShadowCaster));
			Assert.Throws<ArgumentOutOfRangeException>(() => sets.Get(0, 3));
		});

		var secondViewCascade0 = sets.Get(1, 0);
		var deviceMock = new Mock<IGfxDevice>();
		var releasedCount = sets.ReleaseView(1, deviceMock.Object);
		Assert.Multiple(() =>
		{
			Assert.That(releasedCount, Is.EqualTo(3));
			deviceMock.Verify(device => device.Retire(It.IsAny<Action>(), It.IsAny<string?>()), Times.Exactly(3));
			Assert.That(sets.Get(1, 0), Is.Not.SameAs(secondViewCascade0), "a reused slot must not inherit encoded records");
			Assert.That(sets.ReleaseView(7, deviceMock.Object), Is.Zero);
		});
	}

	[Test]
	public void FogVolumeCapacity_CreepingUpDoesNotReplaceTheBuffersEveryFrame()
	{
		// A moving camera bins a few more fog-volume indices one frame after another. Each replacement moves the
		// bindings and makes every draw-record set re-encode, so the buffers must grow ahead of the count.
		var device = CreateDevice(out _);
		var resources = new GpuDrawResources(new ShaderSource(new Mock<IShaderProvider>().Object));
		resources.EnsureFogVolumeCapacity(device, 10, 1024, 100);
		var versionBefore = resources.IndirectBindingVersion;

		for (var indexCount = 101; indexCount <= 160; indexCount++)
		{
			resources.EnsureFogVolumeCapacity(device, 10 + indexCount % 3, 1024, indexCount);
		}

		Assert.That(resources.IndirectBindingVersion - versionBefore, Is.LessThanOrEqualTo(1UL));
	}

	private static IGfxDevice CreateDevice(out Mock<IGfxDevice> deviceMock)
	{
		deviceMock = new Mock<IGfxDevice>();
		deviceMock
			.Setup(d => d.CreateBuffer(It.Ref<BufferDescriptor>.IsAny))
			.Returns(new CreateBufferCallback((in BufferDescriptor descriptor) =>
			{
				var buffer = new Mock<IGfxBuffer>();
				var copy = descriptor;
				buffer.SetupGet(b => b.Descriptor).Returns(copy);
				buffer.As<IDisposable>();
				return buffer.Object;
			}));
		return deviceMock.Object;
	}

	private delegate IGfxBuffer CreateBufferCallback(in BufferDescriptor descriptor);
}
