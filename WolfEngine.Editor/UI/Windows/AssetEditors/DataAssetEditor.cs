using System.Numerics;
using System.Reflection;
using ImGuiNET;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Rendering;
using WolfEngine.Vfx;

namespace WolfEngine.Editor.UI;

internal sealed class DataAssetEditor
{
	private static readonly PropertyInfo AnimationSetClipsProperty = typeof(AnimationSet).GetProperty(nameof(AnimationSet.Clips))!;

	private readonly IEditorProjectService _projectService;
	private readonly IDataAssetStore _dataAssetStore;
	private readonly IPropertyDrawerRegistry _propertyDrawerRegistry;
	private readonly IEditorAssetSnapshotService _assetSnapshotService;
	private readonly IEditorUndoRedoService _undoRedoService;
	private readonly IIconManager _icons;
	private readonly IAssetSelectionService _assetSelectionService;
	private readonly VfxAssetEditor _vfxEditor;
	private DataAssetLoadResult? _loadedAsset;
	private Guid? _loadedAssetId;
	private long _loadedAssetDatabaseRevision = -1;
	private AssetDatabaseEntry? _loadedAssetEntry;
	private EditorAssetFileSnapshot? _pendingBeforeSnapshot;
	private bool _hasPendingChanges;
	private TerrainFoliage? _summarizedFoliage;
	private int _summarizedFoliageRevision;
	private int[] _foliageTypeCounts = [];
	private int _foliageInstanceCount;

