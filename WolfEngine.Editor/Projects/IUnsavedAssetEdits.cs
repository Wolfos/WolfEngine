namespace WolfEngine.Editor.Projects;

/// <summary>
/// Reports assets whose loaded instance holds edits that are not on disk yet. <see cref="EditorAssetInstanceRegistry"/>
/// keeps those instances when assets are refreshed, renamed or moved, since loading them again would lose the edits.
/// Can be called from any thread.
/// </summary>
internal interface IUnsavedAssetEdits
{
	bool HasUnsavedEdits(Guid assetId);
}
