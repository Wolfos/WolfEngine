using System.Text.Json;
using WolfEngine.Animation;

namespace WolfEngine.Editor.UI;

/// <summary>Source document transactions; preview compilation is independent from editable data.</summary>
internal sealed class AnimationDocument
{
    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private readonly Type _type;
    private string _saved;
    private long _dirtyRevision = -1;
    private bool _dirty;
    public object Asset { get; private set; }
    public string Path { get; private set; }
    public long Revision { get; private set; }

    /// <summary>
    /// Serializes only when the revision changed, because the workspace tabs read this every frame.
    /// Every edit reaches the document through Commit, Undo or Redo, which all bump the revision.
    /// </summary>
    public bool Dirty
    {
        get
        {
            if (_dirtyRevision != Revision)
            {
                _dirty = Snapshot() != _saved;
                _dirtyRevision = Revision;
            }

            return _dirty;
        }
    }
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public AnimationDocument(string path)
    {
        Path = path; _type = AnimationAssetJson.GetAssetType(path) ?? throw new ArgumentException("Unsupported animation document.");
        Asset = AnimationAssetJson.Read(path, _type); _saved = Snapshot();
    }
    public void Relocate(string path)
    {
        if (AnimationAssetJson.GetAssetType(path) != _type) throw new ArgumentException("Incompatible animation document path.", nameof(path));
        Path = path;
    }
    public string Snapshot() => JsonSerializer.Serialize(Asset, _type, AnimationAssetJson.Options);
    public void Commit(string before)
    {
        if (before == Snapshot()) return;
        _undo.Push(before); _redo.Clear(); Revision++;
    }
    public void Edit(Action action) { var before = Snapshot(); action(); Commit(before); }
    public void Undo() { if (_undo.TryPop(out var state)) { _redo.Push(Snapshot()); Restore(state); } }
    public void Redo() { if (_redo.TryPop(out var state)) { _undo.Push(Snapshot()); Restore(state); } }
    private void Restore(string state) { Asset = JsonSerializer.Deserialize(state, _type, AnimationAssetJson.Options)!; Revision++; }
    public void Save()
    {
        AnimationAssetJson.Write(Path, Asset);
        _saved = Snapshot();
        _dirty = false;
        _dirtyRevision = Revision;
    }
}
