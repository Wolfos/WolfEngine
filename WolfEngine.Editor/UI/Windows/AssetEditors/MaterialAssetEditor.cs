using System.Numerics;
using System.Reflection;
using ImGuiNET;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

internal sealed class MaterialAssetEditor
{
	private readonly IEditorProjectService _projectService;
	private readonly IMaterialAssetStore _materialAssetStore;
	private readonly IMaterialTypeRegistry _materialTypeRegistry;
	private readonly IPropertyDrawerRegistry _propertyDrawerRegistry;
	private readonly IEditorAssetSnapshotService _assetSnapshotService;
	private readonly IEditorUndoRedoService _undoRedoService;
	private readonly IMaterialExtractionService _materialExtractionService;
	private readonly IEditorNotificationService _notificationService;
	private readonly IIconManager _icons;
	private readonly IAssetSelectionService _assetSelectionService;
	private readonly IMaterialFactory _materialFactory;
	private readonly ITextureFactory _textureFactory;
	private readonly IRenderViewHost _viewHost;
	private readonly RenderGraph _renderGraph;
	private readonly IWorldManager _worldManager;
	private readonly EditorRenderViews _renderViews;
	private readonly EditorViewportStateBus _viewportStateBus;
	private readonly Dictionary<string, Material> _previewMaterials = new(StringComparer.Ordinal);
	private MaterialPreviewScene? _preview;
	private bool _hostVisible = true;
	private bool _readOnly;
	private MaterialAsset? _loadedMaterialAsset;
	private Guid? _loadedMaterialAssetId;
	private long _loadedAssetDatabaseRevision = -1;
	private AssetDatabaseEntry? _loadedAssetEntry;
	private EditorAssetFileSnapshot? _pendingBeforeSnapshot;
	private bool _hasPendingChanges;

