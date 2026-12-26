using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed record SceneCaptureCamera(
	float X,
	float Y,
	float Z,
	float TargetX,
	float TargetY,
	float TargetZ,
	float? Fov = null,
	float? NearPlane = null,
	float? FarPlane = null);

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "capture_scene")]
	[Description("Open a project, load a scene in Edit mode, optionally frame the camera, capture a scene-only PNG and close the editor. Requires an idle server. For an already running editor use capture_frame.")]
	public async Task<FrameCaptureResult> CaptureScene(
		[Description("Absolute or relative project folder.")] string projectPath,
		[Description("Absolute or project-relative .scene.json path.")] string scenePath,
		[Description("Absolute or project-relative PNG destination.")] string outputPath,
		CancellationToken cancellationToken,
		[Description("Optional world-space position and look-at target, with vertical FOV in degrees and clip distances.")] SceneCaptureCamera? camera = null,
		[Description("Completed scene frames to wait after framing.")] int settleFrameCount = 24,
		[Description("Initial window width. Specify together with height.")] int width = 0,
		[Description("Initial window height. Specify together with width.")] int height = 0)
	{
		try
		{
			return await CaptureSceneAsync(
				projectPath,
				scenePath,
				outputPath,
				camera,
				settleFrameCount,
				width,
				height,
				cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (
			exception is ArgumentException or InvalidOperationException or IOException or TimeoutException)
		{
			throw new McpException(exception.Message, exception);
		}
	}

	private async Task<FrameCaptureResult> CaptureSceneAsync(
		string projectPath,
		string scenePath,
		string outputPath,
		SceneCaptureCamera? camera,
		int settleFrameCount,
		int width,
		int height,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(scenePath);
		ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settleFrameCount);

		if (outputPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) == false)
		{
			throw new ArgumentException("The capture destination must be a PNG file.", nameof(outputPath));
		}

		var editor = await _controller.StartAsync(projectPath, cancellationToken, width, height).ConfigureAwait(false);

		try
		{
			await editor.LoadSceneAsync(scenePath, cancellationToken).ConfigureAwait(false);

			if (camera is not null)
			{
				// The first scene frame registers the primary editor camera.
				await editor.WaitForRenderFramesAsync(1, cancellationToken).ConfigureAwait(false);
				await editor.SetEditorCameraAsync(
					new(camera.X, camera.Y, camera.Z),
					new(camera.TargetX, camera.TargetY, camera.TargetZ),
					new EditorCameraLens(camera.Fov, camera.NearPlane, camera.FarPlane),
					cancellationToken).ConfigureAwait(false);
			}

			await editor.WaitForRenderFramesAsync(settleFrameCount, cancellationToken).ConfigureAwait(false);

			return await editor.CaptureFrameAsync(outputPath, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// Cancellation of the capture must not cancel cleanup.
			using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
			await _controller.ShutdownAsync(editor, cleanup.Token).ConfigureAwait(false);
		}
	}
}
