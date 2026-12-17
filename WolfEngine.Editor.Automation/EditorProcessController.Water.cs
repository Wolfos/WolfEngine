using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationWaterOceanResult> SetWaterOceanAsync(
		Guid? entityId,
		string materialPath,
		float seaLevel,
		WaterOceanSettings waves,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SetWaterOceanAsync(entityId, materialPath, seaLevel, waves, cancellationToken);

	public Task<AutomationWaterSampleResult> SampleWaterAsync(
		Vector3 position,
		double? timeSeconds,
		CancellationToken cancellationToken) =>
		GetRunningEditor().SampleWaterAsync(position, timeSeconds, cancellationToken);

	public Task<string> SetWaterTimeAsync(double timeSeconds, bool hold, CancellationToken cancellationToken) =>
		GetRunningEditor().SetWaterTimeAsync(timeSeconds, hold, cancellationToken);
}
