using WolfEngine.Editor.Impostors;

namespace WolfEngine.Editor.Automation;

public sealed partial class EditorProcessController
{
	public Task<ImpostorBakeReport> BakeImpostorAsync(
		string prefabPath,
		ImpostorBakeOptions options,
		CancellationToken cancellationToken) =>
		GetRunningEditor().BakeImpostorAsync(prefabPath, options, cancellationToken);
}
