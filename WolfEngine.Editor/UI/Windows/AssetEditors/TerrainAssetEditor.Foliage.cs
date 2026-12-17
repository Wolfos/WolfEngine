using ImGuiNET;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.UI;

/// <summary>
/// The terrain asset editor's foliage type list: the types the terrain's placed foliage names by index, stored in the
/// <c>.terrain</c> header. See docs/foliage.md.
/// </summary>
internal sealed partial class TerrainAssetEditor
{
	private const string RemoveFoliageTypePopupId = "Remove foliage type";

	private PendingFoliageTypeRemoval? _pendingFoliageTypeRemoval;
	private AssetRef<FoliageType> _foliageTypeToAdd;
	private string? _foliageTypeError;
	private TerrainFoliageData? _countedFoliage;
	private int _countedFoliageRevision = -1;
	private int[] _foliageTypeInstanceCounts = [];

	private void DrawFoliageTypes(Guid assetId, TerrainAsset terrainAsset)
	{
		var foliage = terrainAsset.Foliage;
		var editable = _foliageAssets.CanEdit(assetId);
		var counts = GetFoliageTypeInstanceCounts(foliage);
		var assetLinkButton = CreateAssetLinkButton();

		ImGui.BeginDisabled(editable == false);

		if (foliage.Types.Count == 0)
		{
			ImGui.TextDisabled("No foliage types");
		}

		if (foliage.Types.Count > 0 &&
		    ImGui.BeginTable("FoliageTypes", 2, ImGuiTableFlags.SizingStretchProp))
		{
			ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthStretch);
			ImGui.TableSetupColumn("Remove", ImGuiTableColumnFlags.WidthFixed);

			for (var i = 0; i < foliage.Types.Count; i++)
			{
				ImGui.PushID(i);
				ImGui.TableNextRow();

				ImGui.TableNextColumn();
				var type = foliage.Types[i];
				var count = i < counts.Length ? counts[i] : 0;
				if (_propertyDrawers.DrawAssetRef($"Type {i + 1}: {count:N0} placed", ref type, assetLinkButton))
				{
					ReplaceFoliageType(assetId, foliage, i, type);
				}

				ImGui.TableNextColumn();
				if (ImGui.SmallButton("Remove"))
				{
					RequestFoliageTypeRemoval(assetId, foliage, i, count);
				}

				ImGui.PopID();
			}

			ImGui.EndTable();
		}

		if (_propertyDrawers.DrawAssetRef("Add type", ref _foliageTypeToAdd))
		{
			AddFoliageType(assetId, foliage, _foliageTypeToAdd);
			_foliageTypeToAdd = default;
		}

		ImGui.EndDisabled();

		if (_foliageTypeError is { } error)
		{
			ImGui.TextWrapped(error);
		}

		if (editable == false)
		{
			DrawHint("This terrain is read-only, so its foliage types can't be edited.");
		}

