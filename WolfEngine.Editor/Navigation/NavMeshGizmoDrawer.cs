using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Navigation;
using WolfEngine.Rendering;

namespace WolfEngine.Editor;

/// <summary>
/// Draws the navmesh around the editor camera in the scene viewport: polygon edges, walkable-area boundaries, off-mesh
/// links, obstacle cuts and agents' paths. In Play mode it draws the running scene's navmesh, with obstacles carved and
/// agents moving; otherwise the authoring scene's baked one. Toggled from the Navigation window.
/// </summary>
internal sealed class NavMeshGizmoDrawer : IOnDrawGizmos
{
	private static readonly ColorRGBA EdgeColor = new(0.2f, 0.75f, 0.9f, 0.35f);
	private static readonly ColorRGBA BoundaryColor = new(0.1f, 0.55f, 1.0f, 1.0f);
	private static readonly ColorRGBA LinkColor = new(1.0f, 0.85f, 0.1f, 1.0f);
	private static readonly ColorRGBA ObstacleColor = new(1.0f, 0.3f, 0.2f, 1.0f);
	private static readonly ColorRGBA PathColor = new(0.3f, 1.0f, 0.3f, 1.0f);

	private readonly IGizmoLineRenderer _lineRenderer;
	private readonly EditorCameraContext _cameraContext;
	private readonly IEditorPlaySession _playSession;
	private readonly List<NavMeshDebugLine> _lines = new();

	public NavMeshGizmoDrawer(IGizmoLineRenderer lineRenderer, EditorCameraContext cameraContext, IEditorPlaySession playSession)
	{
		_lineRenderer = lineRenderer ?? throw new ArgumentNullException(nameof(lineRenderer));
		_cameraContext = cameraContext ?? throw new ArgumentNullException(nameof(cameraContext));
		_playSession = playSession ?? throw new ArgumentNullException(nameof(playSession));
	}

	/// <summary>Whether the navmesh is drawn.</summary>
	public bool Enabled { get; set; }

	/// <summary>How far from the camera, in metres, tiles are drawn.</summary>
	public float Radius { get; set; } = 60.0f;

	/// <summary>The most lines drawn in a frame.</summary>
	public int MaxLines { get; set; } = 60000;

	/// <summary>How many lines the last frame drew.</summary>
	public int LastLineCount { get; private set; }

	public WorldTag GetTag() => WorldTag.Authoring;

	public void OnDrawGizmos(World world)
	{
		if (Enabled == false || _cameraContext.TryGet(out _, out var camera) == false)
		{
			LastLineCount = 0;
			return;
		}

		var target = _playSession.RuntimeScene?.World ?? world;
		_lines.Clear();
		NavMeshDebug.CollectLines(target, camera.LocalToWorld.Translation, Radius, MaxLines, _lines);
		foreach (var line in _lines)
		{
			switch (line.Kind)
			{
				case NavMeshDebugLineKind.Boundary:
					_lineRenderer.DrawLine(line.Start, line.End, BoundaryColor, 2.5f);
					break;

				case NavMeshDebugLineKind.OffMeshLink:
					_lineRenderer.DrawLine(line.Start, line.End, LinkColor, 3.0f);
					break;

				case NavMeshDebugLineKind.Obstacle:
					_lineRenderer.DrawLine(line.Start, line.End, ObstacleColor, 2.0f);
					break;

				case NavMeshDebugLineKind.AgentPath:
					_lineRenderer.DrawLine(line.Start, line.End, PathColor, 3.0f);
					break;

				default:
					_lineRenderer.DrawLine(line.Start, line.End, EdgeColor, 1.0f);
					break;
			}
		}

		LastLineCount = _lines.Count;
	}
}
