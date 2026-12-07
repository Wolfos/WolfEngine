using System.Globalization;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Puts the level-of-detail distances a terrain actually uses in its component, so the inspector shows those rather
/// than values the engine overrides, and says what it changed.
/// </summary>
internal static class TerrainLodDistanceNotes
{
	/// <summary>
	/// Replaces each distance the terrain would not use as entered with the one it uses instead, and describes each
	/// replacement. The component's array is replaced rather than changed, as other copies of the component share it.
	/// </summary>
	public static IReadOnlyList<string> Correct(ref TerrainComponent component)
	{
		if (component.LodDistancesMeters is not { } entered)
		{
			return [];
		}

		var used = component.GetResolvedLodDistancesMeters();
		var notes = new List<string>();
		float[]? corrected = null;
		for (var i = 0; i < Math.Min(entered.Length, used.Length); i++)
		{
			if (entered[i].Equals(used[i]))
			{
				continue;
			}

			corrected ??= (float[])entered.Clone();
			corrected[i] = used[i];
			var reason = i == 0
				? $"the minimum is {Format(TerrainComponent.MinimumLodDistanceMeters)}"
				: $"it must be more than [{i - 1}]";
			notes.Add($"[{i}] changed from {Format(entered[i])} to {Format(used[i])}: {reason}.");
		}

		if (corrected is not null)
		{
			component.LodDistancesMeters = corrected;
		}

		return notes;
	}

	/// <summary>Says which distances are past the terrain's last level of detail, or null when all are used.</summary>
	public static string? DescribeUnused(in TerrainComponent component)
	{
		var enteredCount = component.LodDistancesMeters?.Length ?? 0;
		var lodCount = component.GetResolvedLodCount();
		var usedCount = lodCount - 1;
		if (enteredCount <= usedCount)
		{
			return null;
		}

		var unused = enteredCount - usedCount == 1
			? $"[{usedCount}] is"
			: $"[{usedCount}] to [{enteredCount - 1}] are";

		return $"{unused} not used: LodCount is {lodCount}.";
	}

	// As the fields show numbers, whatever the system's language.
	private static string Format(float value)
	{
		return value.ToString("0.###", CultureInfo.InvariantCulture);
	}
}
