using Moq;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class RenderGraphCompilerTests
{
	[Test]
	public void Compile_LeavesTrackedStatesAloneUntilTheyAreCommitted()
	{
		var registry = CreateRegistry();
		var history = registry.ImportTexture(CreateTexture(), initialState: ResourceState.UnorderedAccess);
		var compiler = new RenderGraphCompiler(registry);

		compiler.Compile([Read("Blend", history)]);

		Assert.That(registry.GetResourceState(history), Is.EqualTo(ResourceState.UnorderedAccess));

		compiler.CommitFinalStates();

		Assert.That(registry.GetResourceState(history), Is.EqualTo(ResourceState.ShaderResource));
	}

	[Test]
	public void AFrameCompiledButAbandoned_DoesNotMoveTheNextFramesBarriers()
	{
		// The editor abandons frames while a view has no camera yet, after the graph has been compiled. The texture
		// never left its creation state, so the next frame's barrier must start from that state.
		var registry = CreateRegistry();
		var history = registry.ImportTexture(CreateTexture(), initialState: ResourceState.UnorderedAccess);
		var compiler = new RenderGraphCompiler(registry);
		compiler.Compile([Read("Abandoned", history)]);

		var write = new RenderGraphPass("Next", PassKind.Compute);
		write.AddWrite(history, ResourceState.UnorderedAccess);
		var read = Read("Next read", history);
		compiler.Compile([write, read]);
		compiler.CommitFinalStates();

		Assert.Multiple(() =>
		{
			Assert.That(write.BarrierSpan.Length, Is.Zero, "The write needs no barrier: the texture is still in UAV.");
			Assert.That(read.BarrierSpan.Length, Is.EqualTo(1));
			Assert.That(read.BarrierSpan[0].Before, Is.EqualTo(ResourceState.UnorderedAccess));
			Assert.That(registry.GetResourceState(history), Is.EqualTo(ResourceState.ShaderResource));
		});
	}

	[Test]
	public void CommitFinalStates_AppliesOnlyTheLatestCompile()
	{
		var registry = CreateRegistry();
		var history = registry.ImportTexture(CreateTexture(), initialState: ResourceState.UnorderedAccess);
		var compiler = new RenderGraphCompiler(registry);
		compiler.Compile([Read("Abandoned", history)]);
		compiler.Compile([]);

		compiler.CommitFinalStates();

		Assert.That(registry.GetResourceState(history), Is.EqualTo(ResourceState.UnorderedAccess));
	}

	private static RenderGraphPass Read(string name, RenderGraphResourceHandle handle)
	{
		var pass = new RenderGraphPass(name, PassKind.Compute);
		pass.AddRead(handle, ResourceState.ShaderResource);
		return pass;
	}

	private static IGfxTexture CreateTexture()
	{
		var descriptor = new TextureDescriptor(
			8, 8, TextureFormat.Rgba16Float, TextureUsage.ShaderResource | TextureUsage.UnorderedAccess,
			new ColorRGBA(0.0f, 0.0f, 0.0f, 1.0f));
		var texture = new Mock<IGfxTexture>();
		texture.SetupGet(value => value.Descriptor).Returns(descriptor);
		return texture.Object;
	}

	private static RenderGraphResourceRegistry CreateRegistry()
	{
		var device = new Mock<IGfxDevice>();
		device.Setup(value => value.Retire(It.IsAny<Action>(), It.IsAny<string?>()))
			.Callback<Action, string?>((release, _) => release());
		var registry = new RenderGraphResourceRegistry();
		registry.SetDevice(device.Object);
		return registry;
	}
}