		DrawHint(
			"Placed foliage names its type by its place in this list. Replacing a type redraws its instances as the new " +
			"type; removing one deletes its instances. The foliage brush adds the types it paints.");
		DrawFoliageTypeRemovalConfirmation();
	}

	/// <summary>How many placed instances name each type, recounted only when the foliage changes.</summary>
	private int[] GetFoliageTypeInstanceCounts(TerrainFoliageData foliage)
	{
		if (ReferenceEquals(foliage, _countedFoliage) &&
		    foliage.Revision == _countedFoliageRevision &&
		    _foliageTypeInstanceCounts.Length == foliage.Types.Count)
		{
			return _foliageTypeInstanceCounts;
		}

		var counts = new int[foliage.Types.Count];
		foreach (var tile in foliage.Tiles)
		{
			foreach (var cell in tile.Cells)
			{
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var typeIndex = cell.GetInstance(i).TypeIndex;
					if ((uint)typeIndex < (uint)counts.Length)
					{
						counts[typeIndex]++;
					}
				}
			}
		}

		_countedFoliage = foliage;
		_countedFoliageRevision = foliage.Revision;
		_foliageTypeInstanceCounts = counts;

		return counts;
	}

	private void AddFoliageType(Guid assetId, TerrainFoliageData foliage, AssetRef<FoliageType> type)
	{
		if (type.IsValid == false) return;

		if (foliage.IndexOfType(type.NodeId) >= 0)
		{
			_foliageTypeError = "That foliage type is already in the list.";
			return;
		}

		var types = foliage.Types.ToList();
		types.Add(type);
		CommitFoliageTypes(assetId, foliage, types, "Add Terrain Foliage Type");
	}

	/// <summary>Points an entry at another type. Its instances keep their index, so they draw as the new type.</summary>
	private void ReplaceFoliageType(Guid assetId, TerrainFoliageData foliage, int typeIndex, AssetRef<FoliageType> type)
	{
		if (type.IsValid == false)
		{
			_foliageTypeError = "A foliage type can't be cleared; remove it instead.";
			return;
		}

		var existing = foliage.IndexOfType(type.NodeId);
		if (existing == typeIndex) return;

		if (existing >= 0)
		{
			_foliageTypeError = "That foliage type is already in the list.";
			return;
		}

		var types = foliage.Types.ToList();
		types[typeIndex] = type;
		CommitFoliageTypes(assetId, foliage, types, "Replace Terrain Foliage Type");
	}

	/// <summary>Changes the type list without touching any instance, as one undo step that saves the header.</summary>
	private void CommitFoliageTypes(Guid assetId, TerrainFoliageData foliage, List<AssetRef<FoliageType>> types, string description)
	{
		var emptyCells = new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>();
		var before = new FoliageSnapshot(emptyCells, foliage.Types.ToArray());
		var after = new FoliageSnapshot(emptyCells, types.ToArray());

		after.Apply(foliage);
		CommitFoliageEdit(assetId, description, before, after);
	}

	/// <summary>A type nothing uses goes at once; one with placed instances asks first, since they are deleted with it.</summary>
	private void RequestFoliageTypeRemoval(Guid assetId, TerrainFoliageData foliage, int typeIndex, int instanceCount)
	{
		var removal = new PendingFoliageTypeRemoval(assetId, foliage, typeIndex, instanceCount);
		if (instanceCount == 0)
		{
			RemoveFoliageType(removal);
			return;
		}

		_pendingFoliageTypeRemoval = removal;
		ImGui.OpenPopup(RemoveFoliageTypePopupId);
	}

	private void DrawFoliageTypeRemovalConfirmation()
	{
		if (ImGui.BeginPopupModal(RemoveFoliageTypePopupId, ImGuiWindowFlags.AlwaysAutoResize) == false)
		{
			return;
		}

		if (_pendingFoliageTypeRemoval is { } removal)
		{
			ImGui.TextUnformatted($"Remove foliage type {removal.TypeIndex + 1} and its {removal.InstanceCount:N0} placed instances?");
			ImGui.TextDisabled("Types after it move up one place. Undo brings the instances back.");
			if (ImGui.Button("Remove"))
			{
				RemoveFoliageType(removal);
				_pendingFoliageTypeRemoval = null;
				ImGui.CloseCurrentPopup();
			}

			ImGui.SameLine();
		}

		if (ImGui.Button("Cancel"))
		{
			_pendingFoliageTypeRemoval = null;
			ImGui.CloseCurrentPopup();
		}

		ImGui.EndPopup();
	}

	/// <summary>
	/// Removes a type and its instances. Every cell that holds an instance of it or of a later type changes, since later
	/// types are renumbered, so those cells are the undo step's snapshot.
	/// </summary>
	private void RemoveFoliageType(PendingFoliageTypeRemoval removal)
	{
		var foliage = removal.Foliage;
		if ((uint)removal.TypeIndex >= (uint)foliage.Types.Count) return;

		var beforeCells = new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>();
		foreach (var tile in foliage.Tiles)
		{
			foreach (var cell in tile.Cells)
			{
				if (HasTypeAtOrAfter(cell, removal.TypeIndex))
				{
					beforeCells.Add(new TerrainFoliageCellKey(tile.Coordinate, cell.X, cell.Z), cell);
				}
			}
		}

		var beforeTypes = foliage.Types.ToArray();
		foliage.RemoveType(removal.TypeIndex);

		var afterCells = new Dictionary<TerrainFoliageCellKey, TerrainFoliageCell?>();
		foreach (var key in beforeCells.Keys)
		{
			afterCells.Add(key, foliage.GetCell(key));
		}

		var before = new FoliageSnapshot(beforeCells, beforeTypes);
		var after = new FoliageSnapshot(afterCells, foliage.Types.ToArray());
		CommitFoliageEdit(removal.AssetId, "Remove Terrain Foliage Type", before, after);
	}

	private static bool HasTypeAtOrAfter(TerrainFoliageCell cell, int typeIndex)
	{
		for (var i = 0; i < cell.InstanceCount; i++)
		{
			if (cell.GetInstance(i).TypeIndex >= typeIndex)
			{
				return true;
			}
		}

		return false;
	}

	private void CommitFoliageEdit(Guid assetId, string description, FoliageSnapshot before, FoliageSnapshot after)
	{
		var entry = new FoliageEditUndoRedoEntry(_foliageAssets, description, assetId, before, after);
		_foliageAssets.MarkDirty(assetId, entry.Tiles, header: true);
		_undoRedoService.BeginCapture(description);
		_undoRedoService.CommitCapture(entry);
		_interactionState.MarkSceneDirty();
		_foliageTypeError = null;
	}

	private sealed record PendingFoliageTypeRemoval(Guid AssetId, TerrainFoliageData Foliage, int TypeIndex, int InstanceCount);
}
