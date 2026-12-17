using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine.Gizmos;

/// <summary>
/// Draws debug lines over the scene view. Gameplay systems that implement <c>IOnDrawGizmos</c> take this as a
/// constructor dependency and draw with it from <c>OnDrawGizmos</c>, which the editor calls once per drawn frame
/// while it shows gameplay gizmos. Lines last one frame. Outside the editor nothing is drawn.
/// </summary>
public interface IGizmoRenderer
{
	void DrawLine(Vector3 startWorld, Vector3 endWorld, ColorRGBA color, float thickness = 2.0f);
}

/// <summary>Draws nothing. Used where there is no scene view to draw over, such as a built game.</summary>
internal sealed class NullGizmoRenderer : IGizmoRenderer
{
	public static readonly NullGizmoRenderer Instance = new();

	public void DrawLine(Vector3 startWorld, Vector3 endWorld, ColorRGBA color, float thickness = 2.0f)
	{
	}
}
