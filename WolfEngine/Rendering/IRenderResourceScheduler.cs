namespace WolfEngine.Rendering;

/// <summary>
/// Queues render-resource creation and release work for the renderer.
/// </summary>
internal interface IRenderResourceScheduler
{
	void EnsureTextureResources(Texture texture);
	void EnsureMeshResources(Mesh mesh);
	void ReleaseMeshResources(Mesh mesh);
}
