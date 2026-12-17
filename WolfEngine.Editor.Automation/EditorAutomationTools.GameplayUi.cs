using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "type_gameplay_text"), Description("Type committed text into the running Play-mode game, as the platform's text input does. It reaches the gameplay UI text field that has keyboard focus; use set_input_button for keys such as KeyTab, KeyEnter, KeyBackspace or KeyEscape.")]
	public async Task<string> TypeGameplayText(
		[Description("The text to type.")] string text,
		CancellationToken cancellationToken = default)
	{
		await _controller.TypeGameplayTextAsync(text, cancellationToken).ConfigureAwait(false);
		return "typed";
	}
}
