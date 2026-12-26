using System.Numerics;
using ImGuiNET;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Draws the unit of a numeric input dimmed after its value. It is only painted over the input, so it never becomes
/// part of the text being edited.
/// </summary>
internal static class EditorUnitSuffix
{
	/// <summary>
	/// Draws <paramref name="unit"/> over the input that was just submitted, after <paramref name="valueText"/>. Call it
	/// while the input's frame padding is still pushed. Nothing is drawn while the input is being edited, or when the
	/// whole unit does not fit: a clipped "m/s" would read as another unit.
	/// </summary>
	/// <param name="unit">The unit, or null for a value without one.</param>
	/// <param name="valueText">The text the input shows.</param>
	/// <param name="trailingWidth">
	/// The width at the end of the item taken by other controls, such as step buttons. Negative when there is room past
	/// the item that the unit may use.
	/// </param>
	public static void Draw(string? unit, string valueText, float trailingWidth = 0.0f)
	{
		if (unit is null) return;
		if (ImGui.IsItemActive()) return;

		var padding = ImGui.GetStyle().FramePadding;
		var position = ImGui.GetItemRectMin() + padding;
		position.X += ImGui.CalcTextSize(valueText).X + ImGui.CalcTextSize(" ").X;

		var right = ImGui.GetItemRectMax().X - trailingWidth;
		if (position.X + ImGui.CalcTextSize(unit).X > right) return;

		ImGui.GetWindowDrawList().AddText(position, ImGui.GetColorU32(ImGuiCol.TextDisabled), unit);
	}
}
