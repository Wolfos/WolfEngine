using System.Numerics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering;

/// <summary>
/// The scene depth buffer's convention: reversed, with 1 at the near plane and 0 at the far plane. Floating-point
/// depth is most precise near 0, which cancels the way perspective crowds distant depths together, so surfaces stay
/// apart at any distance. Shadow maps are orthographic and keep 0 at the near plane.
/// Mirrors WOLF_NEAR_DEPTH and WOLF_FAR_DEPTH in Shaders/Common/common.slang.
/// </summary>
internal static class SceneDepth
{
	public const float Near = 1.0f;

	/// <summary>The far plane, and what the depth buffer is cleared to.</summary>
	public const float Far = 0.0f;

	/// <summary>The comparison that keeps the nearest surface.</summary>
	public const DepthCompare Compare = DepthCompare.Greater;

	/// <summary>
	/// Builds the left-handed perspective projection the scene is rasterized with. The depth terms are computed from
	/// the clip planes: flipping a standard projection's afterwards would subtract two numbers close to 1 and lose the
	/// precision this convention is for.
	/// </summary>
	public static Matrix4x4 CreatePerspective(float verticalFovRadians, float aspect, float nearPlane, float farPlane)
	{
		var projection = Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(
			verticalFovRadians,
			aspect,
			nearPlane,
			farPlane);

		var depthRange = farPlane - nearPlane;
		projection.M33 = -nearPlane / depthRange;
		projection.M43 = nearPlane * farPlane / depthRange;

		return projection;
	}
}
