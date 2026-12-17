namespace WolfEngine.UI.Tests;

/// <summary>What the interaction test components record, shared with the test that drives them.</summary>
public sealed class InteractionModel
{
	public List<string> Calls { get; } = [];
	public string Name { get; set; } = string.Empty;
	public string Committed { get; set; } = string.Empty;
	public int ItemCount { get; set; } = 20;
	public bool Faded { get; set; }
	public bool PreventTab { get; set; }
	public bool DisableSecond { get; set; }
	public int Renders { get; set; }
}
