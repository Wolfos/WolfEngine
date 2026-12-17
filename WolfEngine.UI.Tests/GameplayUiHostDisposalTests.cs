using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace WolfEngine.UI.Tests;

public sealed class GameplayUiHostDisposalTests
{
	private sealed class Label : ComponentBase
	{
		protected override void BuildRenderTree(RenderTreeBuilder builder)
		{
			builder.AddContent(0, "Still open");
		}
	}

	/// <summary>
	/// The editor disposes its services on the main thread after the gameplay thread has ended. A screen gameplay left
	/// open must not make that wait for a thread that no longer pumps the dispatcher.
	/// </summary>
	[Test]
	public void DisposingOnAnotherThreadClosesOpenSurfacesWithoutWaitingForTheGameplayThread()
	{
		using var services = new ServiceCollection().BuildServiceProvider();
		var host = new GameplayUiHost(services);
		var gameplayThread = new Thread(() => host.Create<Label>(new UiSurfaceOptions()));
		gameplayThread.Start();
		gameplayThread.Join();

		var disposal = new Thread(host.Dispose) { IsBackground = true };
		disposal.Start();

		Assert.That(disposal.Join(TimeSpan.FromSeconds(10)), Is.True, "Disposing the UI host hung.");
	}
}
