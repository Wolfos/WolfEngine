using System.Numerics;
using ImGuiNET;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Shows an imported skeleton and edits its humanoid description: which bone plays each <see cref="HumanoidBone"/>
/// role. Edits are kept pending until applied, since applying writes the model's import settings and reimports it.
/// </summary>
internal sealed class SkeletonAssetEditor
{
	private static readonly Vector4 ErrorColor = new(0.95f, 0.35f, 0.35f, 1.0f);

	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private Guid _loadedAssetId;
	private string _loadedSummaryJson = string.Empty;
	private string[] _boneNames = [];
	private Dictionary<string, string> _stored = new(StringComparer.Ordinal);
	private Dictionary<string, string> _pending = new(StringComparer.Ordinal);
	private string? _loadError;
	private string? _applyError;
	private IReadOnlyList<string> _applyWarnings = [];

	public SkeletonAssetEditor(IEditorProjectService projectService, IAssetMetadataStore metadataStore)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
	}

	public void Draw(AssetDatabaseEntry asset)
	{
		if (asset.TryGetSummary<SkeletonAssetSummary>(out var summary) == false)
		{
			ImGui.TextUnformatted("Skeleton summary is unavailable.");
			return;
		}

		ImGui.TextUnformatted($"Bones: {summary.BoneCount} | Root: {summary.RootBoneName}");
		ImGui.SeparatorText("Humanoid");
		if (summary.HumanoidRoleCount > 0)
		{
			ImGui.TextWrapped(
				$"Humanoid, {summary.HumanoidRoleCount} roles mapped. Clip sets and bone masks of other humanoid skeletons play on it through retargeting.");
		}
		else
		{
			ImGui.TextDisabled("Not a humanoid. Map every required role (*) to share animation with other humanoid skeletons.");
		}

		foreach (var error in summary.HumanoidErrors)
		{
			ImGui.TextColored(ErrorColor, error);
		}

		EnsureLoaded(asset);
		if (_loadError is not null)
		{
			ImGui.TextColored(ErrorColor, _loadError);
			return;
		}

		DrawApplyBar(asset);
		DrawRoleTable();
	}

	private void EnsureLoaded(AssetDatabaseEntry asset)
	{
		// A reimport rewrites the summary, so reload whenever it changes as well as when another skeleton is selected.
		if (_loadedAssetId == asset.Id && string.Equals(_loadedSummaryJson, asset.SummaryJson, StringComparison.Ordinal))
		{
			return;
		}

		var keepPending = _loadedAssetId == asset.Id && SameMapping(_pending, _stored) == false;
		_loadedAssetId = asset.Id;
		_loadedSummaryJson = asset.SummaryJson;
		_loadError = null;
		try
		{
			var skeleton = SkeletonSerializer.Read(_projectService.GetAbsoluteAssetPath(asset.Id, asset.RelativeAssetPath));
			_boneNames = skeleton.BoneNames;
			_stored = new Dictionary<string, string>(
				HumanoidRigAuthoring.GetMapping(_projectService, _metadataStore, asset.Id),
				StringComparer.Ordinal);
			if (keepPending == false)
			{
				_pending = new Dictionary<string, string>(_stored, StringComparer.Ordinal);
				_applyError = null;
				_applyWarnings = [];
			}
		}
		catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
		{
			_boneNames = [];
			_stored = new Dictionary<string, string>(StringComparer.Ordinal);
			_pending = new Dictionary<string, string>(StringComparer.Ordinal);
			_loadError = $"The skeleton could not be read: {exception.Message}";
		}
	}

	private void DrawApplyBar(AssetDatabaseEntry asset)
	{
		var dirty = SameMapping(_pending, _stored) == false;
		if (dirty == false)
		{
			ImGui.BeginDisabled();
		}

		if (ImGui.Button("Apply"))
		{
			Apply(asset);
		}

		ImGui.SameLine();
		if (ImGui.Button("Revert"))
		{
			_pending = new Dictionary<string, string>(_stored, StringComparer.Ordinal);
		}

		if (dirty == false)
		{
			ImGui.EndDisabled();
		}

		ImGui.SameLine();
		if (ImGui.Button("Clear all"))
		{
			_pending.Clear();
		}

		if (dirty)
		{
			ImGui.SameLine();
			ImGui.TextDisabled("Applying reimports the model.");
		}

		if (_applyError is not null)
		{
			ImGui.TextColored(ErrorColor, _applyError);
		}

		foreach (var warning in _applyWarnings)
		{
			ImGui.TextDisabled(warning);
		}
	}

	private void Apply(AssetDatabaseEntry asset)
	{
		try
		{
			var result = HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, asset.Id, _pending);
			_applyError = null;
			_applyWarnings = result.Warnings;

			// Reload what was stored, which also picks up the reimported summary.
			_loadedAssetId = Guid.Empty;
		}
		catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
		{
			_applyError = $"The humanoid mapping was not applied: {exception.Message}";
		}
	}

	private void DrawRoleTable()
	{
		if (ImGui.BeginTable("HumanoidRoles", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg) == false)
		{
			return;
		}

		ImGui.TableSetupColumn("Role", ImGuiTableColumnFlags.WidthFixed);
		ImGui.TableSetupColumn("Bone", ImGuiTableColumnFlags.WidthStretch);
		for (var index = 0; index < HumanoidBones.Count; index++)
		{
			var role = (HumanoidBone)index;
			var roleName = role.ToString();
			ImGui.TableNextRow();
			ImGui.TableNextColumn();
			ImGui.TextUnformatted(HumanoidBones.IsRequired(role) ? $"{roleName} *" : roleName);

			ImGui.TableNextColumn();
			ImGui.SetNextItemWidth(-1);
			var current = _pending.GetValueOrDefault(roleName, string.Empty);
			var preview = current.Length > 0 ? current : "(none)";
			if (ImGui.BeginCombo($"##{roleName}", preview) == false)
			{
				continue;
			}

			if (ImGui.Selectable("(none)", current.Length == 0))
			{
				_pending.Remove(roleName);
			}

			foreach (var bone in _boneNames)
			{
				if (ImGui.Selectable(bone, string.Equals(bone, current, StringComparison.Ordinal)))
				{
					_pending[roleName] = bone;
				}
			}

			ImGui.EndCombo();
		}

		ImGui.EndTable();
	}

	private static bool SameMapping(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
	{
		if (a.Count != b.Count)
		{
			return false;
		}

		foreach (var (role, bone) in a)
		{
			if (b.TryGetValue(role, out var other) == false || string.Equals(bone, other, StringComparison.Ordinal) == false)
			{
				return false;
			}
		}

		return true;
	}
}

/// <summary>Shows skeletons in the Asset Editor, where their humanoid description is edited.</summary>
internal sealed class SkeletonEditorAssetHandler : IEditorAssetHandler
{
	private readonly SkeletonAssetEditor _editor;

	public SkeletonEditorAssetHandler(SkeletonAssetEditor editor)
	{
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
	}

	public AssetType AssetType => AssetType.Skeleton;
	public string DisplayName => "Skeleton";
	public string ThumbnailLabel => "SKEL";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		if (asset.TryGetSummary<SkeletonAssetSummary>(out var summary) == false)
		{
			return "Skeleton";
		}

		return summary.HumanoidRoleCount > 0
			? $"Skeleton | {summary.BoneCount} bones | humanoid"
			: $"Skeleton | {summary.BoneCount} bones";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}
