using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering;

/// <summary>
/// The ray-tracing acceleration structures of the scene being drawn. Loading another scene replaces them as a
/// whole, so a pass holds this and reads <see cref="Resources"/> when its graph nodes execute.
/// </summary>
internal sealed class RayTracingScene
{
	private readonly ShaderSource _shaderSource;

	public RayTracingScene(ShaderSource shaderSource)
	{
		_shaderSource = shaderSource ?? throw new ArgumentNullException(nameof(shaderSource));
		Resources = new RayTracingSceneResources(shaderSource);
	}

	public RayTracingSceneResources Resources { get; private set; }

	/// <summary>
	/// Starts over with empty acceleration structures and retires the old ones, which frames in flight may still
	/// trace against.
	/// </summary>
	/// <remarks>
	/// The new structures are not built until the old ones are freed. A large scene's take gigabytes, and two of
	/// them at once can exceed video memory, which pages the frame that builds the new ones past the operating
	/// system's GPU timeout. Entering and leaving Play mode replace them too.
	/// </remarks>
	public void Reset(IGfxDevice device)
	{
		ArgumentNullException.ThrowIfNull(device);

		var previous = Resources;
		var replacement = new RayTracingSceneResources(_shaderSource);
		replacement.WaitForPreviousScene();
		Resources = replacement;
		device.Retire(
			() =>
			{
				previous.Dispose();
				replacement.PreviousSceneReleased();
			},
			"Replaced scene ray tracing resources");
	}
}
