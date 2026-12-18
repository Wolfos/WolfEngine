using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class PortableFileNameTests
{
	[TestCase("Arm_Bear|Idle_1", "Arm_Bear_Idle_1")]
	[TestCase("a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j")]
	[TestCase("Tab\there", "Tab_here")]
	[TestCase("  Padded  ", "Padded")]
	[TestCase("Ends with dots...", "Ends with dots")]
	[TestCase("Ends with dot and space. ", "Ends with dot and space")]
	[TestCase("CON", "_CON")]
	[TestCase("nul.txt", "_nul.txt")]
	[TestCase("Com1", "_Com1")]
	[TestCase("CONSOLE", "CONSOLE")]
	[TestCase("Walk mixamo.com", "Walk mixamo.com")]
	public void Sanitize_ReturnsANameEveryPlatformAccepts(string name, string expected)
	{
		Assert.That(PortableFileName.Sanitize(name, "Fallback"), Is.EqualTo(expected));
	}

	[TestCase(null)]
	[TestCase("")]
	[TestCase("   ")]
	[TestCase("...")]
	public void Sanitize_ReturnsTheFallbackWhenNothingIsLeft(string? name)
	{
		Assert.That(PortableFileName.Sanitize(name, "Fallback"), Is.EqualTo("Fallback"));
	}

	[TestCase("Bistro", true)]
	[TestCase("My Project 2", true)]
	[TestCase("Bear|Idle", false)]
	[TestCase("What?", false)]
	[TestCase("Trailing.", false)]
	[TestCase(" Leading", false)]
	[TestCase("AUX", false)]
	[TestCase("", false)]
	[TestCase(null, false)]
	public void IsValid_AcceptsOnlyNamesSanitizeLeavesAlone(string? name, bool expected)
	{
		Assert.That(PortableFileName.IsValid(name), Is.EqualTo(expected));
	}
}
