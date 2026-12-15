using System.Numerics;
using Microsoft.AspNetCore.Components;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine.UI;

public enum UiSurfaceKind
{
	Screen,
	Texture
}

public sealed record UiSurfaceOptions
{
	public UiSurfaceKind Kind { get; init; } = UiSurfaceKind.Screen;
	public int Width { get; init; } = 512;
	public int Height { get; init; } = 512;
	public int Layer { get; init; }

	/// <summary>
	/// For a screen surface, the height in CSS pixels that the viewport is laid out at, whatever its real size: CSS pixels
	/// scale so that the viewport is always this tall, and its width follows the viewport's aspect ratio. This is Unity's
	/// canvas scaler set to scale with screen size and match height, so a screen authored at 1920×1080 keeps its
	/// proportions at any resolution. Zero, the default, lays out in the window's logical pixels. Texture surfaces ignore
	/// it.
	/// </summary>
	public float ReferenceHeight { get; init; }

	/// <summary>
	/// For a screen surface, the width in CSS pixels that the viewport is laid out at: CSS pixels scale so that the
	/// viewport is always this wide, and its height follows its aspect ratio. This is Unity's canvas scaler set to scale
	/// with screen size and match width. It takes precedence over <see cref="ReferenceHeight"/>. Zero, the default,
	/// leaves it unused. Texture surfaces ignore it.
	/// </summary>
	public float ReferenceWidth { get; init; }
	public string? Name { get; init; }
	public ColorRGBA ClearColor { get; init; } = new(0, 0, 0, 0);
}

public readonly record struct UiPerformanceSnapshot(
	long Revision,
	int NodeCount,
	int VertexCount,
	int IndexCount,
	int DrawCalls,
	double BuildMilliseconds,
	long ManagedBytesAllocated,
	bool LayoutRan);

public interface IGameplayUiSurface : IDisposable
{
	long Id { get; }
	Texture? Texture { get; }
	UiPerformanceSnapshot Performance { get; }
	void SetParameters(IReadOnlyDictionary<string, object?> parameters);
	void Invalidate();

	/// <summary>
	/// Whether an element of this surface has keyboard focus. While one does, the keys the UI acts on (and every
	/// key, in a text field) do not reach gameplay.
	/// </summary>
	bool HasKeyboardFocus => false;

	/// <summary>
	/// Gives keyboard focus to the element with this <c>id</c>, scrolling it into view. Returns false when there is
	/// no such element or it cannot take focus.
	/// </summary>
	bool FocusElement(string elementId) => false;

	/// <summary>Takes keyboard focus away from the surface, so every key goes to gameplay again.</summary>
	void ClearFocus()
	{
	}

	/// <summary>
	/// Makes elements with <c>data-world-anchor="<paramref name="key"/>"</c> follow a world point, projected through
	/// the camera given to <see cref="IGameplayUiHost.SetWorldView"/>. The projected point is added to the element's
	/// laid-out position, so an absolutely positioned element with <c>left</c> and <c>top</c> of zero sits on it.
	/// Moving an anchor only repaints: there is no Razor render and no layout.
	/// </summary>
	void SetWorldAnchor(string key, Vector3 worldPosition, UiWorldAnchorOptions options = default)
	{
	}

	/// <summary>Removes an anchor; elements that follow it are hidden. Returns false when it was not set.</summary>
	bool RemoveWorldAnchor(string key) => false;
}

public interface IGameplayUiHost
{
	IGameplayUiSurface Create<TComponent>(UiSurfaceOptions options, string? cssResourceName = null,
		IReadOnlyDictionary<string, object?>? initialParameters = null)
		where TComponent : IComponent;

	UiPerformanceSnapshot AggregatePerformance { get; }

	/// <summary>
	/// Sets the camera world-anchored elements project through and repaints them. Call it once per frame after the
	/// camera and anchored objects have moved; <see cref="GameplayUiWorldViewExtensions.SetWorldViewFromCamera"/>
	/// does it for the camera the engine renders.
	/// </summary>
	void SetWorldView(in ViewProjection view)
	{
	}

	/// <summary>Removes the world camera: anchored elements are hidden until a view is set again.</summary>
	void ClearWorldView()
	{
	}
}
