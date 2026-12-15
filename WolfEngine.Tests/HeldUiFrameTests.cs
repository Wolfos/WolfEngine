using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Tests;

public sealed class HeldUiFrameTests
{
	[Test]
	public void FrameWithoutNewUi_DrawsTheLastUiInsteadOfNone()
	{
		// The render thread took this UI frame early, while waiting for the GPU, so the next frame finds nothing pending.
		var provider = new QueuedUiFrameProvider();
		var held = new HeldUiFrame();
		var published = CreateFrame(UiTextureIds.FontAtlas);
		provider.Pending.Enqueue(published);

		Assert.That(held.Advance(provider), Is.SameAs(published));
		Assert.That(held.Advance(provider), Is.SameAs(published));
	}

	[Test]
	public void FrameDrawnAgain_GetsItsViewportSentinelsBack()
	{
		var provider = new QueuedUiFrameProvider();
		var held = new HeldUiFrame();
		provider.Pending.Enqueue(CreateFrame(UiTextureIds.SceneViewport));

		var frame = held.Advance(provider);
		// What the frame builder does when it resolves the viewport to that frame's scene output.
		frame.Commands[0] = new UiDrawCommand(3, 0, 0, Vector4.One, textureId: 1234, opaque: true);

		var redrawn = held.Advance(provider);

		Assert.That(redrawn.Commands[0].TextureId, Is.EqualTo(UiTextureIds.SceneViewport));
		Assert.That(redrawn.Commands[0].Opaque, Is.False);
	}

	[Test]
	public void NewerFrame_ReleasesTheHeldOne()
	{
		var provider = new QueuedUiFrameProvider();
		var held = new HeldUiFrame();
		var releases = 0;
		var first = CreateFrame(UiTextureIds.FontAtlas);
		first.SetRelease(_ => releases++);
		provider.Pending.Enqueue(first);
		held.Advance(provider);
		held.Advance(provider);
		Assert.That(releases, Is.Zero, "The held frame was released while it is still being drawn.");

		var second = CreateFrame(UiTextureIds.FontAtlas);
		provider.Pending.Enqueue(second);

		Assert.That(held.Advance(provider), Is.SameAs(second));
		Assert.That(releases, Is.EqualTo(1));
	}

	[Test]
	public void BeforeAnyUi_DrawsTheEmptyFrame()
	{
		Assert.That(new HeldUiFrame().Advance(new QueuedUiFrameProvider()), Is.SameAs(UiFrameData.Empty));
	}

	private static UiFrameData CreateFrame(nint textureId) => new()
	{
		VertexCount = 3,
		IndexCount = 3,
		CommandCount = 1,
		Commands = [new UiDrawCommand(3, 0, 0, Vector4.One, textureId)]
	};

	private sealed class QueuedUiFrameProvider : IUiFrameProvider
	{
		public Queue<UiFrameData> Pending { get; } = new();

		public bool TryConsumeLatest(out UiFrameData frame)
		{
			frame = UiFrameData.Empty;
			while (Pending.TryDequeue(out var candidate))
			{
				frame = candidate;
			}

			return ReferenceEquals(frame, UiFrameData.Empty) == false;
		}

		public void DisableAutomaticIniPersistence()
		{
		}

		public void NewFrame(float deltaTime, Int2 windowSize, Int2 framebufferSize)
		{
		}

		public void RunGui(Action draw) => draw();
	}
}
