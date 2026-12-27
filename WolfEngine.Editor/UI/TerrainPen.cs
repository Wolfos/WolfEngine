using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Mathematics;
using WolfEngine.Physics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

internal sealed class TerrainPen(
	ITerrainAuthoringService terrain,
	FoliageAuthoringService foliage,
	IEditorUndoRedoService history,
	IEditorSceneSnapshotService snapshots,
	IEditorPlaySession play,
	IEditorInteractionState interaction,
	RigidbodySystem physics,
	ISceneAuthoringService scenes,
	TerrainModifiers modifiers)
{
	private readonly List<Vector3> _points = [];
	private PenSettings _settings = new();
	private readonly TerrainToolSettings _layer = new();
	private EditorScene? _scene;
	private Entity _terrainEntity;
	private Entity _editedPath;
	private int _draggedPoint = -1;
	private bool _liveModifier = true;
	private string _message = "";
	private string _preset = "New preset";
	private string? _presetRoot;
	private Dictionary<string, PenSettings> _presets = new();

	private static readonly JsonSerializerOptions Json = new()
	{
		IncludeFields = true,
		WriteIndented = true
	};

	private SplineSamples Curve() => SplineMath.Sample(_points.ToArray(), false, SplineInterpolation.CatmullRom, [], 0.5f);

	public void Panel(
		EditorScene scene,
		TerrainLayerSet? layers,
		Action<TerrainToolSettings, TerrainLayerSet?> layerSelector,
		IPropertyDrawerRegistry drawers,
		string? root)
	{
		if (play.IsActive ||
			TerrainToolTarget.TryResolve(scene.World, EditorGui.SelectedEntities, out var entity) == false)
		{
			ImGui.TextWrapped("Select a terrain in edit mode.");
			return;
		}

		if (_scene != scene || _terrainEntity != entity)
		{
			_scene = scene;
			_terrainEntity = entity;
			_editedPath = default;
			_points.Clear();
			_message = "";
			_draggedPoint = -1;
		}

		if (TrySelectedSpline(scene.World, out var selected))
		{
			DrawSelectedSpline(scene, entity, selected);
			return;
		}

		DrawDraft(scene, entity, layers, layerSelector, drawers, root);
	}

	private void DrawSelectedSpline(EditorScene scene, Entity entity, Entity selected)
	{
		_draggedPoint = -1;
		ImGui.TextUnformatted("Editing selected spline");
		ImGui.TextWrapped("Click a point to move it. Shift-click the curve to insert a point. Press Escape to deselect a point.");

		if (ImGui.Button(_points.Count == 0 ? "New path" : "Resume draft"))
		{
			EditorGui.SelectEntity(entity, scene.World, requestFocus: false);
		}

		ImGui.SameLine();
		bool edit = scene.World.HasComponent<TerrainModifier>(selected) && ImGui.Button("Edit");

		if (scene.World.HasComponent<TerrainModifier>(selected))
		{
			ImGui.SameLine();
		}

		if ((ImGui.Button("Copy as draft") ||
			edit) &&
			Matrix4x4.Invert(scene.World.GetComponent<WorldTransform>(entity).LocalToWorld, out var inverse))
		{
			OpenDraft(scene, entity, selected, edit, inverse);
		}

		if (scene.World.HasComponent<Parent>(selected) == false ||
			scene.World.GetComponent<Parent>(selected).Value != entity)
		{
			if (ImGui.Button("Parent to terrain"))
			{
				_message = scenes.ReparentEntities(scene, [selected], entity).RefusalReason ?? "";
			}
		}

		if (scene.World.HasComponent<TerrainModifier>(selected) && ImGui.Button("Bake into terrain"))
		{
			try
			{
				Bake(scene, entity, selected);
			}
			catch (Exception e)
			{
				_message = e.Message;
			}
		}

		if (_message.Length > 0)
		{
			ImGui.TextWrapped(_message);
		}
	}

	private void DrawDraft(
		EditorScene scene,
		Entity entity,
		TerrainLayerSet? layers,
		Action<TerrainToolSettings, TerrainLayerSet?> layerSelector,
		IPropertyDrawerRegistry drawers,
		string? root)
	{
		ImGui.TextUnformatted($"Terrain pen   ·   {_points.Count} points");
		ImGui.TextWrapped("Click to add, drag a point to move it. Shift-click a point to remove it or the line to insert.");

		if (ImGui.Button("Remove last") && _points.Count > 0)
		{
			_points.RemoveAt(_points.Count - 1);
		}

		ImGui.SameLine();

		if (ImGui.Button("Clear"))
		{
			_points.Clear();
		}

		ImGui.SameLine();

		if (_editedPath.IsValid)
		{
			if (ImGui.Button("Cancel edit"))
			{
				if (scene.World.IsAlive(_editedPath))
				{
					EditorGui.SelectEntity(_editedPath, scene.World, requestFocus: false);
				}

				_editedPath = default;
				_points.Clear();
				_message = "";
				return;
			}

			scene.TerrainPathDraft = _editedPath;
		}
		else
		{
			ImGui.Checkbox("Live modifier", ref _liveModifier);
		}

		ImGui.PushItemWidth(168);

		try
		{
			Presets(root);
		}
		catch (Exception e)
		{
			_message = e.Message;
		}

		DrawSettings(layers, layerSelector, drawers);
		ImGui.PopItemWidth();
		var settings = _settings;
		ImGui.BeginDisabled(_points.Count < 2 || (settings.Paint || settings.Sculpt || settings.Foliage) == false);

		if (ImGui.Button(_editedPath.IsValid ? "Apply changes" : "Apply", new Vector2(-1, 0)))
		{
			try
			{
				Apply(scene, entity);
			}
			catch (Exception e)
			{
				_message = e.Message;
			}
		}

		ImGui.EndDisabled();

		if (_message.Length > 0)
		{
			ImGui.TextWrapped(_message);
		}
	}

	internal static bool TrySelectedSpline(World world, out Entity selected)
	{
		selected = EditorGui.SelectedEntities.Count == 1 ? EditorGui.SelectedEntities[0] : default;

		return selected.IsValid &&
			world.IsAlive(selected) &&
			world.HasComponent<Spline>(selected) &&
			world.HasComponent<WorldTransform>(selected);
	}

	internal static Entity CreatePath(
		TerrainModifiers modifiers,
		EditorScene scene,
		Entity terrainEntity,
		IReadOnlyList<Vector3> points,
		PenSettings settings)
	{
		var world = scene.World;

		if (EditorPrefabUtility.IsPrefabEntity(scene, terrainEntity))
		{
			throw new InvalidOperationException("Cannot parent a terrain path to a prefab instance.");
		}

		var order = modifiers.Paths(scene, terrainEntity).Select(p => p.Modifier.Order).DefaultIfEmpty(-1).Max();

		// Pen points are already terrain-local. Keep the pivot at the first point.
		var origin = points[0];
		var created = world.CreateEntity("Terrain path", origin, Quaternion.Identity, Vector3.One);
		world.SetParent(created, terrainEntity);
		world.AddComponent(created, new Spline { Points = points.Select(p => p - origin).ToArray() });
		var terrainAsset = world.GetComponent<TerrainComponent>(terrainEntity).TerrainAsset;
		world.AddComponent(created, new TerrainModifier(terrainAsset, settings)
		{
			Order = order < int.MaxValue ? order + 1 : order
		});

		if (settings.Foliage)
		{
			world.AddComponent(created, new SplineFoliage(settings));
		}

		return created;
	}

	private void Bake(EditorScene scene, Entity entity, Entity selected)
	{
		var paths = modifiers.Paths(scene, entity);
		var first = paths.OrderBy(p => p.Modifier.Order).ThenBy(p => p.Id).FirstOrDefault();

		if (paths.Count == 0 || first.Id != scene.EntityIds[selected])
		{
			throw new InvalidOperationException("Bake the first enabled path in terrain order first.");
		}

		if (scene.World.HasComponent<SplineFoliage>(selected) && first.Row.Type.IsValid == false)
		{
			throw new InvalidOperationException("Enable the foliage row and assign its type before baking.");
		}

		var settings = first.Settings();
		var path = first.Sample();
		terrain.EndStroke();
		foliage.EndStroke();
		modifiers.Update(scene);
		var author = (TerrainAuthoringService)terrain;
		((EditorUndoRedoService)history).RunGroup("Bake terrain path", () =>
		{
			if (settings.Sculpt)
			{
				author.ApplyPath(scene, entity, path, settings, true);
			}

			if (settings.Paint)
			{
				author.ApplyPath(scene, entity, path, settings, false);
			}

			if (settings.Foliage)
			{
				foliage.PlantRow(scene, entity, first.Row.Type, TerrainPenPath.Plants(path, settings));
				Remove(typeof(SplineFoliage));
			}

			Remove(typeof(TerrainModifier));
		});
		_message = "Baked into the base terrain. The spline remains editable.";

		void Remove(Type type)
		{
			if (scenes.RemoveComponent(scene, selected, type).RefusalReason is { } reason)
			{
				throw new InvalidOperationException(reason);
			}
		}
	}

	private void Presets(string? root)
	{
		if (root == null)
		{
			return;
		}

		var file = Path.Combine(root, "TerrainPenPresets.json");

		if (_presetRoot != root)
		{
			_presets = File.Exists(file)
					? JsonSerializer.Deserialize<Dictionary<string, PenSettings>>(File.ReadAllText(file), Json) ?? new()
					: new();
			_presetRoot = root;
		}

		if (ImGui.BeginCombo("Preset", _preset))
		{
			foreach (var (name, value) in _presets)
			{
				if (ImGui.Selectable(name))
				{
					_settings = value with { };
					_preset = name;
				}
			}

			ImGui.EndCombo();
		}

		ImGui.InputText("##presetName", ref _preset, 64);
		ImGui.SameLine();

		if (ImGui.Button(_presets.ContainsKey(_preset) ? "Update preset" : "Save preset") &&
			string.IsNullOrWhiteSpace(_preset) == false)
		{
			_presets[_preset] = _settings with
			{
			};
			File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(_presets, Json));
			File.Move(file + ".tmp", file, true);
		}
	}

	internal static void ReplacePath(
		ISceneAuthoringService authoring,
		EditorScene scene,
		Entity entity,
		Entity selected,
		IReadOnlyList<Vector3> points,
		PenSettings settings)
	{
		var world = scene.World;

		if (world.IsAlive(selected) == false ||
			world.HasComponent<TerrainModifier>(selected) == false ||
			world.HasComponent<Spline>(selected) == false ||
			world.HasComponent<WorldTransform>(selected) == false ||
			Matrix4x4.Invert(world.GetComponent<WorldTransform>(selected).LocalToWorld, out var inverse) == false)
		{
			throw new InvalidOperationException("The original path is unavailable. Cancel this edit.");
		}

		var modifier = world.GetComponent<TerrainModifier>(selected);

		if (modifier.Terrain.NodeId != world.GetComponent<TerrainComponent>(entity).TerrainAsset.NodeId)
		{
			throw new InvalidOperationException("The path now targets a different terrain.");
		}

		var matrix = world.GetComponent<WorldTransform>(entity).LocalToWorld * inverse;
		var shape = world.GetComponent<Spline>(selected);
		shape.Points = points.Select(p => Vector3.Transform(p, matrix)).ToArray();
		Set(shape);
		Set(new TerrainModifier(modifier.Terrain, settings) { Order = modifier.Order });

		if (settings.Foliage)
		{
			if (world.HasComponent<SplineFoliage>(selected) == false)
			{
				Check(authoring.AddComponent(scene, selected, typeof(SplineFoliage)));
			}

			Set(new SplineFoliage(settings));
		}
		else if (world.HasComponent<SplineFoliage>(selected))
		{
			Check(authoring.RemoveComponent(scene, selected, typeof(SplineFoliage)));
		}

		void Set<T>(T value)
			where T : struct, IEntityComponent
		{
			var change = authoring.BeginComponentEdit(scene, [selected], typeof(T), "Edit terrain path");
			change.Apply(e => world.GetComponent<T>(e) = value);
			change.Commit();
		}

		static void Check(SceneAuthoringResult result)
		{
			if (result.RefusalReason is { } reason)
			{
				throw new InvalidOperationException(reason);
			}
		}
	}

	private void Apply(EditorScene scene, Entity entity)
	{
		var path = Curve();

		if (path.Count < 2)
		{
			throw new InvalidOperationException("Choose two distinct points.");
		}

		var settings = _settings;
		var type = new AssetRef<FoliageType>
		{
			NodeId = settings.Type
		};

		if (settings.Foliage && (type.IsValid == false || type.Asset == null))
		{
			throw new InvalidOperationException("Choose a foliage type.");
		}

		if (history is not EditorUndoRedoService undo || terrain is not TerrainAuthoringService author)
		{
			throw new InvalidOperationException("Terrain editing unavailable.");
		}

		terrain.EndStroke();
		foliage.EndStroke();
		int planted = 0;
		undo.RunGroup("Terrain pen", () =>
		{
			if (_liveModifier == false && settings.Sculpt)
			{
				author.ApplyPath(scene, entity, path, settings, true);
			}

			if (_liveModifier == false && settings.Paint)
			{
				author.ApplyPath(scene, entity, path, settings, false);
			}

			if (_liveModifier == false && settings.Foliage)
			{
				planted = foliage.PlantRow(scene, entity, type, TerrainPenPath.Plants(path, settings));
			}

			if (_editedPath.IsValid)
			{
				ReplacePath(scenes, scene, entity, _editedPath, _points, settings);
				EditorGui.SelectEntity(_editedPath, scene.World, requestFocus: false);
				scene.TerrainPathDraft = default;
				_editedPath = default;
			}
			else if (_liveModifier)
			{
				var created = CreatePath(modifiers, scene, entity, _points, settings);
				snapshots.EnsurePersistentEntityId(scene, entity);
				snapshots.EnsurePersistentEntityId(scene, created);
				interaction.MarkSceneDirty();
				history.BeginCapture("Create terrain path");
				var snapshot = snapshots.CaptureDeletedEntities(scene, [created]);
				history.CommitCapture(new EntityCreationUndoRedoEntry("Create terrain path", snapshot));
				EditorGui.SelectEntity(created, scene.World, requestFocus: false);
			}
		});
		_message = _liveModifier
				? ""
				: $"Applied {path.Length:F1} m" + (settings.Foliage
				? $", planted {planted}."
				: ".");
		_points.Clear();
		_draggedPoint = -1;
	}

	public void Draw(EditorScene scene, Entity entity, SceneViewportUiState viewport, ViewProjection projection)
	{
		if (scene != _scene || entity != _terrainEntity || play.IsActive)
		{
			return;
		}

		var matrix = scene.World.GetComponent<WorldTransform>(entity).LocalToWorld;
		var surface = TerrainRuntimeRegistry.GetOrCreateRuntime(scene.World, entity);

		if (surface.EnsureSampling(scene.World.GetComponent<TerrainComponent>(entity)) == false)
		{
			return;
		}

		var draw = ImGui.GetWindowDrawList();
		var view = new SplineToolView(viewport, projection.WorldToClip, draw);
		var mouse = ImGui.GetMousePos();
		bool Project(Vector3 p, out Vector2 screen) => view.TryProject(Vector3.Transform(p, matrix), out screen);
		Vector3 Ground(Vector3 p) => surface.TrySampleLocalSurface(p.X, p.Z, out var pos, out _) ? pos : p;
		int hoveredPoint = -1, insertionIndex = -1;
		float nearestDistanceSquared = 100;
		var curve = Curve();
		draw.PushClipRect(viewport.ImageMin, viewport.ImageMax, true);

		for (int side = -1; side <= 1; side++)
		{
			if (side != 0 && _settings.Paint == false && _settings.Sculpt == false)
			{
				continue;
			}

			Vector2? previous = null;

			for (int i = 0; i < curve.Count; i++)
			{
				var p = curve.Positions[i] + curve.Rights[i] * (side * TerrainPenPath.HalfWidth(_settings, curve.Distances[i]));

				if (_settings.Sculpt == false)
				{
					p = Ground(p);
				}

				if (Project(p, out var screen) == false)
				{
					previous = null;
					continue;
				}

				if (previous is { } start)
				{
					draw.AddLine(start, screen, side == 0 ? 0xff46cfff : 0xccffffff, 2);
				}

				previous = screen;
				float distanceSquared = Vector2.DistanceSquared(mouse, screen);

				if (side == 0 && distanceSquared < nearestDistanceSquared)
				{
					nearestDistanceSquared = distanceSquared;
					insertionIndex = Math.Min(_points.Count, 1 + (int)curve.Parameters[i]);
				}
			}
		}

		foreach (var plant in TerrainPenPath.Plants(curve, _settings))
		{
			if (surface.TrySampleLocalSurface(plant.Position.X, plant.Position.Y, out var p, out _) &&
				Project(p, out var marker))
			{
				draw.AddCircleFilled(marker, 4 * plant.Scale, 0xff68ef82);
			}
		}

		for (int i = 0; i < _points.Count; i++)
		{
			if (Project(_points[i], out var screen) == false)
			{
				continue;
			}

			if (Vector2.DistanceSquared(mouse, screen) < 81)
			{
				hoveredPoint = i;
			}

			draw.AddCircleFilled(screen, 6, hoveredPoint == i ? 0xffffffff : 0xff46cfff);
		}

		draw.PopClipRect();
		HandlePointer(scene, entity, viewport, projection, matrix, mouse, hoveredPoint, insertionIndex);
	}

	private void DrawSettings(
		TerrainLayerSet? layers,
		Action<TerrainToolSettings, TerrainLayerSet?> layerSelector,
		IPropertyDrawerRegistry drawers)
	{
		var settings = _settings;
		settings.Clamp();
		ImGui.Checkbox("Paint", ref settings.Paint);
		ImGui.SameLine();
		ImGui.Checkbox("Sculpt", ref settings.Sculpt);
		ImGui.SameLine();
		ImGui.Checkbox("Foliage", ref settings.Foliage);

		if (settings.Paint || settings.Sculpt)
		{
			ImGui.SliderFloat("Width (m)", ref settings.Width, 0.25f, 20);
			ImGui.SliderFloat("Edge variation", ref settings.Irregularity, 0, 0.4f);
		}

		if (settings.Paint)
		{
			_layer.LayerIndex = settings.Layer;
			layerSelector(_layer, layers);
			settings.Layer = _layer.LayerIndex;
			ImGui.SliderFloat("Paint falloff (m)", ref settings.Feather, 0, 5);
		}

		if (settings.Sculpt)
		{
			ImGui.SliderFloat("Shoulder (m)", ref settings.Shoulder, 0, 10);
			ImGui.SliderFloat("Flatten strength", ref settings.Strength, 0, 1);
			ImGui.TextWrapped("Grade follows control point elevations.");
		}

		if (settings.Foliage)
		{
			var type = new AssetRef<FoliageType>
			{
				NodeId = settings.Type
			};

			if (drawers.DrawAssetRef("Foliage type", ref type))
			{
				settings.Type = type.NodeId;
			}

			ImGui.Combo("Side", ref settings.Side, new[] { "Both", "Left", "Right" }, 3);
			ImGui.SliderFloat("Spacing (m)", ref settings.Spacing, 0.5f, 40);
			ImGui.SliderFloat("Offset (m)", ref settings.Offset, 0, 25);
			ImGui.SliderFloat("Spacing variation", ref settings.Jitter, 0, 0.75f);
			ImGui.SliderFloat("Scale variation", ref settings.ScaleVariation, 0, 0.75f);
			ImGui.Checkbox("Random yaw", ref settings.Yaw);
		}

		ImGui.InputInt("Seed", ref settings.Seed);
		settings.Clamp();
	}

	private void HandlePointer(
		EditorScene scene,
		Entity entity,
		SceneViewportUiState viewport,
		ViewProjection projection,
		Matrix4x4 matrix,
		Vector2 mouse,
		int hoveredPoint,
		int insertionIndex)
	{
		if (ImGui.IsMouseDown(ImGuiMouseButton.Left) == false || viewport.PointerCaptured == false)
		{
			_draggedPoint = -1;
		}

		bool click = viewport.PointerAvailable && ImGui.IsMouseClicked(ImGuiMouseButton.Left);

		if (click && hoveredPoint >= 0)
		{
			if (ImGui.GetIO().KeyShift)
			{
				_points.RemoveAt(hoveredPoint);
			}
			else
			{
				_draggedPoint = hoveredPoint;
			}

			return;
		}

		bool dragging = _draggedPoint >= 0 && viewport.PointerCaptured;

		if ((click == false && dragging == false) ||
			SceneViewportRayUtility.TryBuildWorldRay(viewport, mouse, projection, out var ray) == false ||
			physics.TryRaycast(scene.World, ray.Origin, ray.Direction * 100000, out var hit) == false ||
			hit.Entity != entity ||
			Matrix4x4.Invert(matrix, out var inverse) == false)
		{
			return;
		}

		var point = Vector3.Transform(hit.Point, inverse);

		if (click)
		{
			_draggedPoint = ImGui.GetIO().KeyShift && insertionIndex >= 0 ? insertionIndex : _points.Count;
			_points.Insert(_draggedPoint, point);
			_message = "";
		}
		else if (_draggedPoint < _points.Count)
		{
			_points[_draggedPoint] = point;
		}
	}

	private void OpenDraft(EditorScene scene, Entity entity, Entity selected, bool edit, Matrix4x4 inverse)
	{
		_message = "";
		_editedPath = default;

		if (edit)
		{
			var modifier = scene.World.GetComponent<TerrainModifier>(selected);
			var row = scene.World.HasComponent<SplineFoliage>(selected)
					? scene.World.GetComponent<SplineFoliage>(selected)
					: default;
			_settings = TerrainPath.SettingsFor(modifier, row);
			_liveModifier = true;
			_editedPath = selected;
			scene.TerrainPathDraft = selected;
		}

		var matrix = scene.World.GetComponent<WorldTransform>(selected).LocalToWorld * inverse;
		_points.Clear();

		foreach (var p in scene.World.GetComponent<Spline>(selected).Points ?? [])
		{
			_points.Add(Vector3.Transform(p, matrix));
		}

		EditorGui.SelectEntity(entity, scene.World, requestFocus: false);
	}
}
