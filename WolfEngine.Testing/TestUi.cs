using WolfEngine.UI;

namespace WolfEngine.Testing;

/// <summary>
/// Measures what the gameplay UI host of a <see cref="GameplayTestHost"/> renders, such as whether a Razor component
/// produced any elements. Create surfaces through <see cref="IGameplayUiHost"/>, resolved from
/// <see cref="GameplayTestHost.Services"/>.
/// </summary>
public sealed class TestUi
{
	private readonly GameplayUiHost _host;

	internal TestUi(GameplayUiHost host)
	{
		_host = host;
	}

	/// <summary>What every surface of the host rendered last, added together.</summary>
	public UiStatistics Statistics
	{
		get
		{
			var performance = _host.AggregatePerformance;

			return new UiStatistics(performance.Revision, performance.NodeCount, performance.VertexCount, performance.LayoutRan);
		}
	}

	/// <summary>What <paramref name="surface"/> rendered last.</summary>
	/// <exception cref="ArgumentException">The surface was not created by this host's gameplay UI.</exception>
	public UiStatistics GetStatistics(IGameplayUiSurface surface)
	{
		ArgumentNullException.ThrowIfNull(surface);

		if (surface is not GameplayUiSurface rendered)
		{
			throw new ArgumentException("The surface was not created by the host's gameplay UI.", nameof(surface));
		}

		var performance = rendered.Performance;

		return new UiStatistics(performance.Revision, performance.NodeCount, performance.VertexCount, performance.LayoutRan);
	}
}

/// <summary>What a gameplay UI surface rendered in its last rebuild.</summary>
/// <param name="Revision">Counts the surface's rebuilds; it grows each time the surface renders again.</param>
/// <param name="NodeCount">
/// How many elements and text runs the rendered tree has. Razor gives each literal run and each interpolation its own
/// text node, so this also tells whether text is split across nodes.
/// </param>
/// <param name="VertexCount">How many vertices the surface draws.</param>
/// <param name="LayoutRan">Whether the last rebuild laid the tree out again, rather than only repainting it.</param>
public readonly record struct UiStatistics(long Revision, int NodeCount, int VertexCount, bool LayoutRan);
