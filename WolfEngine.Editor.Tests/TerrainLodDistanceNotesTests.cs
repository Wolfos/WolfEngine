using System.Globalization;
using WolfEngine.Editor.UI;

namespace WolfEngine.Editor.Tests;

public class TerrainLodDistanceNotesTests
{
	[Test]
	public void Correct_ShowsTheDistancesUsedAndSaysWhatChanged()
	{
		var component = CreateComponent(4, [0.0f, 10.0f, 4.5f]);

		var notes = TerrainLodDistanceNotes.Correct(ref component);

		Assert.That(component.LodDistancesMeters, Is.EqualTo(new[] { 1.0f, 10.0f, 11.0f }));
		Assert.That(component.LodDistancesMeters, Is.EqualTo(component.GetResolvedLodDistancesMeters()));
		Assert.That(
			notes,
			Is.EqualTo(new[]
			{
				"[0] changed from 0 to 1: the minimum is 1.",
				"[2] changed from 4.5 to 11: it must be more than [1]."
			}));
		Assert.That(TerrainLodDistanceNotes.Correct(ref component), Is.Empty, "A corrected terrain needs no more correcting.");
	}

	[Test]
	public void Correct_LeavesTheSharedArrayAlone()
	{
		var entered = new[] { 0.0f, 10.0f };
		var component = CreateComponent(3, entered);

		TerrainLodDistanceNotes.Correct(ref component);

		Assert.That(entered, Is.EqualTo(new[] { 0.0f, 10.0f }));
	}

	[Test]
	public void Correct_KeepsValidDistances()
	{
		var entered = new[] { 1.0f, 1.5f };
		var component = CreateComponent(3, entered);

		Assert.That(TerrainLodDistanceNotes.Correct(ref component), Is.Empty);
		Assert.That(component.LodDistancesMeters, Is.SameAs(entered));
	}

	[Test]
	public void Correct_AcceptsATerrainWithoutDistances()
	{
		var component = CreateComponent(3, null);

		Assert.That(TerrainLodDistanceNotes.Correct(ref component), Is.Empty);
		Assert.That(component.LodDistancesMeters, Is.Null);
	}

	[Test]
	public void Correct_WritesNumbersAsTheFieldsDo()
	{
		var culture = CultureInfo.CurrentCulture;
		CultureInfo.CurrentCulture = new CultureInfo("nl-NL");
		try
		{
			var component = CreateComponent(2, [0.5f]);

			Assert.That(
				TerrainLodDistanceNotes.Correct(ref component),
				Is.EqualTo(new[] { "[0] changed from 0.5 to 1: the minimum is 1." }));
		}
		finally
		{
			CultureInfo.CurrentCulture = culture;
		}
	}

	[TestCase(3, 2, null)]
	[TestCase(4, 2, null)]
	[TestCase(2, 2, "[1] is not used: LodCount is 2.")]
	[TestCase(1, 2, "[0] to [1] are not used: LodCount is 1.")]
	public void DescribeUnused_NamesDistancesPastTheLastLevel(int lodCount, int distanceCount, string? expected)
	{
		var component = CreateComponent(lodCount, new float[distanceCount]);

		Assert.That(TerrainLodDistanceNotes.DescribeUnused(component), Is.EqualTo(expected));
	}

	private static TerrainComponent CreateComponent(int lodCount, float[]? distances)
	{
		return new TerrainComponent
		{
			LodCount = lodCount,
			LodDistancesMeters = distances!
		};
	}
}
