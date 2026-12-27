using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

/// <summary>
/// What the Components window shows for a selected placed foliage instance: its transform, which can be edited, and the
/// assets it is drawn from, which belong to its type and are only named. A drag or typed value is one undo step.
/// </summary>
internal sealed class FoliageInstanceInspector
{
	private readonly FoliageAuthoringService _authoring;
	private readonly FoliageTypeRuntimeCache _types;
	private readonly IPropertyDrawerRegistry _propertyDrawers;
	private readonly IAssetSelectionService _assetSelection;
	private readonly IIconManager _icons;
	private FoliageInstanceEdit? _edit;

	public FoliageInstanceInspector(
		FoliageAuthoringService authoring,
		FoliageTypeRuntimeCache types,
		IPropertyDrawerRegistry propertyDrawers,
		IAssetSelectionService assetSelection,
		IIconManager icons)
	{
		_authoring = authoring ?? throw new ArgumentNullException(nameof(authoring));
		_types = types ?? throw new ArgumentNullException(nameof(types));
		_propertyDrawers = propertyDrawers ?? throw new ArgumentNullException(nameof(propertyDrawers));
		_assetSelection = assetSelection ?? throw new ArgumentNullException(nameof(assetSelection));
		_icons = icons ?? throw new ArgumentNullException(nameof(icons));
	}

	public void Draw(FoliageInstanceSelection selection)
	{
		ArgumentNullException.ThrowIfNull(selection);

		ImGui.TextUnformatted("Foliage instance");
		ImGui.TextDisabled(GetTerrainName(selection));
		InspectorLayout.DrawSpace();

		using (new EditorComponentSection(typeof(FoliageInstance)))
		{
			if (EditorComponentSection.DrawHeader("Transform"))
			{
				DrawTransform(selection);
			}
		}

		using (new EditorComponentSection(typeof(FoliageType)))
		{
			if (EditorComponentSection.DrawHeader("Foliage type"))
			{
				DrawType(selection);
			}
		}
	}

	/// <summary>Ends the open edit once no widget is in use, as the Components window does for a component.</summary>
	public void CommitWhenIdle()
	{
		if (_edit is null || ImGui.IsAnyItemActive()) return;

		_edit.Commit();
		_edit = null;
	}

	private void DrawTransform(FoliageInstanceSelection selection)
	{
		var canEdit = _authoring.CanEdit(selection);
		if (selection.SplineOwner != Guid.Empty)
		{
			ImGui.TextWrapped("Placed by a live spline. Bake the path to edit individual trees.");
			if (ImGui.Button("Select spline") && selection.Scene.TryGetEntity(selection.SplineOwner, out var path))
				EditorGui.SelectEntity(path, selection.Scene.World, requestFocus: false);
		}
		else if (canEdit == false)
		{
			ImGui.TextDisabled("This terrain is in a read-only package.");
		}

		ImGui.BeginDisabled(canEdit == false);

		// While an edit is open its own value is shown: the stored one is rounded, which would swallow small drag steps.
		var instance = _edit is { HasEnded: false } edit && edit.Id == selection.Id
			? edit.Current
			: selection.Instance;
		var changed = false;

		var position = instance.Position;
		if (EditorUIUtility.InputVector3("Local position", ref position, "m"))
		{
			instance = instance with { Position = position };
			changed = true;
		}

		var eulerDegrees = EulerAngles.ToDegrees(instance.Rotation);
		if (EditorUIUtility.InputVector3("Rotation", ref eulerDegrees, "°"))
		{
			instance = instance with { Rotation = EulerAngles.FromDegrees(eulerDegrees) };
			changed = true;
		}

		var width = instance.WidthScale;
		if (EditorUIUtility.InputFloat("Width scale", ref width))
		{
			instance = instance with { WidthScale = width };
			changed = true;
		}

		var height = instance.HeightScale;
		if (EditorUIUtility.InputFloat("Height scale", ref height))
		{
			instance = instance with { HeightScale = height };
			changed = true;
		}

		ImGui.EndDisabled();

		if (changed)
		{
			Apply(selection, instance);
		}
	}

	private void Apply(FoliageInstanceSelection selection, in FoliageInstance instance)
	{
		if (_edit is null ||
		    _edit.HasEnded ||
		    _edit.Id != selection.Id ||
		    _edit.TerrainAssetId != selection.TerrainAssetId)
		{
			_edit = _authoring.BeginInstanceEdit(selection, "Transform Foliage");
		}

		if (_edit is null || _edit.Apply(instance) == false) return;

		if (FoliageInstanceSelection.TryCreate(selection.Scene, selection.Terrain, _edit.Id, out var current))
		{
			EditorGui.SelectFoliageInstance(current);
		}
	}

	private void DrawType(FoliageInstanceSelection selection)
	{
		var selectAsset = new AssetLinkSelectionButton(_icons.Get("search"), assetId => _assetSelection.Select(assetId));
		var typeReference = selection.Type;
		_propertyDrawers.DrawReadOnlyAssetRef("Type", typeReference, selectAsset);
		if (typeReference.Asset is not { } type)
		{
			ImGui.TextDisabled("The foliage type could not be loaded.");
			return;
		}

		_propertyDrawers.DrawReadOnlyAssetRef("Prefab", type.Prefab, selectAsset);
		if (_types.Resolve(type, renderGraph: null) is not { } runtime)
		{
			ImGui.TextDisabled("The prefab has nothing to draw.");
			return;
		}

		for (var i = 0; i < runtime.Renderers.Count; i++)
		{
			var renderer = runtime.Renderers[i];
			ImGui.PushID(i);
			ImGui.SeparatorText(GetRendererLabel(runtime, renderer, i));
			_propertyDrawers.DrawReadOnlyAssetRef("Mesh", renderer.MeshAsset, selectAsset);
			_propertyDrawers.DrawReadOnlyAssetRef("Material", renderer.MaterialAsset, selectAsset);
			ImGui.PopID();
		}
	}

	private static string GetRendererLabel(FoliageTypeRuntime type, in FoliageRendererRuntime renderer, int index)
	{
		var lastLevel = Math.Min(renderer.LastLevel, type.LevelCount - 1);
		if (type.LevelCount == 1 || (renderer.FirstLevel == 0 && lastLevel == type.LevelCount - 1))
		{
			return $"Renderer {index + 1}";
		}

		return renderer.FirstLevel >= lastLevel
			? $"Renderer {index + 1} (LOD {renderer.FirstLevel})"
			: $"Renderer {index + 1} (LOD {renderer.FirstLevel}-{lastLevel})";
	}

	private static string GetTerrainName(FoliageInstanceSelection selection)
	{
		var world = selection.Scene.World;

		return world.HasComponent<NameComponent>(selection.Terrain)
			? $"On {world.GetComponent<NameComponent>(selection.Terrain).Name}"
			: "On a terrain";
	}
}
