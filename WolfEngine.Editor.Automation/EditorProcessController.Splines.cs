using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationSplineState[]> GetSplinesAsync(Guid? entityId, CancellationToken cancellationToken) =>
		GetRunningEditor().GetSplinesAsync(entityId, cancellationToken);

	public Task<AutomationSplineState> EditSplineAsync(
		Guid entityId,
		string action,
		int index,
		Vector3 position,
		float t,
		string? channel,
		float value,
		CancellationToken cancellationToken) =>
		GetRunningEditor().EditSplineAsync(entityId, action, index, position, t, channel, value, cancellationToken);
}