	public MaterialAssetEditor(
		IEditorProjectService projectService,
		IMaterialAssetStore materialAssetStore,
		IMaterialTypeRegistry materialTypeRegistry,
		IPropertyDrawerRegistry propertyDrawerRegistry,
		IEditorAssetSnapshotService assetSnapshotService,
		IEditorUndoRedoService undoRedoService,
		IIconManager icons,
		IAssetSelectionService assetSelectionService,
		IMaterialFactory materialFactory,
		ITextureFactory textureFactory,
		IRenderViewHost viewHost,
		RenderGraph renderGraph,
		IWorldManager worldManager,
		EditorRenderViews renderViews,
		EditorViewportStateBus viewportStateBus,
		IMaterialExtractionService materialExtractionService,
		IEditorNotificationService notificationService)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_materialAssetStore = materialAssetStore ?? throw new ArgumentNullException(nameof(materialAssetStore));
		_materialTypeRegistry = materialTypeRegistry ?? throw new ArgumentNullException(nameof(materialTypeRegistry));
		_propertyDrawerRegistry = propertyDrawerRegistry ?? throw new ArgumentNullException(nameof(propertyDrawerRegistry));
		_assetSnapshotService = assetSnapshotService ?? throw new ArgumentNullException(nameof(assetSnapshotService));
		_undoRedoService = undoRedoService ?? throw new ArgumentNullException(nameof(undoRedoService));
		_icons = icons ?? throw new ArgumentNullException(nameof(icons));
		_assetSelectionService = assetSelectionService ?? throw new ArgumentNullException(nameof(assetSelectionService));
		_materialFactory = materialFactory ?? throw new ArgumentNullException(nameof(materialFactory));
		_textureFactory = textureFactory ?? throw new ArgumentNullException(nameof(textureFactory));
		_viewHost = viewHost ?? throw new ArgumentNullException(nameof(viewHost));
		_renderGraph = renderGraph ?? throw new ArgumentNullException(nameof(renderGraph));
		_worldManager = worldManager ?? throw new ArgumentNullException(nameof(worldManager));
		_renderViews = renderViews ?? throw new ArgumentNullException(nameof(renderViews));
		_viewportStateBus = viewportStateBus ?? throw new ArgumentNullException(nameof(viewportStateBus));
		_materialExtractionService = materialExtractionService ?? throw new ArgumentNullException(nameof(materialExtractionService));
		_notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
	}

	public void SetHostVisible(bool visible)
	{
		_hostVisible = visible;
		if (!visible && _preview is { } preview)
			_viewportStateBus.PublishUiState(preview.View, SceneViewportUiState.Hidden);
	}

	public void SetReadOnly(bool readOnly) => _readOnly = readOnly;

	public void HidePreview()
	{
		_preview?.Dispose();
		_preview = null;
	}

	public void Draw(AssetDatabaseEntry asset)
	{
		if (_loadedMaterialAssetId.HasValue && _loadedMaterialAssetId.Value != asset.Id)
		{
			CommitPendingChanges();
		}
		if (asset.IsGenerated)
		{
			var runtimeMaterial = new AssetRef<Material> { NodeId = asset.Id }.Asset;
			if (runtimeMaterial is not null) DrawPreview(runtimeMaterial);
			else
			{
				HidePreview();
				ImGui.TextDisabled("Material preview unavailable.");
			}
			ImGui.TextUnformatted("Generated material");
			ImGui.TextDisabled("This material was produced from an imported 3D source and is read-only.");
			ImGui.BeginDisabled(_readOnly);
			var extract = ImGui.Button("Extract Material");
			ImGui.EndDisabled();
			if (extract)
			{
				var result = _materialExtractionService.Extract(asset);
				if (result.Success && result.AssetId is { } extractedId)
				{
					_notificationService.ReportInfo("Material extracted and scene and prefab references replaced.");
					_assetSelectionService.Select(extractedId);
					return;
				}
				_notificationService.ReportError(result.ErrorMessage ?? "Material extraction failed.");
			}
		}

		var materialAsset = EnsureMaterialAssetLoaded(asset);
		if (materialAsset is null)
		{
			HidePreview();
			ImGui.TextUnformatted("Failed to load material asset.");
			return;
		}
		if (!asset.IsGenerated)
		{
			var previewMaterial = SyncPreviewMaterial(materialAsset);
			DrawPreview(previewMaterial);
		}
		var readOnly = _readOnly || asset.IsGenerated;
		ImGui.BeginDisabled(readOnly);
		try
		{
			DrawProperties(asset, materialAsset);
		}
		finally
		{
			ImGui.EndDisabled();
		}

		if (!readOnly)
		{
			SyncPreviewMaterial(materialAsset);
			if (_hasPendingChanges && ImGui.IsAnyItemActive() == false)
			{
				CommitPendingChanges();
			}
		}
	}

	private void DrawProperties(AssetDatabaseEntry asset, MaterialAsset materialAsset)
	{
		var descriptors = _materialTypeRegistry.GetAll();
		EditorUIUtility.Combo("Material Type", materialAsset.MaterialType.ToString(), () =>
		{
			for (var i = 0; i < descriptors.Count; i++)
			{
				var descriptor = descriptors[i];
				var isSelected = descriptor.Type == materialAsset.MaterialType;
				if (ImGui.Selectable(descriptor.DisplayName, isSelected))
				{
					BeginPendingChange(asset);
					materialAsset.MaterialType = descriptor.Type;
					_hasPendingChanges = true;
				}

				if (isSelected)
				{
					ImGui.SetItemDefaultFocus();
				}
			}
		});

		var properties = materialAsset.GetActiveProperties();
		var propertyDefinitions = _materialTypeRegistry.GetPropertiesForMaterialType(materialAsset.MaterialType);
		DrawBaseColorEditor(asset, materialAsset, properties);
		var uvOffset = new Vector2(properties.UvOffsetScale.X, properties.UvOffsetScale.Y);
		var uvScale = new Vector2(properties.UvOffsetScale.Z, properties.UvOffsetScale.W);
		if (EditorUIUtility.InputVector2("UV Offset", ref uvOffset))
		{
			BeginPendingChange(asset);
			properties.UvOffsetScale = new Vector4(uvOffset.X, uvOffset.Y, uvScale.X, uvScale.Y);
			_hasPendingChanges = true;
		}
		if (EditorUIUtility.InputVector2("UV Scale", ref uvScale))
		{
			BeginPendingChange(asset);
			properties.UvOffsetScale = new Vector4(uvOffset.X, uvOffset.Y, uvScale.X, uvScale.Y);
			_hasPendingChanges = true;
		}
		DrawFloatEditor("Metallic", properties.MetallicFactor, value =>
		{
			BeginPendingChange(asset);
			properties.MetallicFactor = value;
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Roughness", properties.RoughnessFactor, value =>
		{
			BeginPendingChange(asset);
			properties.RoughnessFactor = value;
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Normal Strength", properties.NormalScale, value =>
		{
			BeginPendingChange(asset);
			properties.NormalScale = value;
			_hasPendingChanges = true;
		});
		DrawEmissiveFactorEditor(asset, properties);
		DrawFloatEditor("Emissive Intensity", properties.EmissiveIntensity, value =>
		{
			BeginPendingChange(asset);
			properties.EmissiveIntensity = MathF.Max(0.0f, value);
			_hasPendingChanges = true;
		});

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.AlphaCutoff))
		{
			var alphaCutoff = materialAsset.AlphaCutoff;
			DrawFloatEditor("Alpha Cutoff", alphaCutoff, value =>
			{
				BeginPendingChange(asset);
				materialAsset.AlphaCutoff = value;
				_hasPendingChanges = true;
			});
		}

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.DoubleSided))
		{
			DrawBoolEditor("Double Sided", materialAsset.DoubleSided, value =>
			{
				BeginPendingChange(asset);
				materialAsset.DoubleSided = value;
				_hasPendingChanges = true;
			});
		}

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.ClearCoat))
		{
			DrawClearCoatEditor(asset, materialAsset);
		}

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.Glints))
		{
			DrawGlintEditor(asset, materialAsset);
		}

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.FoliageTranslucency))
		{
			DrawFoliageEditor(asset, materialAsset.Foliage);
		}

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.TracedReflections))
		{
			DrawBoolEditor("Traced Reflections", materialAsset.TracedReflections, value =>
			{
				BeginPendingChange(asset);
				materialAsset.TracedReflections = value;
				_hasPendingChanges = true;
			});
		}

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.WaterAbsorption))
		{
			DrawWaterEditor(asset, materialAsset.Water);
		}

		if (HasProperty(propertyDefinitions, MaterialPropertyKind.ImpostorFrames))
		{
			// The frames are laid out by the baker; rebake the prefab rather than edit them here.
			var impostor = materialAsset.GetImpostorShading() ?? default;
			ImGui.TextUnformatted($"Frames: {impostor.FramesPerSide} x {impostor.FramesPerSide}, {impostor.Projection}");
		}
		DrawWindEditor(asset, materialAsset);

		ImGui.Separator();
		ImGui.TextUnformatted("Textures");
		DrawTextureAssignmentEditor(asset, properties.Textures, nameof(MaterialTextureAssignments.Albedo), "Albedo", properties.Textures.Albedo);
		DrawTextureAssignmentEditor(asset, properties.Textures, nameof(MaterialTextureAssignments.Orm), "ORM", properties.Textures.Orm);
		DrawTextureAssignmentEditor(asset, properties.Textures, nameof(MaterialTextureAssignments.Normal), "Normal", properties.Textures.Normal);
		DrawTextureAssignmentEditor(asset, properties.Textures, nameof(MaterialTextureAssignments.Emissive), "Emissive", properties.Textures.Emissive);
	}

	private Material SyncPreviewMaterial(MaterialAsset asset)
	{
		var descriptor = _materialTypeRegistry.GetDescriptor(asset.MaterialType);
		if (!_previewMaterials.TryGetValue(descriptor.ShaderPath, out var material))
		{
			// The ordinary material factory allocates the same GPU resources as a scene MeshRenderer.
			material = _materialFactory.GetMaterial(descriptor.ShaderPath, ColorRGBA.White);
			_previewMaterials.Add(descriptor.ShaderPath, material);
		}
		var properties = asset.GetActiveProperties();
		var albedo = ResolveTexture(properties.Textures.Albedo, _textureFactory.GetWhiteTexture());
		var orm = ResolveTexture(properties.Textures.Orm, _textureFactory.GetWhiteTexture());
		var normal = ResolveTexture(properties.Textures.Normal, _textureFactory.GetNeutralNormalTexture());
		var emissive = ResolveTexture(properties.Textures.Emissive, _textureFactory.GetWhiteTexture());
		var changed = !material.Color.Equals(properties.BaseColor) ||
		              material.UvOffsetScale != properties.UvOffsetScale ||
		              material.MetallicFactor != properties.MetallicFactor ||
		              material.RoughnessFactor != properties.RoughnessFactor ||
		              material.NormalScale != properties.NormalScale ||
		              material.EmissiveFactor != properties.EmissiveFactor ||
		              material.EmissiveIntensity != properties.EmissiveIntensity ||
		              !ReferenceEquals(material.AlbedoTexture, albedo) ||
		              !ReferenceEquals(material.OrmTexture, orm) ||
		              !ReferenceEquals(material.NormalTexture, normal) ||
		              !ReferenceEquals(material.EmissiveTexture, emissive) ||
		              material.AlphaMode != descriptor.RuntimeAlphaMode ||
		              material.AlphaCutoff != asset.AlphaCutoff ||
		              material.DoubleSided != asset.RendersDoubleSided() ||
		              material.Foliage != asset.GetFoliageShading() ||
		              material.Water != asset.GetWaterShading() ||
		              material.Impostor != asset.GetImpostorShading() ||
		              material.ClearCoat != asset.GetClearCoatShading() ||
		              material.Glints != asset.GetGlintShading() ||
		              material.TracedReflections != asset.UsesTracedReflections() ||
		              material.Wind != asset.Wind;
		material.Color = properties.BaseColor;
		material.UvOffsetScale = properties.UvOffsetScale;
		material.MetallicFactor = properties.MetallicFactor;
		material.RoughnessFactor = properties.RoughnessFactor;
		material.NormalScale = properties.NormalScale;
		material.EmissiveFactor = properties.EmissiveFactor;
		material.EmissiveIntensity = properties.EmissiveIntensity;
		material.AlbedoTexture = albedo;
		material.OrmTexture = orm;
		material.NormalTexture = normal;
		material.EmissiveTexture = emissive;
		material.AlphaMode = descriptor.RuntimeAlphaMode;
		material.AlphaCutoff = asset.AlphaCutoff;
		material.DoubleSided = asset.RendersDoubleSided();
		material.Foliage = asset.GetFoliageShading();
		material.Water = asset.GetWaterShading();
		material.Impostor = asset.GetImpostorShading();
		material.ClearCoat = asset.GetClearCoatShading();
		material.Glints = asset.GetGlintShading();
		material.TracedReflections = asset.UsesTracedReflections();
		material.Wind = asset.Wind;
		if (changed) _renderGraph.EnsureMaterialResources(material);
		return material;
	}

	private static Texture ResolveTexture(AssetRef<Texture> reference, Texture fallback) =>
		reference.NodeId == Guid.Empty ? fallback : reference.Asset ?? fallback;

	private void DrawPreview(Material material)
	{
		_preview ??= new MaterialPreviewScene(_viewHost, _worldManager, _renderViews, _viewportStateBus,
			new DebugPrimitiveMeshFactory().GetMesh(DebugPrimitiveType.Sphere));
		_preview.SetMaterial(material);
		var availableWidth = MathF.Max(0.0f, ImGui.GetContentRegionAvail().X);
		var size = MathF.Min(availableWidth, 256.0f);
		if (size <= 0.0f)
		{
			_viewportStateBus.PublishUiState(_preview.View, SceneViewportUiState.Hidden);
			return;
		}
		if (availableWidth > size) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availableWidth - size) * 0.5f);
		var imageMin = ImGui.GetCursorScreenPos();
		ImGui.Image(UiTextureIds.Viewport(_preview.View), new Vector2(size, size));
		var scale = ImGui.GetIO().DisplayFramebufferScale;
		var pixels = new Int2(Math.Max(0, (int)MathF.Round(size * scale.X)),
			Math.Max(0, (int)MathF.Round(size * scale.Y)));
		_viewportStateBus.PublishUiState(_preview.View, new SceneViewportUiState(
			_hostVisible && !ImGui.IsWindowCollapsed() && pixels.X > 0 && pixels.Y > 0,
			pixels, 1.0f, SceneDebugViewIds.FinalColor,
			ImGui.IsItemHovered(), ImGui.IsWindowFocused(),
			pointerAvailable: false, pointerCaptured: false, rightMousePressStartedHere: false,
			imageMin, imageMin + new Vector2(size, size)));
	}

	private MaterialAsset? EnsureMaterialAssetLoaded(AssetDatabaseEntry asset)
	{
		if (_loadedMaterialAssetId == asset.Id && _loadedMaterialAsset is not null &&
		    _loadedAssetDatabaseRevision == _projectService.AssetDatabaseRevision)
		{
			_loadedAssetEntry = asset;
			return _loadedMaterialAsset;
		}

		try
		{
			_hasPendingChanges = false;
			_pendingBeforeSnapshot = null;
			_loadedMaterialAssetId = asset.Id;
			_loadedAssetEntry = asset;
			_loadedMaterialAsset = _materialAssetStore.LoadAsset(
				_projectService.GetAbsoluteAssetPath(asset.Id, asset.RelativeAssetPath));
			_loadedAssetDatabaseRevision = _projectService.AssetDatabaseRevision;
			return _loadedMaterialAsset;
		}
		catch
		{
			_loadedMaterialAssetId = asset.Id;
			_loadedAssetEntry = asset;
			_loadedMaterialAsset = null;
			_loadedAssetDatabaseRevision = _projectService.AssetDatabaseRevision;
			return null;
		}
	}

	private void DrawBaseColorEditor(AssetDatabaseEntry asset, MaterialAsset materialAsset, MaterialSurfaceProperties properties)
	{
		var drawResult = _propertyDrawerRegistry.Draw(CreatePropertyDrawerContext(
			"Base Color",
			typeof(ColorRGBA),
			properties.BaseColor));
		if (drawResult.Changed && drawResult.Value is ColorRGBA color)
		{
			BeginPendingChange(asset);
			properties.BaseColor = color;
			_hasPendingChanges = true;
		}
	}

	private void DrawClearCoatEditor(AssetDatabaseEntry asset, MaterialAsset materialAsset)
	{
		DrawBoolEditor("Clear Coat", materialAsset.ClearCoat is not null, value =>
		{
			BeginPendingChange(asset);
			materialAsset.ClearCoat = value ? new ClearCoatMaterialSettings() : null;
			_hasPendingChanges = true;
		});

		if (materialAsset.ClearCoat is not { } clearCoat)
		{
			return;
		}

		DrawFloatEditor("Coat Strength", clearCoat.Strength, value =>
		{
			BeginPendingChange(asset);
			clearCoat.Strength = Math.Clamp(value, 0.0f, 1.0f);
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Coat Roughness", clearCoat.Roughness, value =>
		{
			BeginPendingChange(asset);
			clearCoat.Roughness = Math.Clamp(value, 0.0f, 1.0f);
			_hasPendingChanges = true;
		});
	}

	private void DrawGlintEditor(AssetDatabaseEntry asset, MaterialAsset materialAsset)
	{
		DrawBoolEditor("Glints", materialAsset.Glints is not null, value =>
		{
			BeginPendingChange(asset);
			materialAsset.Glints = value ? new GlintSettings() : null;
			_hasPendingChanges = true;
		});

		if (materialAsset.Glints is not { } glints)
		{
			return;
		}

		DrawFloatEditor("Flake Size", glints.FlakeSize, value =>
		{
			BeginPendingChange(asset);
			glints.FlakeSize = Math.Clamp(value, GpuGlints.MinFlakeSize, GpuGlints.MaxFlakeSize);
			_hasPendingChanges = true;
		}, typeof(GlintSettings).GetProperty(nameof(GlintSettings.FlakeSize)));
		DrawFloatEditor("Glint Brightness", glints.Brightness, value =>
		{
			BeginPendingChange(asset);
			glints.Brightness = Math.Clamp(value, GpuGlints.MinBrightness, GpuGlints.MaxBrightness);
			_hasPendingChanges = true;
		});
	}

	private void DrawFoliageEditor(AssetDatabaseEntry asset, FoliageMaterialSettings foliage)
	{
		ImGui.Separator();
		ImGui.TextUnformatted("Foliage");

		DrawFloatEditor("Translucency", foliage.Translucency, value =>
		{
			BeginPendingChange(asset);
			foliage.Translucency = Math.Clamp(value, 0.0f, 1.0f);
			_hasPendingChanges = true;
		});

		EditorUIUtility.Combo("Normal Mode", foliage.NormalMode.ToString(), () =>
		{
			var modes = Enum.GetValues<FoliageNormalMode>();
			for (var i = 0; i < modes.Length; i++)
			{
				var mode = modes[i];
				var isSelected = mode == foliage.NormalMode;
				if (ImGui.Selectable(mode.ToString(), isSelected))
				{
					BeginPendingChange(asset);
					foliage.NormalMode = mode;
					_hasPendingChanges = true;
				}

				if (isSelected)
				{
					ImGui.SetItemDefaultFocus();
				}
			}
		});

		DrawFloatEditor("Normal Blend", foliage.NormalBlend, value =>
		{
			BeginPendingChange(asset);
			foliage.NormalBlend = Math.Clamp(value, 0.0f, 1.0f);
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Tint Variation", foliage.TintVariation, value =>
		{
			BeginPendingChange(asset);
			foliage.TintVariation = Math.Clamp(value, 0.0f, 1.0f);
			_hasPendingChanges = true;
		});

		var healthy = foliage.HealthyTint.ToVector3();
		if (EditorUIUtility.ColorEdit3("Healthy Tint", ref healthy))
		{
			BeginPendingChange(asset);
			foliage.HealthyTint = new ColorRGBA(healthy.X, healthy.Y, healthy.Z, 1.0f);
			_hasPendingChanges = true;
		}

		var dry = foliage.DryTint.ToVector3();
		if (EditorUIUtility.ColorEdit3("Dry Tint", ref dry))
		{
			BeginPendingChange(asset);
			foliage.DryTint = new ColorRGBA(dry.X, dry.Y, dry.Z, 1.0f);
			_hasPendingChanges = true;
		}
	}

	private void DrawWaterEditor(AssetDatabaseEntry asset, WaterMaterialSettings water)
	{
		ImGui.Separator();
		ImGui.TextUnformatted("Water");

		var absorption = water.AbsorptionPerMeter;
		if (EditorUIUtility.InputVector3("Absorption Per Meter", ref absorption))
		{
			BeginPendingChange(asset);
			water.AbsorptionPerMeter = Vector3.Max(absorption, Vector3.Zero);
			_hasPendingChanges = true;
		}

		DrawFloatEditor("Foam Amount", water.FoamAmount, value =>
		{
			BeginPendingChange(asset);
			water.FoamAmount = Math.Max(0.0f, value);
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Normal Tiling", water.NormalTilingMeters, value =>
		{
			BeginPendingChange(asset);
			water.NormalTilingMeters = Math.Max(0.01f, value);
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Refraction Strength", water.RefractionStrength, value =>
		{
			BeginPendingChange(asset);
			water.RefractionStrength = Math.Clamp(value, 0.0f, 0.25f);
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Shore Fade", water.ShoreFadeMeters, value =>
		{
			BeginPendingChange(asset);
			water.ShoreFadeMeters = Math.Max(0.001f, value);
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Flow Normal Strength", water.FlowNormalStrength, value =>
		{
			BeginPendingChange(asset);
			water.FlowNormalStrength = Math.Clamp(value, 0.0f, 1.0f);
			_hasPendingChanges = true;
		});
	}

	private void DrawEmissiveFactorEditor(AssetDatabaseEntry asset, MaterialSurfaceProperties properties)
	{
		var emissiveColor = properties.EmissiveFactor;
		if (EditorUIUtility.ColorEdit3("Emissive Factor", ref emissiveColor))
		{
			BeginPendingChange(asset);
			properties.EmissiveFactor = emissiveColor;
			_hasPendingChanges = true;
		}
	}

	private void DrawWindEditor(AssetDatabaseEntry asset, MaterialAsset materialAsset)
	{
		ImGui.Separator();
		ImGui.TextUnformatted("Wind");
		var wind = materialAsset.Wind;
		var drawResult = _propertyDrawerRegistry.Draw(CreatePropertyDrawerContext("Wind Mode", typeof(WindMode), wind.Mode));
		if (drawResult.Changed && drawResult.Value is WindMode mode)
		{
			BeginPendingChange(asset);
			materialAsset.Wind = wind with { Mode = mode };
			_hasPendingChanges = true;
		}

		if (wind.Mode == WindMode.None)
		{
			return;
		}

		DrawFloatEditor("Wind Strength Scale", wind.StrengthScale, value =>
		{
			BeginPendingChange(asset);
			materialAsset.Wind = materialAsset.Wind with { StrengthScale = MathF.Max(0.0f, value) };
			_hasPendingChanges = true;
		});
		DrawFloatEditor("Wind Flutter Scale", wind.FlutterScale, value =>
		{
			BeginPendingChange(asset);
			materialAsset.Wind = materialAsset.Wind with { FlutterScale = MathF.Max(0.0f, value) };
			_hasPendingChanges = true;
		});
	}

	/// <param name="member">The member the value comes from, for its unit, or null.</param>
	private void DrawFloatEditor(string label, float currentValue, Action<float> setter, MemberInfo? member = null)
	{
		var drawResult = _propertyDrawerRegistry.Draw(
			CreatePropertyDrawerContext(label, typeof(float), currentValue) with { Member = member });
		if (drawResult.Changed && drawResult.Value is float value)
		{
			setter(value);
		}
	}

	private void DrawBoolEditor(string label, bool currentValue, Action<bool> setter)
	{
		var drawResult = _propertyDrawerRegistry.Draw(CreatePropertyDrawerContext(label, typeof(bool), currentValue));
		if (drawResult.Changed && drawResult.Value is bool value)
		{
			setter(value);
		}
	}

	private void DrawTextureAssignmentEditor(
		AssetDatabaseEntry materialEntry,
		MaterialTextureAssignments assignments,
		string propertyName,
		string label,
		AssetRef<Texture> currentValue)
	{
		var drawResult = _propertyDrawerRegistry.Draw(CreatePropertyDrawerContext(label, typeof(AssetRef<Texture>), currentValue));
		if (drawResult.Changed && drawResult.Value is AssetRef<Texture> textureReference)
		{
			BeginPendingChange(materialEntry);
			SetTextureAssignment(assignments, propertyName, textureReference.NodeId);
			_hasPendingChanges = true;
		}
	}

	private PropertyDrawerContext CreatePropertyDrawerContext(string label, Type valueType, object? value)
	{
		return new PropertyDrawerContext(
			label,
			valueType,
			value,
			AssetLinkSelectionButton: new AssetLinkSelectionButton(
				_icons.Get("search"),
				assetId => _assetSelectionService.Select(assetId)));
	}

	private static void SetTextureAssignment(MaterialTextureAssignments assignments, string propertyName, Guid value)
	{
		var reference = new AssetRef<Texture> { NodeId = value };
		switch (propertyName)
		{
			case nameof(MaterialTextureAssignments.Albedo):
				assignments.Albedo = reference;
				break;
			case nameof(MaterialTextureAssignments.Orm):
				assignments.Orm = reference;
				break;
			case nameof(MaterialTextureAssignments.Normal):
				assignments.Normal = reference;
				break;
			case nameof(MaterialTextureAssignments.Emissive):
				assignments.Emissive = reference;
				break;
			default:
				throw new InvalidOperationException($"Unknown material texture assignment '{propertyName}'.");
		}
	}

	private static bool HasProperty(IReadOnlyList<MaterialPropertyDefinition> definitions, MaterialPropertyKind kind)
	{
		for (var i = 0; i < definitions.Count; i++)
		{
			if (definitions[i].Kind == kind)
			{
				return true;
			}
		}

		return false;
	}

	private void BeginPendingChange(AssetDatabaseEntry asset)
	{
		if (_readOnly || asset.IsGenerated)
		{
			return;
		}

		if (_pendingBeforeSnapshot.HasValue)
		{
			return;
		}

		_pendingBeforeSnapshot = _assetSnapshotService.CaptureMaterialAssetSnapshot(asset);
	}

	private void CommitPendingChanges()
	{
		if (_hasPendingChanges == false || _pendingBeforeSnapshot is not { } before || _loadedAssetEntry is null ||
		    _loadedAssetEntry.IsGenerated || _loadedMaterialAsset is null)
		{
			_hasPendingChanges = false;
			_pendingBeforeSnapshot = null;
			return;
		}

		var after = _assetSnapshotService.CaptureMaterialAssetSnapshot(_loadedAssetEntry, _loadedMaterialAsset);
		if (string.Equals(before.Json, after.Json, StringComparison.Ordinal))
		{
			_hasPendingChanges = false;
			_pendingBeforeSnapshot = null;
			return;
		}

		_assetSnapshotService.SaveMaterialAsset(_loadedAssetEntry, _loadedMaterialAsset);
		_undoRedoService.BeginCapture("Edit Material Asset");
		_undoRedoService.CommitCapture(new MaterialAssetEditUndoRedoEntry("Edit Material Asset", before, after));
		_hasPendingChanges = false;
		_pendingBeforeSnapshot = null;
	}
}
