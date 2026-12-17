using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Gameplay;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Inspector fields for cross-scene references: a picker for <see cref="SceneEntityRef"/> that lists the marked
/// entities of every scene without loading them, and the read-only id of a <see cref="SceneEntityTarget"/>.
/// </summary>
internal sealed class SceneEntityRefPropertyDrawer
{
	private const string PopupId = "SceneEntityRefPickerPopup";
	private static readonly Vector2 PopupSize = new(460.0f, 340.0f);

	private readonly IEditorProjectService _project;
	private readonly Dictionary<uint, string> _searchTexts = new();
	private EditorSceneEntityTargetDirectory? _directory;
	private EditorScene? _contextScene;

	public SceneEntityRefPropertyDrawer(IEditorProjectService project)
	{
		_project = project ?? throw new ArgumentNullException(nameof(project));
	}

	/// <summary>Draws the field when it is one this drawer owns. Returns false for any other field.</summary>
	public bool TryDraw(PropertyDrawerContext context, out PropertyDrawerResult result)
	{
		if (context.ValueType == typeof(Guid) && context.Member?.DeclaringType == typeof(SceneEntityTarget))
		{
			DrawTargetId(context);
			result = new PropertyDrawerResult(true, false, context.Value);
			return true;
		}

		if (context.ValueType != typeof(SceneEntityRef))
		{
			result = default;
			return false;
		}

		var current = context.Value is SceneEntityRef reference ? reference : default;
		var changed = DrawPicker(context, current, out var next);
		result = new PropertyDrawerResult(true, changed, changed ? next : context.Value);
		return true;
	}

	/// <summary>The scene's own persistent id is the target id, so the field only ever shows it.</summary>
	private static void DrawTargetId(PropertyDrawerContext context)
	{
		var text = "Assigned when the scene is saved";
		if (context.Scene is { } scene &&
		    context.OwnerEntity is { } owner &&
		    scene.EntityIds.TryGetValue(owner, out var id) &&
		    id != Guid.Empty)
		{
			text = id.ToString("D");
		}

		EditorUIUtility.DrawLabeledField(context.Label, () =>
		{
			ImGui.TextDisabled(text);
			if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
			{
				ImGui.SetTooltip("The entity's persistent scene id. Scene entity references in any scene can point here.");
			}

			return false;
		});
	}

	private bool DrawPicker(PropertyDrawerContext context, SceneEntityRef current, out SceneEntityRef next)
	{
		_contextScene = context.Scene;
		var directory = _directory ??= new EditorSceneEntityTargetDirectory(_project, () => _contextScene);
		var preview = GetPreview(directory, current);
		var popupId = $"{PopupId}##{context.Label}";
		var selected = current;
		var changed = false;
		EditorUIUtility.PopupButton(
			context.Label,
			preview,
			popupId,
			PopupSize,
			() =>
			{
				var popupStateId = ImGui.GetID(popupId);
				if (_searchTexts.TryGetValue(popupStateId, out var searchText) == false || ImGui.IsWindowAppearing())
				{
					searchText = string.Empty;
				}

				if (ImGui.IsWindowAppearing())
				{
					ImGui.SetKeyboardFocusHere();
				}

				ImGui.InputText("##TargetSearch", ref searchText, 256);
				_searchTexts[popupStateId] = searchText;
				ImGui.Separator();
				ImGui.BeginChild("SceneEntityRefResults", new Vector2(0.0f, 260.0f), ImGuiChildFlags.Borders);
				try
				{
					if (ImGui.Selectable("None", current.IsSet == false))
					{
						selected = default;
						changed = current.IsSet;
						ImGui.CloseCurrentPopup();
					}

					var shown = 0;
					foreach (var (scene, targets) in directory.GetAllTargets())
					{
						for (var i = 0; i < targets.Count; i++)
						{
							var target = targets[i];
							var label = $"{scene.Name} / {GetTargetName(target)}";
							if (AssetLinkPickerLogic.MatchesSearch(label, searchText) == false)
							{
								continue;
							}

							shown++;
							var reference = target.ToReference();
							var isSelected = reference == current;
							ImGui.PushID(target.EntityId.ToString());
							try
							{
								if (ImGui.Selectable(label, isSelected))
								{
									selected = reference;
									changed = reference != current;
									ImGui.CloseCurrentPopup();
								}

								if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
								{
									ImGui.SetTooltip(
										$"{target.EntityId:D}\nPosition {target.Position.X:0.##}, {target.Position.Y:0.##}, {target.Position.Z:0.##}");
								}
							}
							finally
							{
								ImGui.PopID();
							}
						}
					}

					if (shown == 0)
					{
						ImGui.TextDisabled("No entity with a SceneEntityTarget matches.");
					}
				}
				finally
				{
					ImGui.EndChild();
				}
			},
			referenceKind: EditorReferenceKind.Entity);

		next = selected;
		return changed;
	}

	private string GetPreview(EditorSceneEntityTargetDirectory directory, SceneEntityRef current)
	{
		if (current.Scene.IsValid == false && current.Target == Guid.Empty)
		{
			return "None";
		}

		if (current.IsSet == false || _project.TryGetAsset(current.Scene.NodeId, out var scene) == false)
		{
			return "Missing";
		}

		return directory.TryGetTarget(current, out var target)
			? $"{scene.Name} / {GetTargetName(target)}"
			: $"{scene.Name} / Missing";
	}

	private static string GetTargetName(SceneEntityTargetInfo target)
	{
		return string.IsNullOrWhiteSpace(target.Name)
			? target.EntityId.ToString("D")
			: target.Name;
	}
}
