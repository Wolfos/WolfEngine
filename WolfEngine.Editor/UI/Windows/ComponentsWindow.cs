using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ImGuiNET;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

internal interface IComponentEditor
{
    void DrawEntityControls(EditorScene scene, Entity entity);
    void Draw(EditorScene scene, Entity entity, Type componentType);
    void DrawAddComponentControls(EditorScene scene, Entity entity);
}

internal class ComponentsWindow : EditorWindow, IComponentEditor
{
    private const string AddComponentPopupId = "AddComponentPopup";
    private static readonly string? LightRangeUnit = InspectorLayout.GetUnit(typeof(Light).GetField(nameof(Light.Range)));
    private static readonly Vector2 AddComponentPopupSize = new(420.0f, 320.0f);
    private static readonly MethodInfo DrawComponentEditorGenericMethod = typeof(ComponentsWindow).GetMethod(
        nameof(DrawComponentEditorGeneric),
        BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly IIconManager _icons;
    private readonly IPropertyDrawerRegistry _propertyDrawerRegistry;
    private readonly IAssetSelectionService _assetSelectionService;
    private readonly IEditorProjectService _projectService;
    private readonly IProjectTypeCatalog _projectTypeCatalog;
    private readonly IEditorInteractionState _interactionState;
    private readonly ISceneAuthoringService _sceneAuthoring;
    private readonly IEditorAssetRefreshService _assetRefreshService;
    private readonly FoliageInstanceInspector _foliageInspector;
    private readonly List<ProjectTypeDescriptor> _addableComponentTypes = new();
    private readonly List<Type> _existingComponentTypes = new();
    private readonly Dictionary<string, int> _componentNameCounts = new(StringComparer.Ordinal);
    private string _addComponentSearchText = string.Empty;
    private readonly Dictionary<TerrainEditKey, TerrainComponent> _pendingTerrainEdits = new();
	private readonly Dictionary<TerrainEditKey, IReadOnlyList<string>> _terrainLodDistanceNotes = new();
    private readonly List<Entity> _componentTargets = new();
    private Type? _pendingRemovedComponentType;
    private Type? _pendingEnabledComponentType;
    private bool _pendingComponentEnabled;
    private ISceneComponentEdit? _activeEdit;
    private EditorScene? _activeEditScene;
    private static readonly Vector2 EntityIconSize = Vector2.One * 15.5f;
    private static readonly Vector2 PickerIconSize = Vector2.One * 22.0f;

    public ComponentsWindow(
        IIconManager icons,
        IPropertyDrawerRegistry propertyDrawerRegistry,
        IAssetSelectionService assetSelectionService,
        IEditorProjectService projectService,
        IProjectTypeCatalog projectTypeCatalog,
        IEditorInteractionState interactionState,
        ISceneAuthoringService sceneAuthoring,
        IEditorAssetRefreshService assetRefreshService,
        FoliageInstanceInspector foliageInspector)
    {
        _icons = icons;
        _propertyDrawerRegistry = propertyDrawerRegistry;
        _assetSelectionService = assetSelectionService ?? throw new ArgumentNullException(nameof(assetSelectionService));
        _projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
        _projectTypeCatalog = projectTypeCatalog;
        _interactionState = interactionState;
        _sceneAuthoring = sceneAuthoring ?? throw new ArgumentNullException(nameof(sceneAuthoring));
        _assetRefreshService = assetRefreshService ?? throw new ArgumentNullException(nameof(assetRefreshService));
        _foliageInspector = foliageInspector ?? throw new ArgumentNullException(nameof(foliageInspector));
    }

    public override string Name => "Components";

    public void ResetCachedTypes()
    {
        _addableComponentTypes.Clear();
        _existingComponentTypes.Clear();
        _componentNameCounts.Clear();
        _pendingTerrainEdits.Clear();
		_terrainLodDistanceNotes.Clear();
    }

    private AssetLinkSelectionButton CreateAssetLinkSelectionButton()
    {
        return new AssetLinkSelectionButton(
            _icons.Get("search"),
            assetId => _assetSelectionService.Select(assetId));
    }

    public override void Draw(EditorScene scene)
    {
        ImGui.SetNextWindowPos(new Vector2(1041.0f, 0.0f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(239.0f, 720.0f), ImGuiCond.FirstUseEver);
        if (EditorGui.HasSelectedEntity && EditorGui.ConsumeComponentsWindowFocusRequest())
        {
            ImGui.SetNextWindowFocus();
        }

		var pushedBoldTitle = ImGuiUiSystem.PushBoldFont();
		Begin();
		var pushedRegularContent = ImGuiUiSystem.PushRegularFont();
		if (EditorGui.HasSelectedEntity)
		{
            _pendingRemovedComponentType = null;
            _pendingEnabledComponentType = null;
            DrawEntityControls(scene, EditorGui.SelectedEntity);
            Draw(scene, EditorGui.SelectedEntity, typeof(LocalTransform));
            foreach (var componentType in EditorGui.SelectedComponentTypes)
            {
                if (componentType == typeof(NameComponent) || componentType == typeof(LocalTransform))
                {
                    continue;
                }

                Draw(scene, EditorGui.SelectedEntity, componentType);
                if (_pendingRemovedComponentType is not null)
                {
                    break;
                }
            }

            if (_pendingRemovedComponentType is not null)
            {
                RemoveComponent(scene, EditorGui.SelectedEntity, _pendingRemovedComponentType);
                _pendingRemovedComponentType = null;
            }
            else if (_pendingEnabledComponentType is not null)
            {
                SetComponentEnabled(scene, _pendingEnabledComponentType, _pendingComponentEnabled);
                _pendingEnabledComponentType = null;
            }

            ImGui.Separator();
            DrawAddComponentControls(scene, EditorGui.SelectedEntity);
        }
        else if (EditorGui.TryGetSelectedFoliage(scene, out var selectedFoliage))
        {
            _foliageInspector.Draw(selectedFoliage);
        }
        else
        {
            ImGui.TextUnformatted("No entity selected.");
        }

        ImGuiUiSystem.PopFontIfPushed(pushedRegularContent);
        ImGui.End();
        ImGuiUiSystem.PopFontIfPushed(pushedBoldTitle);

        // A drag, a typed value or a picker session stays one undo step: the edit stays open while any
        // widget is active and is committed on the first frame nothing is.
        if (_activeEdit is not null && ImGui.IsAnyItemActive() == false)
        {
            CommitActiveEdit();
        }

        _foliageInspector.CommitWhenIdle();
    }

	public void DrawEntityControls(EditorScene scene, Entity entity)
	{
		if (scene.World.HasComponent<NameComponent>(entity))
		{
			Draw(scene, entity, typeof(NameComponent));
		}
		else
		{
			ImGui.TextUnformatted("Entity");
			ImGui.SameLine();
			DrawEntityEnabledToggle(scene, entity);
		}

		DrawPrefabControls(scene, entity);
		InspectorLayout.DrawSpace();
	}

	private void DrawEntityEnabledToggle(EditorScene scene, Entity entity)
	{
		var isEnabled = scene.World.IsEnabled(entity);
		if (EditorUIUtility.Checkbox("##EntityEnabled", ref isEnabled))
		{
			_sceneAuthoring.SetEnabled(scene, entity, isEnabled);
		}

		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
		{
			ImGui.SetTooltip(isEnabled ? "Entity enabled" : "Entity disabled");
		}
	}

    public void Draw(EditorScene scene, Entity entity, Type componentType)
    {
        if (Attribute.IsDefined(componentType, typeof(ExcludeFromEditorAttribute)))
            return;

        if (typeof(IEntityComponent).IsAssignableFrom(componentType) == false)
            return;

        if (TryGetComponentTargets(scene.World, componentType, out var sourceEntity) == false)
            return;

        entity = sourceEntity;

		if (componentType == typeof(NameComponent))
		{
			DrawComponentEditorGeneric<NameComponent>(scene, entity, _icons, _propertyDrawerRegistry, _interactionState);
			return;
		}

		using var section = new EditorComponentSection(componentType);

        if (componentType == typeof(TerrainComponent))
        {
            DrawTerrainComponentEditor(scene, scene.World, entity, _propertyDrawerRegistry, _interactionState);
            return;
        }

        if (componentType == typeof(LocalTransform) ||
            componentType == typeof(MeshRenderer) ||
            componentType == typeof(Light))
        {
            DrawComponentEditorGenericMethod.MakeGenericMethod(componentType)
                .Invoke(this, new object[] { scene, entity, _icons, _propertyDrawerRegistry, _interactionState });
            return;
        }

        DrawGenericComponentEditor(scene, scene.World, entity, componentType, _propertyDrawerRegistry, _interactionState);
    }

    public void DrawAddComponentControls(EditorScene scene, Entity entity)
    {
        PopulateAddableComponentTypes(scene.World, entity);

        var hasAddableComponents = _addableComponentTypes.Count > 0;
        if (hasAddableComponents == false)
        {
            ImGui.BeginDisabled();
        }

        var buttonLabel = hasAddableComponents ? "Add Component" : "No Components Available";
        if (ImGui.Button(buttonLabel, new Vector2(ImGui.GetContentRegionAvail().X, 0.0f)) && hasAddableComponents)
        {
            ImGui.OpenPopup(AddComponentPopupId);
        }

        if (hasAddableComponents == false)
        {
            ImGui.EndDisabled();
            return;
        }

        ImGui.SetNextWindowSize(AddComponentPopupSize, ImGuiCond.Appearing);
        if (ImGui.BeginPopup(AddComponentPopupId) == false)
        {
            return;
        }

        if (ImGui.IsWindowAppearing())
        {
            _addComponentSearchText = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }

        ImGui.InputText("##ComponentSearch", ref _addComponentSearchText, 256);
        ImGui.Separator();
        ImGui.BeginChild("AddComponentResults", new Vector2(0.0f, 240.0f), ImGuiChildFlags.Borders);
        try
        {
            var matchingComponentCount = 0;
            foreach (var descriptor in _addableComponentTypes)
            {
                var label = GetAddComponentLabel(descriptor);
                if (MatchesComponentSearch(descriptor, _addComponentSearchText) == false)
                {
                    continue;
                }

                matchingComponentCount++;
                ImGui.PushID(descriptor.Type.FullName);
                try
                {
                    if (ImGui.Selectable(label) == false)
                    {
                        continue;
                    }
                    
                    CommitActiveEdit();
                    _sceneAuthoring.AddComponent(scene, entity, descriptor.Type);
                    EditorGui.SelectEntity(entity, scene.World);
                    ImGui.CloseCurrentPopup();
                    break;
                }
                finally
                {
                    ImGui.PopID();
                }
            }

            if (matchingComponentCount == 0)
            {
                ImGui.TextDisabled("No matching components.");
            }
        }
        finally
        {
            ImGui.EndChild();
        }

        ImGui.EndPopup();
    }

    private void DrawComponentEditorGeneric<T>(EditorScene scene, Entity entity, IIconManager icons, IPropertyDrawerRegistry propertyDrawerRegistry, IEditorInteractionState interactionState)
        where T : struct, IEntityComponent
    {
        var world = scene.World;
        
        if (world.HasComponent<T>(entity) == false)
            return;

        ref var component = ref world.GetComponent<T>(entity);
        ImGui.PushID(typeof(T).FullName);

        if (typeof(T) == typeof(NameComponent))
        {
            ref var name = ref Unsafe.As<T, NameComponent>(ref component);
            var value = name.Name ?? string.Empty;
            if (scene.EntityIcons.TryGetValue(entity, out var iconName) == false)
            {
                iconName = "object";
            }

            var iconTexture = ResolveIconTexture(iconName, icons);
            var iconPickerPopupId = $"Icon Picker##{entity.Index}:{entity.Generation}";
			var rowY = ImGui.GetCursorPosY();
			var rowHeight = ImGui.GetFrameHeight();
			var toggleWidth = ImGui.GetFontSize() + EditorField.ControlPaddingY * 2.0f;
			ImGui.BeginGroup();
            if(ImGui.ImageButton("IconButton", iconTexture, EntityIconSize))
            {
                ImGui.OpenPopup(iconPickerPopupId);
            }

            DrawIconPickerModal(scene, entity, iconPickerPopupId, icons, _sceneAuthoring);
            ImGui.SameLine();
			ImGui.SetNextItemWidth(MathF.Max(1.0f, ImGui.GetContentRegionAvail().X - toggleWidth - ImGui.GetStyle().ItemSpacing.X));
            var hasMixedName = IsMixed(scene, typeof(NameComponent), [nameof(NameComponent.Name)]);
            if (ImGui.InputText("##value", ref value, 256))
            {
                ApplyComponentEdit(scene, typeof(NameComponent), "Edit Name", target =>
                {
                    ref var targetName = ref world.GetComponent<NameComponent>(target);
                    targetName.Name = value;
                });
            }

            if (hasMixedName && ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("Multiple values");
            }

			ImGui.SameLine();
			ImGui.SetCursorPosY(rowY + (rowHeight - toggleWidth) * 0.5f);
			DrawEntityEnabledToggle(scene, entity);
			ImGui.EndGroup();
            ImGui.PopID();
            return;
        }

        if (typeof(T) == typeof(LocalTransform))
        {
			if (EditorComponentSection.DrawHeader("Transform") == false)
			{
				ImGui.PopID();
				return;
			}

            ref var local = ref Unsafe.As<T, LocalTransform>(ref component);

            var position = local.LocalPosition;
			if (DrawWithMixedValue(
				IsTransformMixed(scene, transform => transform.LocalPosition),
				() => EditorUIUtility.InputVector3("Local position", ref position, "m")))
            {
                ApplyTransformEdit(scene, target => world.SetLocalPosition(target, position));
            }

            var rotation = local.LocalRotation;
            var eulerDegrees = EulerAngles.ToDegrees(rotation);
            if (DrawWithMixedValue(IsTransformMixed(scene, transform => transform.LocalRotation), () => EditorUIUtility.InputVector3("Rotation", ref eulerDegrees, "°")))
            {
                var nextRotation = EulerAngles.FromDegrees(eulerDegrees);
                ApplyTransformEdit(scene, target => world.SetLocalRotation(target, nextRotation));
            }

            var scale = local.LocalScale;
			if (DrawWithMixedValue(
				IsTransformMixed(scene, transform => transform.LocalScale),
				() => EditorUIUtility.InputVector3("Local scale", ref scale)))
            {
                ApplyTransformEdit(scene, target => world.SetLocalScale(target, scale));
            }

            ImGui.PopID();
            return;
        }

        if (typeof(T) == typeof(MeshRenderer))
        {
            var isOpen = BeginComponentSection(scene.World, entity, typeof(T), out var removeRequested);
            if (removeRequested)
            {
                QueueComponentRemoval(typeof(T));
                ImGui.PopID();
                return;
            }

            if (isOpen == false)
            {
                ImGui.PopID();
                return;
            }

            ref var meshRenderer = ref Unsafe.As<T, MeshRenderer>(ref component);
            var drawResult = propertyDrawerRegistry.Draw(new PropertyDrawerContext(
                nameof(MeshRenderer.MeshAsset),
                typeof(AssetRef<Mesh>),
                meshRenderer.MeshAsset,
                scene,
                entity,
                AssetLinkSelectionButton: CreateAssetLinkSelectionButton(),
                IsMixedValue: IsMixed(scene, typeof(MeshRenderer), [nameof(MeshRenderer.MeshAsset)])));
            if (drawResult.Handled && drawResult.Changed && drawResult.Value is AssetRef<Mesh> meshAsset)
            {
                ApplyMeshRendererEdit(scene, target =>
                {
                    ref var targetRenderer = ref world.GetComponent<MeshRenderer>(target);
                    targetRenderer.AssignMeshAsset(meshAsset);
                });
            }

            drawResult = propertyDrawerRegistry.Draw(new PropertyDrawerContext(
                nameof(MeshRenderer.MaterialAsset),
                typeof(AssetRef<Material>),
                meshRenderer.MaterialAsset,
                scene,
                entity,
                AssetLinkSelectionButton: CreateAssetLinkSelectionButton(),
                IsMixedValue: IsMixed(scene, typeof(MeshRenderer), [nameof(MeshRenderer.MaterialAsset)])));
            if (drawResult.Handled && drawResult.Changed && drawResult.Value is AssetRef<Material> materialAsset)
            {
                ApplyMeshRendererEdit(scene, target =>
                {
                    ref var targetRenderer = ref world.GetComponent<MeshRenderer>(target);
                    targetRenderer.AssignMaterialAsset(materialAsset);
                });
            }

            ImGui.PopID();
            return;
        }

        if (typeof(T) == typeof(Light))
        {
            var isOpen = BeginComponentSection(scene.World, entity, typeof(T), out var removeRequested);
            if (removeRequested)
            {
                QueueComponentRemoval(typeof(T));
                ImGui.PopID();
                return;
            }

            if (isOpen == false)
            {
                ImGui.PopID();
                return;
            }

            ref var light = ref Unsafe.As<T, Light>(ref component);
            var lightValue = light;
            if (DrawWithMixedValue(IsMixed(scene, typeof(Light), [nameof(Light.Type)]), () => EditorUIUtility.EnumCombo(nameof(Light.Type), ref lightValue.Type)))
            {
                ApplyLightEdit(scene, target =>
                {
                    ref var targetLight = ref world.GetComponent<Light>(target);
                    targetLight.Type = lightValue.Type;
                });
            }

            if (DrawWithMixedValue(IsMixed(scene, typeof(Light), [nameof(Light.Intensity)]), () => EditorUIUtility.InputFloat(nameof(Light.Intensity), ref lightValue.Intensity)))
            {
                ApplyLightEdit(scene, target =>
                {
                    ref var targetLight = ref world.GetComponent<Light>(target);
                    targetLight.Intensity = lightValue.Intensity;
                });
            }

            if (lightValue.Type == LightType.Point)
            {
                if (DrawWithMixedValue(IsMixed(scene, typeof(Light), [nameof(Light.Range)]), () => EditorUIUtility.InputFloat(nameof(Light.Range), ref lightValue.Range, LightRangeUnit)))
                {
                    ApplyLightEdit(scene, target =>
                    {
                        ref var targetLight = ref world.GetComponent<Light>(target);
                        targetLight.Range = lightValue.Range;
                    });
                }
            }

            var color = lightValue.Color.ToVector4();
            if (DrawWithMixedValue(IsMixed(scene, typeof(Light), [nameof(Light.Color)]), () => EditorUIUtility.ColorEdit4(nameof(Light.Color), ref color)))
            {
                var nextColor = ColorRGBA.FromVector4(color);
                ApplyLightEdit(scene, target =>
                {
                    ref var targetLight = ref world.GetComponent<Light>(target);
                    targetLight.Color = nextColor;
                });
            }

            if (lightValue.Type == LightType.Directional)
            {
				if (DrawWithMixedValue(
					IsMixed(scene, typeof(Light), [nameof(Light.HorizonFade)]),
					() => EditorUIUtility.Checkbox("Horizon fade", ref lightValue.HorizonFade)))
                {
                    ApplyLightEdit(scene, target =>
                    {
                        ref var targetLight = ref world.GetComponent<Light>(target);
                        targetLight.HorizonFade = lightValue.HorizonFade;
                    });
                }

				if (DrawWithMixedValue(
					IsMixed(scene, typeof(Light), [nameof(Light.ShadowStrength)]),
					() => EditorUIUtility.InputFloat("Shadow strength", ref lightValue.ShadowStrength)))
				{
					var nextStrength = Math.Clamp(lightValue.ShadowStrength, 0.0f, 1.0f);
					ApplyLightEdit(scene, target =>
					{
						ref var targetLight = ref world.GetComponent<Light>(target);
						targetLight.ShadowStrength = nextStrength;
					});
				}

				if (DrawWithMixedValue(
					IsMixed(scene, typeof(Light), [nameof(Light.AngularDiameter)]),
					() => EditorUIUtility.InputFloat("Angular diameter (°)", ref lightValue.AngularDiameter)))
				{
					var diameter = Light.ClampAngularDiameter(lightValue.AngularDiameter);

					ApplyLightEdit(scene, target =>
					{
						ref var targetLight = ref world.GetComponent<Light>(target);
						targetLight.AngularDiameter = diameter;
					});
				}
            }

            ImGui.PopID();
            return;
        }

        DrawGenericComponentEditor(scene, scene.World, entity, typeof(T), propertyDrawerRegistry, interactionState);
    }

    private void DrawGenericComponentEditor(EditorScene scene, World world, Entity entity, Type componentType, IPropertyDrawerRegistry propertyDrawerRegistry, IEditorInteractionState interactionState)
    {
        object componentValue;
        try
        {
            componentValue = RuntimeComponentAccessor.ReadBoxed(world, entity, componentType);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        ImGui.PushID(componentType.FullName);
        var isOpen = BeginComponentSection(world, entity, componentType, out var removeRequested);
        if (removeRequested)
        {
            QueueComponentRemoval(componentType);
            ImGui.PopID();
            return;
        }

        if (isOpen == false)
        {
            ImGui.PopID();
            return;
        }

        var edits = new List<RuntimeComponentFieldEditor.FieldEdit>();
        if (RuntimeComponentFieldEditor.ApplyPublicFields(
                componentType,
                propertyDrawerRegistry,
                ref componentValue,
                scene,
                entity,
                CreateAssetLinkSelectionButton(),
                edits,
                path => IsMixed(scene, componentType, path)))
        {
            ApplyGenericComponentEdits(scene, componentType, edits);
        }

        ImGui.PopID();
    }

    private void DrawTerrainComponentEditor(
        EditorScene scene,
        World world,
        Entity entity,
        IPropertyDrawerRegistry propertyDrawerRegistry,
        IEditorInteractionState interactionState)
    {
        var componentType = typeof(TerrainComponent);
        object componentValue;
        try
        {
            componentValue = RuntimeComponentAccessor.ReadBoxed(world, entity, componentType);
        }
        catch (InvalidOperationException)
        {
            ClearPendingTerrainEdit(world, entity);
            return;
        }

        var currentComponent = (TerrainComponent)componentValue;

		// A terrain saved with distances the engine overrides shows the ones in use, and that is not an edit to apply.
		var savedLodDistanceNotes = TerrainLodDistanceNotes.Correct(ref currentComponent);
        var key = new TerrainEditKey(world, entity);
        if (_pendingTerrainEdits.TryGetValue(key, out var stagedComponent) == false)
        {
            stagedComponent = currentComponent;
        }

        object stagedValue = stagedComponent;
        ImGui.PushID(componentType.FullName);
        var isOpen = BeginComponentSection(world, entity, componentType, out var removeRequested);
        if (removeRequested)
        {
            QueueComponentRemoval(componentType);
            ImGui.PopID();
            return;
        }

        if (isOpen == false)
        {
            ImGui.PopID();
            return;
        }

        var terrainAsset = currentComponent.TerrainAsset.Asset;
        if (RuntimeComponentFieldEditor.ApplyPublicFields(
                componentType,
                propertyDrawerRegistry,
                ref stagedValue,
                scene,
                entity,
                CreateAssetLinkSelectionButton(),
                readOnlyReason: field => GetTerrainFieldOverride(field, terrainAsset)))
        {
            stagedComponent = (TerrainComponent)stagedValue;
            _pendingTerrainEdits[key] = stagedComponent;
			_terrainLodDistanceNotes.Remove(key);
        }

		// Not while typing: the 1 of 150 can be too small where 150 is not. Nor during a click, as the notes this adds would
		// push the Apply button out from under the pointer.
		if (ImGui.IsAnyItemActive() == false &&
		    ImGui.IsAnyMouseDown() == false)
		{
			CorrectTerrainLodDistances(key, ref stagedComponent);
		}

        var hasPendingChanges = TerrainComponentEquals(stagedComponent, currentComponent) == false;
        if (hasPendingChanges == false)
        {
            _pendingTerrainEdits.Remove(key);
        }
        else
        {
            _pendingTerrainEdits[key] = stagedComponent;
        }

		if (_terrainLodDistanceNotes.TryGetValue(key, out var lodDistanceNotes) == false)
		{
			lodDistanceNotes = hasPendingChanges ? [] : savedLodDistanceNotes;
		}

		DrawTerrainLodDistanceNotes(lodDistanceNotes, TerrainLodDistanceNotes.DescribeUnused(stagedComponent));
		if (hasPendingChanges)
		{
			ImGui.TextDisabled("Changes staged until Apply.");
		}

        if (hasPendingChanges == false)
        {
            ImGui.BeginDisabled();
        }

        if (ImGui.Button("Apply Terrain Settings"))
        {
            CommitActiveEdit();

			// Going straight from typing to this button leaves no frame without an active item.
			CorrectTerrainLodDistances(key, ref stagedComponent);
            var edit = _sceneAuthoring.BeginComponentEdit(scene, [entity], componentType, "Edit TerrainComponent");
            edit.Apply(target => RuntimeComponentAccessor.WriteBoxed(world, target, componentType, stagedComponent));
            edit.Commit();
            _pendingTerrainEdits.Remove(key);
        }

        if (hasPendingChanges == false)
        {
            ImGui.EndDisabled();
        }

        ImGui.SameLine();

        if (hasPendingChanges == false)
        {
            ImGui.BeginDisabled();
        }

        if (ImGui.Button("Revert Terrain Settings"))
        {
			ClearPendingTerrainEdit(world, entity);
        }

        if (hasPendingChanges == false)
        {
            ImGui.EndDisabled();
        }

        ImGui.PopID();
    }

	private void CorrectTerrainLodDistances(TerrainEditKey key, ref TerrainComponent component)
	{
		var notes = TerrainLodDistanceNotes.Correct(ref component);
		if (notes.Count > 0)
		{
			_terrainLodDistanceNotes[key] = notes;
		}
	}

	private static void DrawTerrainLodDistanceNotes(IReadOnlyList<string> notes, string? unusedNote)
	{
		ImGui.PushStyleColor(ImGuiCol.Text, new ColorRGBA(1.0f, 0.7f, 0.3f, 1.0f));
		for (var i = 0; i < notes.Count; i++)
		{
			ImGui.TextWrapped(notes[i]);
		}

		if (unusedNote is not null)
		{
			ImGui.TextWrapped(unusedNote);
		}

		ImGui.PopStyleColor();
	}

    /// <summary>
    /// Why a terrain component field has no effect: the terrain asset sets the value itself, and the asset's value wins.
    /// See <see cref="TerrainComponent.GetResolvedTileSize"/>.
    /// </summary>
    private static string? GetTerrainFieldOverride(FieldInfo field, TerrainAsset? terrainAsset)
    {
        if (terrainAsset is null)
        {
            return null;
        }

        return field.Name switch
        {
            nameof(TerrainComponent.WorldSize) when terrainAsset.HasTileSize =>
                $"The terrain asset sets its tile size: {terrainAsset.TileSizeMeters.X:0.##} x {terrainAsset.TileSizeMeters.Y:0.##} m.",
            nameof(TerrainComponent.HeightScale) when terrainAsset.HeightScaleMeters > 0.01f =>
                $"The terrain asset sets its height scale: {terrainAsset.HeightScaleMeters:0.##} m.",
            nameof(TerrainComponent.LayerSetAsset) when terrainAsset.LayerSet.IsValid =>
                "The terrain asset sets its layer set.",
            _ => null
        };
    }

    private bool TryGetComponentTargets(World world, Type componentType, out Entity sourceEntity)
    {
        _componentTargets.Clear();
        for (var i = 0; i < EditorGui.SelectedEntities.Count; i++)
        {
            var candidate = EditorGui.SelectedEntities[i];
            if (world.IsAlive(candidate) && world.HasComponent(candidate, componentType))
            {
                _componentTargets.Add(candidate);
            }
        }

        sourceEntity = _componentTargets.Count > 0 ? _componentTargets[0] : default;
        return _componentTargets.Count > 0;
    }

    private void ApplyTransformEdit(EditorScene scene, Action<Entity> apply)
    {
        ApplyComponentEdit(scene, typeof(LocalTransform), "Edit Transform", apply);
    }

    private void ApplyLightEdit(EditorScene scene, Action<Entity> apply)
    {
        ApplyComponentEdit(scene, typeof(Light), "Edit Light", apply);
    }

    private void ApplyMeshRendererEdit(EditorScene scene, Action<Entity> apply)
    {
        ApplyComponentEdit(scene, typeof(MeshRenderer), "Edit Mesh Renderer", apply);
    }

    private void ApplyComponentEdit(EditorScene scene, Type componentType, string description, Action<Entity> apply)
    {
        if (TryGetComponentTargets(scene.World, componentType, out _) == false)
        {
            return;
        }

        var edit = GetActiveEdit(scene, componentType, description);
        edit.Apply(target =>
        {
            apply(target);
            if (componentType == typeof(MeshRenderer))
            {
                scene.World.MarkWorldTransformChanged(target);
            }
        });
    }

    private void ApplyGenericComponentEdits(EditorScene scene, Type componentType, IReadOnlyList<RuntimeComponentFieldEditor.FieldEdit> edits)
    {
        if (edits.Count == 0 || TryGetComponentTargets(scene.World, componentType, out _) == false)
        {
            return;
        }

        var edit = GetActiveEdit(scene, componentType, $"Edit {componentType.Name}");
        edit.Apply(target =>
        {
            var targetValue = RuntimeComponentAccessor.ReadBoxed(scene.World, target, componentType);
            var changed = false;
            for (var editIndex = 0; editIndex < edits.Count; editIndex++)
            {
                var fieldEdit = edits[editIndex];
                if (Equals(GetFieldValue(targetValue, fieldEdit.Path), fieldEdit.Value))
                {
                    continue;
                }

                RuntimeComponentFieldEditor.ApplyFieldEdit(targetValue, fieldEdit);
                changed = true;
            }

            if (changed)
            {
                RuntimeComponentAccessor.WriteBoxed(scene.World, target, componentType, targetValue);
            }
        });
    }

    /// <summary>
    /// Returns the open component edit for this component on the current targets, beginning a new one,
    /// and committing any other, when the scene, component or targets changed.
    /// </summary>
    private ISceneComponentEdit GetActiveEdit(EditorScene scene, Type componentType, string description)
    {
        if (_activeEdit is not null &&
            ReferenceEquals(_activeEditScene, scene) &&
            _activeEdit.ComponentType == componentType &&
            _activeEdit.Entities.SequenceEqual(_componentTargets))
        {
            return _activeEdit;
        }

        CommitActiveEdit();
        _activeEdit = _sceneAuthoring.BeginComponentEdit(scene, _componentTargets.ToArray(), componentType, description);
        _activeEditScene = scene;

        return _activeEdit;
    }

    private void CommitActiveEdit()
    {
        var edit = _activeEdit;
        _activeEdit = null;
        _activeEditScene = null;
        edit?.Commit();
    }

    private bool IsMixed(EditorScene scene, Type componentType, IReadOnlyList<string> fieldNames)
    {
        var fields = new FieldInfo[fieldNames.Count];
        for (var i = 0; i < fieldNames.Count; i++)
        {
            fields[i] = componentType.GetField(fieldNames[i], BindingFlags.Instance | BindingFlags.Public)
                ?? throw new InvalidOperationException($"Could not find field '{fieldNames[i]}' on '{componentType.FullName}'.");
        }

        return IsMixed(scene, componentType, fields);
    }

    private bool IsTransformMixed<TValue>(EditorScene scene, Func<LocalTransform, TValue> selectValue)
    {
        if (TryGetComponentTargets(scene.World, typeof(LocalTransform), out _) == false)
        {
            return false;
        }

        var firstValue = selectValue(scene.World.GetComponent<LocalTransform>(_componentTargets[0]));
        for (var i = 1; i < _componentTargets.Count; i++)
        {
            if (EqualityComparer<TValue>.Default.Equals(firstValue, selectValue(scene.World.GetComponent<LocalTransform>(_componentTargets[i]))) == false)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsMixed(EditorScene scene, Type componentType, IReadOnlyList<FieldInfo> path)
    {
        if (TryGetComponentTargets(scene.World, componentType, out _) == false)
        {
            return false;
        }

        var firstValue = GetFieldValue(RuntimeComponentAccessor.ReadBoxed(scene.World, _componentTargets[0], componentType), path);
        for (var i = 1; i < _componentTargets.Count; i++)
        {
            var value = GetFieldValue(RuntimeComponentAccessor.ReadBoxed(scene.World, _componentTargets[i], componentType), path);
            if (Equals(firstValue, value) == false)
            {
                return true;
            }
        }

        return false;
    }

    private static object? GetFieldValue(object value, IReadOnlyList<FieldInfo> path)
    {
        object? current = value;
        for (var i = 0; i < path.Count; i++)
        {
            current = current is null ? null : path[i].GetValue(current);
        }

        return current;
    }

    private static bool DrawWithMixedValue(bool isMixed, Func<bool> draw)
    {
        if (isMixed)
        {
            ImGui.TextDisabled("Multiple values");
        }

		return draw();
    }

	private bool BeginComponentSection(World world, Entity entity, Type componentType, out bool removeRequested)
	{
		_icons.TryGet("delete", out var deleteIcon);
		var enabled = world.IsComponentEnabled(entity, componentType);
		var isOpen = EditorComponentSection.DrawHeader(
			componentType.Name,
			deleteIcon,
			ref enabled,
			IsComponentEnabledMixed(world, componentType, enabled),
			out var enabledChanged,
			out removeRequested);
		if (enabledChanged)
		{
			// Applied after the components are drawn: switching moves the component within its pool.
			_pendingEnabledComponentType ??= componentType;
			_pendingComponentEnabled = enabled;
		}

		return isOpen;
	}

	private static bool IsComponentEnabledMixed(World world, Type componentType, bool enabled)
	{
		for (var i = 0; i < EditorGui.SelectedEntities.Count; i++)
		{
			var candidate = EditorGui.SelectedEntities[i];
			if (world.IsAlive(candidate) &&
			    world.HasComponent(candidate, componentType) &&
			    world.IsComponentEnabled(candidate, componentType) != enabled)
			{
				return true;
			}
		}

		return false;
	}

	private void SetComponentEnabled(EditorScene scene, Type componentType, bool enabled)
	{
		CommitActiveEdit();
		if (TryGetComponentTargets(scene.World, componentType, out _) == false)
		{
			return;
		}

		_sceneAuthoring.SetComponentEnabled(scene, _componentTargets.ToArray(), componentType, enabled);
	}

    private void RemoveComponent(EditorScene scene, Entity entity, Type componentType)
    {
        CommitActiveEdit();
        _sceneAuthoring.RemoveComponent(scene, entity, componentType);
        if (componentType == typeof(TerrainComponent))
        {
            ClearPendingTerrainEdit(scene.World, entity);
        }

        EditorGui.RefreshSelectedEntity(scene.World, requestFocus: false);
    }

    private void ClearPendingTerrainEdit(World world, Entity entity)
    {
		var key = new TerrainEditKey(world, entity);
		_pendingTerrainEdits.Remove(key);
		_terrainLodDistanceNotes.Remove(key);
    }

    private static bool TerrainComponentEquals(in TerrainComponent left, in TerrainComponent right)
    {
        return string.Equals(
            JsonSerializer.Serialize(left, AssetJson.SerializerOptions),
            JsonSerializer.Serialize(right, AssetJson.SerializerOptions),
            StringComparison.Ordinal);
    }

    private void QueueComponentRemoval(Type componentType)
    {
        _pendingRemovedComponentType ??= componentType;
    }

    private static nint ResolveIconTexture(string iconName, IIconManager icons)
    {
        if (icons.TryGet(iconName, out var textureId))
        {
            return textureId;
        }

        if (icons.TryGet("object", out textureId))
        {
            return textureId;
        }

        return 0;
    }

    private static void DrawIconPickerModal(
        EditorScene scene,
        Entity entity,
        string popupId,
        IIconManager icons,
        ISceneAuthoringService sceneAuthoring)
    {
        var isOpen = true;
        ImGui.SetNextWindowSize(new Vector2(360.0f, 260.0f), ImGuiCond.Appearing);
        if (ImGui.BeginPopupModal(popupId, ref isOpen, ImGuiWindowFlags.NoResize))
        {
            var iconNames = icons.GetNames();
            if (iconNames.Count == 0)
            {
                ImGui.TextUnformatted("No icons were found in Assets/Icons.");
            }
            else
            {
                var rowWidth = MathF.Max(ImGui.GetContentRegionAvail().X, PickerIconSize.X);
                var iconsPerRow = Math.Max(1, (int)(rowWidth / (PickerIconSize.X + 8.0f)));
                var drawnCount = 0;

                foreach (var name in iconNames)
                {
                    if (icons.TryGet(name, out var textureId) == false)
                    {
                        continue;
                    }

                    ImGui.PushID(name);
                    if (ImGui.ImageButton("##icon", textureId, PickerIconSize))
                    {
                        sceneAuthoring.SetIcon(scene, entity, name);
                        ImGui.CloseCurrentPopup();
                    }

                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip(name);
                    }

                    ImGui.PopID();
                    drawnCount++;
                    if (drawnCount % iconsPerRow != 0)
                    {
                        ImGui.SameLine();
                    }
                }
            }

            ImGui.Separator();
            if (ImGui.Button("Close"))
            {
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private void PopulateAddableComponentTypes(World world, Entity entity)
    {
        _addableComponentTypes.Clear();
        _componentNameCounts.Clear();
        world.GetComponentTypes(entity, _existingComponentTypes);

        foreach (var descriptor in _projectTypeCatalog.GetComponentTypes())
        {
            if (IsAddableComponentType(descriptor.Type, _existingComponentTypes) == false)
            {
                continue;
            }

            if (_addableComponentTypes.Any(candidate => candidate.Type == descriptor.Type))
            {
                continue;
            }

            _addableComponentTypes.Add(descriptor);
            _componentNameCounts[descriptor.DisplayName] = _componentNameCounts.GetValueOrDefault(descriptor.DisplayName) + 1;
        }

        _addableComponentTypes.Sort((left, right) =>
        {
            var displayNameComparison = StringComparer.OrdinalIgnoreCase.Compare(left.DisplayName, right.DisplayName);
            if (displayNameComparison != 0)
            {
                return displayNameComparison;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(left.QualifiedDisplayName, right.QualifiedDisplayName);
        });
    }

    private static bool IsAddableComponentType(Type componentType, List<Type> existingComponentTypes)
    {
        if (componentType is null)
        {
            return false;
        }

        if (componentType.IsValueType == false || typeof(IEntityComponent).IsAssignableFrom(componentType) == false)
        {
            return false;
        }

        if (Attribute.IsDefined(componentType, typeof(ExcludeFromEditorAttribute)) ||
            Attribute.IsDefined(componentType, typeof(EditorOnlyAttribute)) ||
            Attribute.IsDefined(componentType, typeof(ExcludeFromAddComponentAttribute)))
        {
            return false;
        }

        return existingComponentTypes.Contains(componentType) == false;
    }

    private string GetAddComponentLabel(ProjectTypeDescriptor descriptor)
    {
        return _componentNameCounts.TryGetValue(descriptor.DisplayName, out var count) && count > 1
            ? descriptor.QualifiedDisplayName
            : descriptor.DisplayName;
    }

    private static bool MatchesComponentSearch(ProjectTypeDescriptor descriptor, string searchText)
    {
        return string.IsNullOrWhiteSpace(searchText) ||
               descriptor.DisplayName.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
               descriptor.QualifiedDisplayName.Contains(searchText, StringComparison.OrdinalIgnoreCase);
    }

    private void DrawPrefabControls(EditorScene scene, Entity entity)
    {
        if (scene.EntityPrefabSourcePaths.TryGetValue(entity, out var sourcePath) == false || sourcePath.Count == 0)
        {
            return;
        }

        var prefabLabel = "Prefab";
        if (_projectService.HasOpenProject && _projectService.TryGetAsset(sourcePath[0].PrefabAssetId, out var prefabAsset))
        {
            prefabLabel = $"Prefab: {prefabAsset.Name}";
        }

        ImGui.TextDisabled(prefabLabel);
        if (ImGui.Button("Apply Overrides"))
        {
            ApplyPrefabOverrides(scene, entity);
        }

        ImGui.SameLine();
        if (ImGui.Button("Revert Overrides"))
        {
            RevertPrefabOverrides(scene, entity);
        }
    }

    private void RevertPrefabOverrides(EditorScene scene, Entity entity)
    {
        if (_projectService.HasOpenProject == false ||
            scene.EntityPrefabSourcePaths.TryGetValue(entity, out var prefabSourcePath) == false ||
            prefabSourcePath.Count == 0)
        {
            return;
        }

        var prefabEntity = new SavedEntity
        {
            PrefabSourcePath = EditorPrefabUtility.ClonePrefabSourcePath(prefabSourcePath)
        };
        if (EditorPrefabUtility.TryResolvePrefabSourceEntity(_projectService, prefabEntity, out var sourceEntity) == false)
        {
            return;
        }

        // The prefab addresses its own entities; this instance knows them by its own persistent ids.
        sourceEntity = EditorPrefabUtility.RemapPrefabSourceEntityReferences(
            sourceEntity,
            GetPrefabInstanceEntityIdMap(scene, entity));

        if (EditorPrefabUtility.IsPrefabInstanceRoot(scene, entity) &&
            scene.World.HasComponent<LocalTransform>(entity))
        {
            sourceEntity = EditorPrefabUtility.CloneEntity(sourceEntity);
            sourceEntity.LocalTransform = scene.World.GetComponent<LocalTransform>(entity).GetTransform();
        }

        ApplySavedEntityToScene(scene, entity, sourceEntity);
        _interactionState.MarkSceneDirty(scene.World);
    }

    private readonly record struct TerrainEditKey(World World, Entity Entity)
    {
        public override int GetHashCode()
        {
            return HashCode.Combine(RuntimeHelpers.GetHashCode(World), Entity);
        }
    }

    private void ApplyPrefabOverrides(EditorScene scene, Entity entity)
    {
        if (_projectService.HasOpenProject == false ||
            scene.EntityPrefabSourcePaths.TryGetValue(entity, out var prefabSourcePath) == false ||
            prefabSourcePath.Count == 0 ||
            _projectService.TryGetAsset(prefabSourcePath[0].PrefabAssetId, out var prefabAsset) == false ||
            prefabAsset.Type != AssetType.Prefab)
        {
            return;
        }
        if (_projectService.IsAssetReadOnly(prefabAsset.Id))
            throw new InvalidOperationException("Mounted prefabs are read-only. Create a project copy before applying overrides.");

        var prefabPath = _projectService.GetAbsoluteAssetPath(prefabAsset.Id, prefabAsset.RelativeAssetPath);
        var prefabFile = PrefabAssetFile.Load(prefabPath);
        var sourceEntity = prefabFile.Entities.FirstOrDefault(candidate => candidate.EntityId == prefabSourcePath[0].PrefabEntityId);
        if (sourceEntity is null)
        {
            return;
        }

        var refreshSnapshot = _assetRefreshService.CaptureOpenSceneAssets();
        var currentEntity = SerializeEntity(scene, entity, sourceEntity.EntityId);
        sourceEntity.HasName = currentEntity.HasName;
        sourceEntity.Name = currentEntity.Name;
        sourceEntity.Enabled = currentEntity.Enabled;
        sourceEntity.Icon = currentEntity.Icon;
        if (EditorPrefabUtility.IsPrefabInstanceRoot(scene, entity) == false)
        {
            sourceEntity.LocalTransform = currentEntity.LocalTransform;
        }

        var sceneToPrefabEntityIds = GetPrefabInstanceEntityIdMap(scene, entity).SceneToPrefab;
        sourceEntity.Components = currentEntity.Components.Select(EditorPrefabUtility.CloneComponent).ToList();
        for (var i = 0; i < sourceEntity.Components.Count; i++)
        {
            sourceEntity.Components[i].Data = EditorEntityReferenceUtility.RemapEntityReferences(
                sourceEntity.Components[i].Data,
                sceneToPrefabEntityIds);
        }
        if (sourceEntity.PrefabSourcePath.Count > 0 &&
            EditorPrefabUtility.TryResolvePrefabSourceEntity(_projectService, sourceEntity, out var nestedSourceEntity))
        {
            sourceEntity.PrefabOverrides = EditorPrefabUtility.ComputePrefabOverrides(sourceEntity, nestedSourceEntity);
        }
        else
        {
            sourceEntity.PrefabOverrides = new SavedPrefabOverrides();
        }

        var json = JsonSerializer.Serialize(prefabFile, AssetJson.SerializerOptions);
        File.WriteAllText(prefabPath, json);
        _projectService.RefreshAssetSource(prefabAsset.RelativeSourcePath);
        _assetRefreshService.RefreshOpenSceneAssets(refreshSnapshot);
    }

    private static EditorPrefabUtility.PrefabInstanceEntityIdMap GetPrefabInstanceEntityIdMap(EditorScene scene, Entity entity)
    {
        return scene.EntityIds.TryGetValue(entity, out var entityId) &&
               EditorPrefabUtility.BuildPrefabInstanceEntityIdMaps(scene).TryGetValue(entityId, out var entityIdMap)
            ? entityIdMap
            : EditorPrefabUtility.PrefabInstanceEntityIdMap.Empty;
    }

    private SavedEntity SerializeEntity(EditorScene scene, Entity entity, Guid entityId)
    {
        var world = scene.World;
        var hasName = world.HasComponent<NameComponent>(entity);
        var savedEntity = new SavedEntity
        {
            EntityId = entityId,
            HasName = hasName,
            Name = hasName ? world.GetComponent<NameComponent>(entity).Name ?? string.Empty : string.Empty,
            Enabled = world.IsEnabled(entity),
            Icon = scene.EntityIcons.TryGetValue(entity, out var iconName) ? iconName : string.Empty,
            LocalTransform = world.HasComponent<LocalTransform>(entity)
                ? world.GetComponent<LocalTransform>(entity).GetTransform()
                : null,
            Components = []
        };

        var componentTypes = new List<Type>();
        world.GetComponentTypes(entity, componentTypes);
        for (var i = 0; i < componentTypes.Count; i++)
        {
            var componentType = componentTypes[i];
            if (componentType == typeof(NameComponent) ||
                componentType == typeof(LocalTransform) ||
                componentType == typeof(WorldTransform) ||
                componentType == typeof(Parent) ||
                componentType == typeof(Children) ||
                componentType == typeof(Sibling) ||
                componentType == typeof(DirtyTransformRoot) ||
                Attribute.IsDefined(componentType, typeof(NotSerializedAttribute)) ||
                Attribute.IsDefined(componentType, typeof(ExcludeFromEditorAttribute)) ||
                Attribute.IsDefined(componentType, typeof(EditorOnlyAttribute)))
            {
                continue;
            }

            savedEntity.Components.Add(new SavedComponent
            {
                Type = ProjectTypeResolverUtility.GetTypeName(componentType),
                TypeId = ProjectTypeResolverUtility.GetStableTypeId(componentType),
                Enabled = world.IsComponentEnabled(entity, componentType),
                Data = EditorEntityReferenceUtility.SerializeComponentData(scene, componentType, RuntimeComponentAccessor.ReadBoxed(world, entity, componentType))
            });
        }

        return savedEntity;
    }

    private void ApplySavedEntityToScene(EditorScene scene, Entity entity, SavedEntity savedEntity)
    {
        var world = scene.World;
        if (savedEntity.HasName)
        {
            world.AddComponent(entity, new NameComponent { Name = savedEntity.Name });
        }
        else if (world.HasComponent<NameComponent>(entity))
        {
            world.RemoveComponent<NameComponent>(entity);
        }

        scene.World.SetEnabled(entity, savedEntity.Enabled);
        if (savedEntity.LocalTransform is { } localTransform)
        {
            if (world.HasComponent<LocalTransform>(entity) == false)
            {
                world.AddTransform(entity, localTransform);
            }
            else if (Matrix4x4.Decompose(localTransform, out var scale, out var rotation, out var position))
            {
                world.SetLocalPosition(entity, position);
                world.SetLocalRotation(entity, rotation);
                world.SetLocalScale(entity, scale);
            }
        }

        world.GetComponentTypes(entity, _existingComponentTypes);
        for (var i = 0; i < _existingComponentTypes.Count; i++)
        {
            var componentType = _existingComponentTypes[i];
            if (componentType == typeof(NameComponent) ||
                componentType == typeof(LocalTransform) ||
                componentType == typeof(WorldTransform) ||
                componentType == typeof(Parent) ||
                componentType == typeof(Children) ||
                componentType == typeof(Sibling) ||
                componentType == typeof(DirtyTransformRoot))
            {
                continue;
            }

            RuntimeComponentAccessor.Remove(world, entity, componentType);
        }

        for (var i = 0; i < savedEntity.Components.Count; i++)
        {
            var component = savedEntity.Components[i];
            if (ProjectTypeResolverUtility.TryResolveFromLoadedAssemblies(component.Type, out var componentType) == false)
            {
                continue;
            }

            var componentValue = ProjectTypeStateTransferUtility.DeserializeWithFieldMerge(component.Data, componentType, entityId =>
            {
                foreach (var entry in scene.EntityIds)
                {
                    if (entry.Value == entityId && scene.World.IsAlive(entry.Key))
                    {
                        return entry.Key;
                    }
                }

                return null;
            });
            RuntimeComponentAccessor.WriteBoxed(world, entity, componentType, componentValue);
            world.SetComponentEnabled(entity, componentType, component.Enabled);
        }

        if (string.IsNullOrWhiteSpace(savedEntity.Icon))
        {
            scene.EntityIcons.Remove(entity);
        }
        else
        {
            scene.EntityIcons[entity] = savedEntity.Icon;
        }

        EditorGui.SelectEntity(entity, world, requestFocus: false);
    }
}
