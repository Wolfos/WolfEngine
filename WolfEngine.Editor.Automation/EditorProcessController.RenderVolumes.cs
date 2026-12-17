using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<string> SetAutoExposureAsync(AutoExposureOverrides overrides, CancellationToken cancellationToken) =>
		GetRunningEditor().SetAutoExposureAsync(overrides, cancellationToken);

	public Task<ExposureStateResult> GetExposureStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetExposureStateAsync(cancellationToken);

	public Task<RenderVolumeCreationResult> CreateRenderVolumeAsync(
		string? name,
		string shape,
		Vector3 position,
		Vector3 size,
		float radius,
		float blendDistance,
		float priority,
		float weight,
		string? profilePath,
		string? profileJson,
		string profileFolder,
		CancellationToken cancellationToken) =>
		GetRunningEditor().CreateRenderVolumeAsync(
			name,
			shape,
			position,
			size,
			radius,
			blendDistance,
			priority,
			weight,
			profilePath,
			profileJson,
			profileFolder,
			cancellationToken);
}
