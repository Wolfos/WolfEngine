using WolfEngine.Editor.UI;

namespace WolfEngine.Editor.Tests;

[TestFixture]
internal sealed class TerrainToolSettingsSetTests
{
	[Test]
	public void Get_KeepsEachToolsSettingsSeparate()
	{
		var settings = new TerrainToolSettingsSet();
		var defaultRadius = settings.Get(TerrainTool.Smooth).RadiusMeters;

		settings.Get(TerrainTool.RaiseLower).RadiusMeters = 100.0f;

		Assert.That(settings.Get(TerrainTool.RaiseLower).RadiusMeters, Is.EqualTo(100.0f));
		Assert.That(settings.Get(TerrainTool.Smooth).RadiusMeters, Is.EqualTo(defaultRadius));
	}
}