	public DataAssetEditor(
		IEditorProjectService projectService,
		IDataAssetStore dataAssetStore,
		IPropertyDrawerRegistry propertyDrawerRegistry,
		IEditorAssetSnapshotService assetSnapshotService,
		IEditorUndoRedoService undoRedoService,
		IIconManager icons,
		IAssetSelectionService assetSelectionService,
		VfxAssetEditor vfxEditor)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_dataAssetStore = dataAssetStore ?? throw new ArgumentNullException(nameof(dataAssetStore));
		_propertyDrawerRegistry = propertyDrawerRegistry ?? throw new ArgumentNullException(nameof(propertyDrawerRegistry));
		_assetSnapshotService = assetSnapshotService ?? throw new ArgumentNullException(nameof(assetSnapshotService));
		_undoRedoService = undoRedoService ?? throw new ArgumentNullException(nameof(undoRedoService));
		_icons = icons ?? throw new ArgumentNullException(nameof(icons));
		_assetSelectionService = assetSelectionService ?? throw new ArgumentNullException(nameof(assetSelectionService));
		_vfxEditor = vfxEditor ?? throw new ArgumentNullException(nameof(vfxEditor));
	}

	public void Draw(AssetDatabaseEntry asset)
	{
		if (asset.IsGenerated)
		{
			ImGui.TextUnformatted("Generated data nodes are read-only.");
			return;
		}

		if (_loadedAssetId.HasValue && _loadedAssetId.Value != asset.Id)
		{
			CommitPendingChanges();
		}

		if (FoliageAssetTypes.IsTerrainFoliage(asset))
		{
			var foliage = AssetDatabase.GetInstance<TerrainFoliage>(asset.Id);
			if (foliage is null)
			{
				ImGui.TextUnformatted("Failed to load terrain foliage.");
			}
			else
			{
				DrawFoliageSummary(foliage);
			}

			return;
		}

		var loadedAsset = EnsureLoaded(asset);

		if (loadedAsset is null)
		{
			ImGui.TextUnformatted("Failed to load data asset.");
			return;
		}

		var changed = loadedAsset.Asset is VfxAsset vfxAsset
			? _vfxEditor.Draw(vfxAsset, CreateAssetLinkSelectionButton())
			: DrawObjectProperties(loadedAsset.Asset, loadedAsset.DataAssetType, includeHeader: false);
		if (changed)
		{
			BeginPendingChange(asset);
			_hasPendingChanges = true;
		}

		if (_hasPendingChanges && ImGui.IsAnyItemActive() == false)
		{
			CommitPendingChanges();
		}
	}

	private void DrawFoliageSummary(TerrainFoliage foliage)
	{
		if (ReferenceEquals(_summarizedFoliage, foliage) == false || _summarizedFoliageRevision != foliage.Revision)
		{
			_summarizedFoliage = foliage;
			_summarizedFoliageRevision = foliage.Revision;
			_foliageTypeCounts = new int[foliage.Types.Count];
			_foliageInstanceCount = 0;
			foreach (var cell in foliage.Cells)
			{
				_foliageInstanceCount += cell.InstanceCount;
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var typeIndex = cell.GetInstance(i).TypeIndex;
					if ((uint)typeIndex < (uint)_foliageTypeCounts.Length)
					{
						_foliageTypeCounts[typeIndex]++;
					}
				}
			}
		}

		ImGui.TextWrapped("Paint and erase instances with the terrain's Foliage tool.");
		ImGui.TextUnformatted($"Total instances: {_foliageInstanceCount:N0}");
		ImGui.TextUnformatted($"Cells: {foliage.Cells.Count:N0}");
		ImGui.TextUnformatted($"Cell size: {foliage.ResolvedCellSizeMeters:0.##} m");
		ImGui.SeparatorText("Foliage types");
		for (var i = 0; i < foliage.Types.Count; i++)
		{
			var id = foliage.Types[i].NodeId;
			var name = _projectService.TryGetAsset(id, out var type) ? type.Name : $"Missing type ({id:D})";
			ImGui.TextUnformatted($"{name}  {_foliageTypeCounts[i]:N0}");
		}
	}

	private DataAssetLoadResult? EnsureLoaded(AssetDatabaseEntry asset)
	{
		if (_loadedAssetId == asset.Id && _loadedAsset is not null &&
		    _loadedAssetDatabaseRevision == _projectService.AssetDatabaseRevision)
		{
			// Asset IDs survive source renames, but the path used when saving must
			// follow the latest database entry.
			_loadedAssetEntry = asset;
			return _loadedAsset;
		}

		try
		{
			_hasPendingChanges = false;
			_pendingBeforeSnapshot = null;
			_loadedAssetId = asset.Id;
			_loadedAssetEntry = asset;
			_loadedAsset = _dataAssetStore.LoadAsset(
				_projectService.GetAbsoluteAssetPath(asset.Id, asset.RelativeAssetPath));
			_loadedAssetDatabaseRevision = _projectService.AssetDatabaseRevision;
			return _loadedAsset;
		}
		catch
		{
			_loadedAssetId = asset.Id;
			_loadedAssetEntry = asset;
			_loadedAsset = null;
			_loadedAssetDatabaseRevision = _projectService.AssetDatabaseRevision;
			return null;
		}
	}

	private bool DrawObjectProperties(object target, Type targetType, bool includeHeader, string? headerLabel = null)
	{
		if (includeHeader)
		{
			return DrawCollapsibleGroup(
				headerLabel ?? targetType.Name,
				() => DrawObjectProperties(target, targetType, includeHeader: false));
		}

		if (target is TerrainLayerSet terrainLayerSet)
		{
			return DrawTerrainLayerSetProperties(terrainLayerSet, includeHeader: false, headerLabel: null);
		}
		if (target is AnimationSet set) return DrawAnimationSet(set);
		if (target is BoneMask mask) return DrawBoneMask(mask);
		if (target is TerrainFoliage foliage)
		{
			DrawFoliageSummary(foliage);
			return false;
		}

		var changed = false;
		foreach (var property in InspectorLayout.GetEditableProperties(targetType))
		{
			InspectorLayout.DrawDecorations(property);

			ImGui.PushID(property.Name);
			try
			{
				var value = property.GetValue(target);
				var drawResult = DrawValue(property.Name, property.PropertyType, value, property);
				if (drawResult.Changed)
				{
					property.SetValue(target, drawResult.Value);
					changed = true;
				}
			}
			finally
			{
				ImGui.PopID();
			}
		}

		return changed;
	}

	private bool DrawAnimationSet(AnimationSet set)
	{
		var skeleton = set.Skeleton;
		var changed = DrawAssetRef("Skeleton", ref skeleton);
		set.Skeleton = skeleton;

		InspectorLayout.DrawDecorations(AnimationSetClipsProperty);
		var slots = set.Clips.Keys.ToArray();
		for (var slotIndex = 0; slotIndex < slots.Length; slotIndex++)
		{
			var slot = slots[slotIndex];

			ImGui.PushID(slotIndex);
			try
			{
				var name = slot;
				if (EditorUIUtility.InputText("Slot name", ref name, 128) &&
					string.IsNullOrWhiteSpace(name) == false &&
					string.Equals(name, slot, StringComparison.Ordinal) == false &&
					set.Clips.ContainsKey(name) == false)
				{
					var renamed = set.Clips[slot];
					set.Clips.Remove(slot);
					set.Clips.Add(name, renamed);
					changed = true;
				}
				else
				{
					name = slot;
				}

				var entry = set.Clips[name];
				var clip = entry.Clip;
				if (DrawAssetRef("Clip", ref clip))
				{
					entry.Clip = clip;
					changed = true;
				}

				var speed = entry.PlaybackSpeed;
				if (EditorUIUtility.InputFloat("Playback speed", ref speed))
				{
					entry.PlaybackSpeed = speed;
					changed = true;
				}

				if (ImGui.Button("Remove slot"))
				{
					set.Clips.Remove(name);
					changed = true;
				}
			}
			finally
			{
				ImGui.PopID();
			}

			InspectorLayout.DrawSpace(12.0f);
			ImGui.Separator();
			InspectorLayout.DrawSpace();
		}

		if (ImGui.Button("Add clip slot"))
		{
			var name = "Clip" + set.Clips.Count;
			while (set.Clips.ContainsKey(name))
			{
				name += "_";
			}

			set.Clips.Add(name, new AnimationSetEntry());
			changed = true;
		}

		return changed;
	}

	private bool DrawBoneMask(BoneMask mask)
	{
		var skeleton = mask.Skeleton;
		var changed = DrawAssetRef("Skeleton", ref skeleton);
		mask.Skeleton = skeleton;
		for (var i = 0; i < mask.Bones.Count; i++)
		{
			ImGui.PushID(i);
			var bone = mask.Bones[i]; var name = bone.Bone; var weight = bone.Weight; var children = bone.IncludeChildren;
			if (ImGui.InputText("Bone", ref name, 128)) { bone.Bone = name; changed = true; }
			if (ImGui.SliderFloat("Weight", ref weight, 0, 1)) { bone.Weight = weight; changed = true; }
			if (ImGui.Checkbox("Include descendants", ref children)) { bone.IncludeChildren = children; changed = true; }
			if (ImGui.Button("Remove bone")) { mask.Bones.RemoveAt(i); changed = true; }
			ImGui.PopID();
		}
		if (ImGui.Button("Add bone")) { mask.Bones.Add(new BoneMaskEntry()); changed = true; }
		return changed;
	}

	private bool DrawTerrainLayerSetProperties(TerrainLayerSet layerSet, bool includeHeader, string? headerLabel)
	{
		if (includeHeader)
		{
			return DrawCollapsibleGroup(
				headerLabel ?? nameof(TerrainLayerSet),
				() => DrawTerrainLayerSetProperties(layerSet, includeHeader: false, headerLabel: null));
		}

		var changed = false;
		var activeLayerCount = Math.Clamp(layerSet.ActiveLayerCount, 1, TerrainLayerSet.MaxLayerCount);
		if (EditorUIUtility.InputInt("Active Layer Count", ref activeLayerCount))
		{
			activeLayerCount = Math.Clamp(activeLayerCount, 1, TerrainLayerSet.MaxLayerCount);
			layerSet.ActiveLayerCount = activeLayerCount;
			changed = true;
		}

		var heightBlendSharpness = layerSet.HeightBlendSharpness;
		if (EditorUIUtility.InputFloat("Height Blend Sharpness", ref heightBlendSharpness))
		{
			layerSet.HeightBlendSharpness = heightBlendSharpness;
			changed = true;
		}

		var autoMaterialBlendDegrees = layerSet.AutoMaterialBlendDegrees;
		if (EditorUIUtility.InputFloat("Auto Material Blend (deg)", ref autoMaterialBlendDegrees))
		{
			layerSet.AutoMaterialBlendDegrees = Math.Max(autoMaterialBlendDegrees, 0.0f);
			changed = true;
		}

		layerSet.EnsureLayerCapacity(activeLayerCount);
		for (var layerIndex = 0; layerIndex < activeLayerCount; layerIndex++)
		{
			ImGui.PushID(layerIndex);
			try
			{
				if (EditorUIUtility.CollapsingHeader($"Layer {layerIndex + 1}") == false)
				{
					continue;
				}

				EditorUIUtility.BeginIndentedGroup();
				try
				{
					var layer = layerSet.GetLayer(layerIndex);
					var layerName = layer.Name;
					if (EditorUIUtility.InputText("Name", ref layerName))
					{
						layer.Name = layerName;
						changed = true;
					}

					var scale = layer.Scale;
					if (EditorUIUtility.InputFloat("Scale", ref scale))
					{
						layer.Scale = scale;
						changed = true;
					}

					var autoMaterial = layer.AutoMaterial;
					if (EditorUIUtility.Checkbox("Auto Material", ref autoMaterial))
					{
						layer.AutoMaterial = autoMaterial;
						changed = true;
					}

					if (autoMaterial)
					{
						var useMinimumSlope = layer.UseMinimumSlope;
						if (EditorUIUtility.Checkbox("Use Minimum Slope", ref useMinimumSlope))
						{
							layer.UseMinimumSlope = useMinimumSlope;
							changed = true;
						}

						if (useMinimumSlope)
						{
							var minimumSlopeDegrees = Math.Clamp(layer.MinimumSlopeDegrees, 0.0f, 90.0f);
							if (ImGui.SliderFloat("Minimum Slope", ref minimumSlopeDegrees, 0.0f, 90.0f, "%.0f deg"))
							{
								layer.MinimumSlopeDegrees = minimumSlopeDegrees;
								changed = true;
							}
						}
					}

					changed |= DrawTerrainLayerGlints(layer);
					changed |= DrawTerrainLayerAssetRef(layer, nameof(TerrainLayerDefinition.Albedo));
					changed |= DrawTerrainLayerAssetRef(layer, nameof(TerrainLayerDefinition.Normal));
					changed |= DrawTerrainLayerAssetRef(layer, nameof(TerrainLayerDefinition.Orm));
					changed |= DrawTerrainLayerAssetRef(layer, nameof(TerrainLayerDefinition.Height));
					changed |= DrawTerrainLayerAssetRef(layer, nameof(TerrainLayerDefinition.Biome));
				}
				finally
				{
					EditorUIUtility.EndIndentedGroup();
				}
			}
			finally
			{
				ImGui.PopID();
			}
		}

		return changed;
	}

	private static bool DrawCollapsibleGroup(string label, Func<bool> drawContents)
	{
		if (EditorUIUtility.CollapsingHeader(label) == false)
		{
			return false;
		}

		EditorUIUtility.BeginIndentedGroup();
		try
		{
			return drawContents();
		}
		finally
		{
			EditorUIUtility.EndIndentedGroup();
		}
	}

	private static bool DrawTerrainLayerGlints(TerrainLayerDefinition layer)
	{
		var changed = false;
		var hasGlints = layer.Glints is not null;
		if (EditorUIUtility.Checkbox("Glints", ref hasGlints))
		{
			layer.Glints = hasGlints ? new GlintSettings() : null;
			changed = true;
		}

		if (layer.Glints is not { } glints)
		{
			return changed;
		}

		var flakeSize = glints.FlakeSize;
		if (EditorUIUtility.InputFloat("Flake Size", ref flakeSize, "mm"))
		{
			glints.FlakeSize = Math.Clamp(flakeSize, GpuGlints.MinFlakeSize, GpuGlints.MaxFlakeSize);
			changed = true;
		}

		var brightness = glints.Brightness;
		if (EditorUIUtility.InputFloat("Glint Brightness", ref brightness))
		{
			glints.Brightness = Math.Clamp(brightness, GpuGlints.MinBrightness, GpuGlints.MaxBrightness);
			changed = true;
		}

		return changed;
	}

	private bool DrawTerrainLayerAssetRef(TerrainLayerDefinition layer, string propertyName)
	{
		var property = typeof(TerrainLayerDefinition).GetProperty(propertyName)
			?? throw new InvalidOperationException($"Missing terrain layer property '{propertyName}'.");
		var value = property.GetValue(layer);
		var result = _propertyDrawerRegistry.Draw(CreatePropertyDrawerContext(propertyName, property.PropertyType, value));
		if (result.Handled == false || result.Changed == false)
		{
			return false;
		}

		property.SetValue(layer, result.Value);
		return true;
	}

	private bool DrawAssetRef<T>(string label, ref AssetRef<T> value)
	{
		return _propertyDrawerRegistry.DrawAssetRef(label, ref value, CreateAssetLinkSelectionButton());
	}

	private PropertyDrawerContext CreatePropertyDrawerContext(string label, Type valueType, object? value, MemberInfo? member = null)
	{
		return new PropertyDrawerContext(
			label,
			valueType,
			value,
			Member: member,
			AssetLinkSelectionButton: CreateAssetLinkSelectionButton());
	}

	private AssetLinkSelectionButton CreateAssetLinkSelectionButton()
	{
		return new AssetLinkSelectionButton(
			_icons.Get("search"),
			assetId => _assetSelectionService.Select(assetId));
	}

	internal PropertyDrawerResult DrawValue(string label, Type valueType, object? value, MemberInfo? member = null)
	{
		if (valueType.IsArray)
		{
			return DrawArray(label, valueType, value as Array, member);
		}

		if (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(List<>))
		{
			return DrawList(label, valueType, value as System.Collections.IList, member);
		}

		var drawResult = _propertyDrawerRegistry.Draw(CreatePropertyDrawerContext(label, valueType, value, member));
		if (drawResult.Handled)
		{
			return drawResult;
		}

		if (IsNestedObjectType(valueType) == false)
		{
			DrawUnsupportedProperty(label, valueType);
			return new PropertyDrawerResult(true, false, value);
		}

		var nextValue = value;
		var changed = DrawCollapsibleGroup(label, () =>
		{
			if (nextValue is null)
			{
				var canCreate = DataAssetArrayEditing.CanCreateElement(valueType);
				ImGui.TextDisabled("Null");
				ImGui.BeginDisabled(canCreate == false);
				try
				{
					if (ImGui.Button("Create"))
					{
						nextValue = DataAssetArrayEditing.CreateElement(valueType);
						return true;
					}
				}
				finally
				{
					ImGui.EndDisabled();
				}

				return false;
			}

			return DrawObjectProperties(nextValue, nextValue.GetType(), includeHeader: false);
		});

		return new PropertyDrawerResult(true, changed, nextValue);
	}

	private PropertyDrawerResult DrawArray(string label, Type arrayType, Array? value, MemberInfo? member)
	{
		if (arrayType.IsSZArray == false)
		{
			DrawUnsupportedProperty(label, arrayType);
			return new PropertyDrawerResult(true, false, value);
		}

		var elementType = arrayType.GetElementType()!;
		var next = value;
		// Keep the ImGui ID stable when the element count changes.
		var changed = DrawCollapsibleGroup($"{label} ({value?.Length ?? 0})###Array", () =>
		{
			var removeIndex = -1;
			var elementsChanged = false;
			if (next is null || next.Length == 0)
			{
				ImGui.TextDisabled("Empty array");
			}

			for (var index = 0; index < (next?.Length ?? 0); index++)
			{
				ImGui.PushID(index);
				try
				{
					var elementResult = DrawValue($"[{index}]", elementType, next!.GetValue(index), member);
					if (elementResult.Changed)
					{
						next.SetValue(elementResult.Value, index);
						elementsChanged = true;
					}

					if (ImGui.Button("Remove element"))
					{
						removeIndex = index;
					}
				}
				finally
				{
					ImGui.PopID();
				}

				ImGui.Separator();
			}

			if (removeIndex >= 0)
			{
				next = DataAssetArrayEditing.RemoveElement(next!, removeIndex);
				elementsChanged = true;
			}

			var canAdd = DataAssetArrayEditing.CanCreateElement(elementType);
			ImGui.BeginDisabled(canAdd == false);
			try
			{
				if (ImGui.Button("Add element"))
				{
					next = DataAssetArrayEditing.AddElement(next, elementType);
					elementsChanged = true;
				}
			}
			finally
			{
				ImGui.EndDisabled();
			}

			if (canAdd == false)
			{
				ImGui.TextDisabled($"{elementType.Name} needs a public parameterless constructor to add elements.");
			}

			return elementsChanged;
		});

		return new PropertyDrawerResult(true, changed, next);
	}

	/// <summary>
	/// Draws a <see cref="List{T}"/> like an array, editing the list in place. A null list is replaced by a new one when
	/// an element is added.
	/// </summary>
	private PropertyDrawerResult DrawList(string label, Type listType, System.Collections.IList? value, MemberInfo? member)
	{
		var elementType = listType.GetGenericArguments()[0];
		var next = value;
		// Keep the ImGui ID stable when the element count changes.
		var changed = DrawCollapsibleGroup($"{label} ({value?.Count ?? 0})###List", () =>
		{
			var removeIndex = -1;
			var elementsChanged = false;
			if (next is null || next.Count == 0)
			{
				ImGui.TextDisabled("Empty list");
			}

			for (var index = 0; index < (next?.Count ?? 0); index++)
			{
				ImGui.PushID(index);
				try
				{
					var elementResult = DrawValue($"[{index}]", elementType, next![index], member);
					if (elementResult.Changed)
					{
						next[index] = elementResult.Value;
						elementsChanged = true;
					}

					if (ImGui.Button("Remove element"))
					{
						removeIndex = index;
					}
				}
				finally
				{
					ImGui.PopID();
				}

				ImGui.Separator();
			}

			if (removeIndex >= 0)
			{
				next!.RemoveAt(removeIndex);
				elementsChanged = true;
			}

			var canAdd = DataAssetArrayEditing.CanCreateElement(elementType);
			ImGui.BeginDisabled(canAdd == false);
			try
			{
				if (ImGui.Button("Add element"))
				{
					next ??= (System.Collections.IList)Activator.CreateInstance(listType)!;
					next.Add(DataAssetArrayEditing.CreateElement(elementType));
					elementsChanged = true;
				}
			}
			finally
			{
				ImGui.EndDisabled();
			}

			if (canAdd == false)
			{
				ImGui.TextDisabled($"{elementType.Name} needs a public parameterless constructor to add elements.");
			}

			return elementsChanged;
		});

		return new PropertyDrawerResult(true, changed, next);
	}

	private static bool IsNestedObjectType(Type type)
	{
		return type != typeof(string) &&
		       type.IsEnum == false &&
		       type.IsPrimitive == false &&
		       type != typeof(decimal) &&
		       type != typeof(Vector2) &&
		       type != typeof(Vector3) &&
		       type != typeof(Vector4) &&
		       type != typeof(ColorRGBA);
	}

	private static void DrawUnsupportedProperty(string propertyName, Type propertyType)
	{
		ImGui.TextDisabled($"{propertyName}: Unsupported ({propertyType.Name})");
	}

	private void BeginPendingChange(AssetDatabaseEntry asset)
	{
		if (_pendingBeforeSnapshot.HasValue)
		{
			return;
		}

		_pendingBeforeSnapshot = _assetSnapshotService.CaptureDataAssetSnapshot(asset);
	}

	private void CommitPendingChanges()
	{
		if (_hasPendingChanges == false || _pendingBeforeSnapshot is not { } before || _loadedAssetEntry is null || _loadedAsset is null)
		{
			_hasPendingChanges = false;
			_pendingBeforeSnapshot = null;
			return;
		}

		var after = _assetSnapshotService.CaptureDataAssetSnapshot(_loadedAssetEntry, _loadedAsset.DataAssetType, _loadedAsset.Asset);
		if (string.Equals(before.Json, after.Json, StringComparison.Ordinal))
		{
			_hasPendingChanges = false;
			_pendingBeforeSnapshot = null;
			return;
		}

		_assetSnapshotService.SaveDataAsset(_loadedAssetEntry, _loadedAsset.DataAssetType, _loadedAsset.Asset);
		_undoRedoService.BeginCapture("Edit Data Asset");
		_undoRedoService.CommitCapture(new DataAssetEditUndoRedoEntry("Edit Data Asset", before, after));
		_hasPendingChanges = false;
		_pendingBeforeSnapshot = null;
	}
}
