using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine.UI;

/// <summary>How an element follows a world point.</summary>
/// <param name="ScreenOffset">Logical pixels added to the projected point, such as a lift above an enemy's head.</param>
/// <param name="ClampToScreen">
/// Keep the element on screen when its point is off screen or behind the camera, pinned to the edge in the point's
/// direction, as quest and objective markers are. Otherwise it is hidden while behind the camera.
/// </param>
/// <param name="ScreenMargin">How far inside the screen edge a clamped element is pinned, in logical pixels.</param>
public readonly record struct UiWorldAnchorOptions(
	Vector2 ScreenOffset = default,
	bool ClampToScreen = false,
	float ScreenMargin = 0.0f);

/// <summary>
/// The world points a screen surface's anchored elements follow. An element opts in with
/// <c>data-world-anchor="key"</c>, and is moved by the projected point of the anchor with that key, without a Razor
/// render or a layout.
/// </summary>
internal sealed class UiWorldAnchors
{
	public const string AttributeName = "data-world-anchor";

	private readonly record struct Anchor(Vector3 Position, UiWorldAnchorOptions Options);

	private readonly Dictionary<string, Anchor> _anchors = new(StringComparer.Ordinal);

	public int Count => _anchors.Count;

	/// <summary>Whether any element of the last painted tree carried the anchor attribute.</summary>
	public bool HasAnchoredElements { get; set; }

	public void Set(string key, Vector3 position, UiWorldAnchorOptions options)
	{
		_anchors[key] = new Anchor(position, options);
	}

	public bool Remove(string key)
	{
		return _anchors.Remove(key);
	}

	public void Clear()
	{
		_anchors.Clear();
	}

	/// <summary>
	/// Whether <paramref name="node"/> follows an anchor, and if so where to: the projected point in logical pixels
	/// of a <paramref name="width"/> by <paramref name="height"/> surface, or not visible when it has no place on
	/// screen, its anchor is not set or there is no camera.
	/// </summary>
	public bool TryResolve(
		UiNode node,
		ViewProjection? view,
		float width,
		float height,
		out Vector2 point,
		out bool visible)
	{
		point = default;
		visible = false;

		if (node.IsText || node.Attributes.TryGetValue(AttributeName, out var value) == false)
		{
			return false;
		}

		HasAnchoredElements = true;
		var key = value?.ToString();
		if (key is null ||
		    _anchors.TryGetValue(key, out var anchor) == false ||
		    view is not { IsValid: true } projection)
		{
			return true;
		}

		visible = Project(projection.WorldToClip, anchor.Position, anchor.Options, width, height, out point);
		return true;
	}

	/// <summary>Projects a world point to logical surface pixels, top-left origin.</summary>
	internal static bool Project(
		Matrix4x4 worldToClip,
		Vector3 position,
		UiWorldAnchorOptions options,
		float width,
		float height,
		out Vector2 point)
	{
		point = default;
		var clip = Vector4.Transform(new Vector4(position, 1.0f), worldToClip);
		if (float.IsFinite(clip.X) == false ||
		    float.IsFinite(clip.Y) == false ||
		    float.IsFinite(clip.W) == false)
		{
			return false;
		}

		var size = new Vector2(width, height);
		var center = size * 0.5f;
		var inFront = clip.W > 1e-5f;

		if (inFront)
		{
			var ndc = new Vector2(clip.X, clip.Y) / clip.W;
			point = new Vector2(ndc.X * 0.5f + 0.5f, 0.5f - ndc.Y * 0.5f) * size + options.ScreenOffset;

			if (options.ClampToScreen == false)
			{
				return true;
			}
		}
		else
		{
			if (options.ClampToScreen == false)
			{
				return false;
			}

			// Behind the camera the projection flips; the unprojected clip direction still points the right way.
			var direction = new Vector2(clip.X, -clip.Y);
			if (direction.LengthSquared() < 1e-12f)
			{
				direction = new Vector2(0, 1);
			}

			point = center + Vector2.Normalize(direction) * (width + height);
		}

		point = ClampAlongRay(center, point, center - new Vector2(options.ScreenMargin));
		return true;
	}

	/// <summary>Moves <paramref name="point"/> towards <paramref name="center"/> until it is inside the half extent.</summary>
	private static Vector2 ClampAlongRay(Vector2 center, Vector2 point, Vector2 halfExtent)
	{
		halfExtent = Vector2.Max(halfExtent, Vector2.Zero);
		var delta = point - center;
		var scale = 1.0f;

		if (MathF.Abs(delta.X) > halfExtent.X && delta.X != 0)
		{
			scale = MathF.Min(scale, halfExtent.X / MathF.Abs(delta.X));
		}

		if (MathF.Abs(delta.Y) > halfExtent.Y && delta.Y != 0)
		{
			scale = MathF.Min(scale, halfExtent.Y / MathF.Abs(delta.Y));
		}

		return center + delta * scale;
	}
}

/// <summary>Feeds gameplay UI the camera that world-anchored elements project through.</summary>
public static class GameplayUiWorldViewExtensions
{
	/// <summary>
	/// Sets the world view from the first camera in <paramref name="world"/>, the one the engine renders, and
	/// repaints anchored elements. Call it once per frame after the camera and the anchored objects have moved.
	/// Returns false, and clears the view, when the world has no usable camera.
	/// </summary>
	public static bool SetWorldViewFromCamera(this IGameplayUiHost host, World world)
	{
		ArgumentNullException.ThrowIfNull(host);
		ArgumentNullException.ThrowIfNull(world);

		foreach (var entry in world.View<Camera, WorldTransform>())
		{
			if (world.IsEnabled(entry.Entity) == false ||
			    world.TryGetCurrentWorldMatrix(entry.Entity, out var cameraWorld) == false)
			{
				continue;
			}

			if (entry.First.TryGetViewProjection(cameraWorld, out var view))
			{
				host.SetWorldView(view);
				return true;
			}

			break;
		}

		host.ClearWorldView();
		return false;
	}
}
