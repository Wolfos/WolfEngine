using System.Reflection;
using ImGuiNET;
using WolfEngine.Editor.Projects;
using WolfEngine.Logging;
using WolfEngine.Physics;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Inspector fields for physics layers: a <see cref="uint"/> marked <see cref="PhysicsLayerAttribute"/> picks one
/// layer by name, and one marked <see cref="PhysicsLayerMaskAttribute"/> ticks layers by name. Names come from the
/// <see cref="PhysicsLayer"/> fields the gameplay assembly declares, read again whenever it reloads.
/// </summary>
internal sealed class PhysicsLayerPropertyDrawer
{
	private readonly IGameplayAssemblyHost? _gameplay;
	private readonly ILogService? _log;
	private PhysicsLayerCatalog _catalog = PhysicsLayerCatalog.EngineOnly;
	private long _catalogGeneration = -1;

	public PhysicsLayerPropertyDrawer(IGameplayAssemblyHost? gameplay, ILogService? log = null)
	{
		_gameplay = gameplay;
		_log = log;
	}

	/// <summary>Draws the field when it is a marked layer or mask. Returns false for any other field.</summary>
	public bool TryDraw(PropertyDrawerContext context, out PropertyDrawerResult result)
	{
		result = default;
		if (context.ValueType != typeof(uint) ||
		    context.Member is not { } member)
		{
			return false;
		}

		var value = context.Value is uint typed ? typed : 0u;
		if (member.IsDefined(typeof(PhysicsLayerAttribute)))
		{
			result = DrawLayer(context.Label, value);
			return true;
		}

		if (member.IsDefined(typeof(PhysicsLayerMaskAttribute)))
		{
			result = DrawMask(context.Label, value);
			return true;
		}

		return false;
	}

	private PropertyDrawerResult DrawLayer(string label, uint value)
	{
		var catalog = GetCatalog();
		var changed = false;
		var next = value;
		EditorUIUtility.Combo(label, Describe(catalog, value), () =>
		{
			for (var i = 0; i < PhysicsLayer.Count; i++)
			{
				var isSelected = value == i;
				if (catalog.GetName(i) is null &&
				    isSelected == false)
				{
					continue;
				}

				if (ImGui.Selectable(Describe(catalog, (uint)i), isSelected))
				{
					next = (uint)i;
					changed = next != value;
				}

				if (isSelected)
				{
					ImGui.SetItemDefaultFocus();
				}
			}
		});

		return new PropertyDrawerResult(true, changed, next);
	}

	private PropertyDrawerResult DrawMask(string label, uint value)
	{
		var catalog = GetCatalog();
		var next = value;
		EditorUIUtility.Combo(label, catalog.Describe(value), () =>
		{
			if (ImGui.Selectable("Everything", value == uint.MaxValue))
			{
				next = uint.MaxValue;
			}

			if (ImGui.Selectable("Nothing", value == 0))
			{
				next = 0;
			}

			ImGui.Separator();

			// Ticking a box keeps the list open, so several layers can be changed at once.
			for (var i = 0; i < PhysicsLayer.Count; i++)
			{
				var bit = 1u << i;
				var isSet = (value & bit) != 0;
				if (catalog.GetName(i) is null &&
				    isSet == false)
				{
					continue;
				}

				var ticked = isSet;
				if (ImGui.Checkbox($"{Describe(catalog, (uint)i)}##layer{i}", ref ticked))
				{
					next = ticked ? next | bit : next & ~bit;
				}
			}
		});

		return new PropertyDrawerResult(true, next != value, next);
	}

	private static string Describe(PhysicsLayerCatalog catalog, uint index)
	{
		return $"{index}: {catalog.GetDisplayName((int)index)}";
	}

	private PhysicsLayerCatalog GetCatalog()
	{
		var generation = _gameplay?.CurrentGeneration ?? 0;
		if (generation == _catalogGeneration)
		{
			return _catalog;
		}

		_catalogGeneration = generation;
		_catalog = _gameplay?.CurrentAssembly is { } assembly
			? PhysicsLayerCatalog.Discover([assembly])
			: PhysicsLayerCatalog.EngineOnly;
		foreach (var conflict in _catalog.Conflicts)
		{
			_log?.Warning(conflict);
		}

		return _catalog;
	}
}
