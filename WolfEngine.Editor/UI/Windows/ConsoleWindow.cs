using System.Numerics;
using System.Text;
using ImGuiNET;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Types console commands and shows what they returned. Docks next to the Log by default. Up and down walk the typed
/// commands; Tab completes a command name.
/// </summary>
internal sealed class ConsoleWindow : EditorWindow
{
	private const uint MaxInputLength = 1024;

	private static readonly Vector4 CommandColor = new(0.55f, 0.75f, 1.0f, 1.0f);
	private static readonly Vector4 ErrorColor = new(1.0f, 0.45f, 0.4f, 1.0f);

	private readonly EditorConsole _console;
	private readonly ImGuiInputTextCallback _inputCallback;
	private string _input = string.Empty;
	private long _drawnRevision = -1;
	private bool _scrollToBottom;
	private bool _focusInput;

	// -1 while editing a new line; otherwise the history entry shown.
	private int _historyIndex = -1;

	public ConsoleWindow(EditorConsole console)
	{
		_console = console ?? throw new ArgumentNullException(nameof(console));
		unsafe
		{
			_inputCallback = OnInputCallback;
		}
	}

	public override string Name => "Console";

	public override void OnOpened()
	{
		_focusInput = true;
	}

	public override void Draw(EditorScene scene)
	{
		ImGui.SetNextWindowSize(new Vector2(720.0f, 320.0f), ImGuiCond.FirstUseEver);
		Begin();

		var footerHeight = ImGui.GetStyle().ItemSpacing.Y + ImGui.GetFrameHeightWithSpacing();
		DrawTranscript(footerHeight);
		ImGui.Separator();
		DrawInput();

		ImGui.End();
	}

	private void DrawTranscript(float footerHeight)
	{
		if (ImGui.BeginChild("ConsoleTranscript", new Vector2(0.0f, -footerHeight), ImGuiChildFlags.None, ImGuiWindowFlags.HorizontalScrollbar) == false)
		{
			ImGui.EndChild();

			return;
		}

		DrawTranscriptContextMenu();

		var wasAtBottom = LogWindowModel.IsAtBottom(ImGui.GetScrollY(), ImGui.GetScrollMaxY());
		var transcript = _console.Transcript;
		if (transcript.Count == 0)
		{
			ImGui.TextDisabled("Type a command below. 'help' lists them.");
		}

		ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4.0f, 1.0f));
		foreach (var entry in transcript)
		{
			DrawEntry(entry);
		}

		ImGui.PopStyleVar();

		var changed = _drawnRevision != _console.Revision;
		_drawnRevision = _console.Revision;
		if (_scrollToBottom ||
		    (changed && wasAtBottom))
		{
			ImGui.SetScrollHereY(1.0f);
		}

		_scrollToBottom = false;
		ImGui.EndChild();
	}

	private static void DrawEntry(in ConsoleTranscriptEntry entry)
	{
		switch (entry.Kind)
		{
			case ConsoleTranscriptKind.Command:
				ImGui.PushStyleColor(ImGuiCol.Text, CommandColor);
				ImGui.TextUnformatted($"> {entry.Text}");
				ImGui.PopStyleColor();
				break;

			case ConsoleTranscriptKind.Error:
				ImGui.PushStyleColor(ImGuiCol.Text, ErrorColor);
				ImGui.TextUnformatted(entry.Text);
				ImGui.PopStyleColor();
				break;

			default:
				ImGui.TextUnformatted(entry.Text);
				break;
		}
	}

	private void DrawTranscriptContextMenu()
	{
		if (ImGui.BeginPopupContextWindow("ConsoleTranscriptMenu") == false)
		{
			return;
		}

		if (ImGui.MenuItem("Copy all"))
		{
			ImGui.SetClipboardText(FormatTranscript());
		}

		if (ImGui.MenuItem("Clear"))
		{
			_console.Clear();
		}

		ImGui.EndPopup();
	}

	private string FormatTranscript()
	{
		var text = new StringBuilder();
		foreach (var entry in _console.Transcript)
		{
			if (entry.Kind == ConsoleTranscriptKind.Command)
			{
				text.Append("> ");
			}

			text.AppendLine(entry.Text);
		}

		return text.ToString();
	}

	private void DrawInput()
	{
		var flags = ImGuiInputTextFlags.EnterReturnsTrue |
		            ImGuiInputTextFlags.CallbackHistory |
		            ImGuiInputTextFlags.CallbackCompletion;
		if (_focusInput)
		{
			ImGui.SetKeyboardFocusHere();
			_focusInput = false;
		}

		ImGui.SetNextItemWidth(-1.0f);
		if (ImGui.InputTextWithHint("##ConsoleInput", "Type a command, or 'help'", ref _input, MaxInputLength, flags, _inputCallback))
		{
			var line = _input;
			_input = string.Empty;
			_historyIndex = -1;
			if (string.IsNullOrWhiteSpace(line) == false)
			{
				_console.Execute(line);
				_scrollToBottom = true;
			}

			// Enter takes focus away from the field; keep typing in it.
			ImGui.SetKeyboardFocusHere(-1);
		}
	}

	private unsafe int OnInputCallback(ImGuiInputTextCallbackData* rawData)
	{
		var data = new ImGuiInputTextCallbackDataPtr(rawData);
		switch (data.EventFlag)
		{
			case ImGuiInputTextFlags.CallbackHistory:
				OnHistory(data);
				break;

			case ImGuiInputTextFlags.CallbackCompletion:
				OnCompletion(data);
				break;
		}

		return 0;
	}

	private void OnHistory(ImGuiInputTextCallbackDataPtr data)
	{
		var history = _console.History;
		if (history.Count == 0)
		{
			return;
		}

		var index = ConsoleWindowModel.StepHistory(_historyIndex, history.Count, data.EventKey == ImGuiKey.UpArrow);
		if (index == _historyIndex)
		{
			return;
		}

		_historyIndex = index;
		ReplaceText(data, index < 0 ? string.Empty : history[index]);
	}

	private void OnCompletion(ImGuiInputTextCallbackDataPtr data)
	{
		var text = GetText(data);

		// Only the first word is completed, and only with the cursor after it, so nothing typed later is lost.
		if (data.CursorPos != data.BufTextLen)
		{
			return;
		}

		var completion = ConsoleWindowModel.Complete(text, _console.Registry.CompleteName);
		if (completion.Candidates.Count > 1)
		{
			_console.AppendOutput(string.Join("  ", completion.Candidates));
			_scrollToBottom = true;
		}

		if (completion.Text is { } replacement)
		{
			ReplaceText(data, replacement);
		}
	}

	private static unsafe string GetText(ImGuiInputTextCallbackDataPtr data)
	{
		return Encoding.UTF8.GetString((byte*)data.Buf, data.BufTextLen);
	}

	private static void ReplaceText(ImGuiInputTextCallbackDataPtr data, string text)
	{
		data.DeleteChars(0, data.BufTextLen);
		data.InsertChars(0, text);
	}
}

/// <summary>The Console window's input logic, apart from Dear ImGui so it can be tested.</summary>
internal static class ConsoleWindowModel
{
	/// <summary>
	/// The history entry up or down from <paramref name="current"/>, where -1 is the new line being typed. Up from the new
	/// line shows the newest entry, and down from the newest returns to the new line.
	/// </summary>
	public static int StepHistory(int current, int count, bool up)
	{
		if (count == 0)
		{
			return -1;
		}

		if (up)
		{
			if (current < 0)
			{
				return count - 1;
			}

			return Math.Max(0, current - 1);
		}

		if (current < 0)
		{
			return -1;
		}

		return current + 1 >= count ? -1 : current + 1;
	}

	/// <summary>
	/// Completes the command name being typed. Only the first word is completed. One match is completed with a space
	/// after it; several are completed as far as they agree.
	/// </summary>
	public static ConsoleCompletion Complete(string textBeforeCursor, Func<string, IReadOnlyList<string>> completeName)
	{
		var word = textBeforeCursor.TrimStart();
		if (word.Length == 0 ||
		    word.Any(char.IsWhiteSpace))
		{
			return new ConsoleCompletion(null, word, Array.Empty<string>());
		}

		var candidates = completeName(word);
		if (candidates.Count == 0)
		{
			return new ConsoleCompletion(null, word, candidates);
		}

		if (candidates.Count == 1)
		{
			return new ConsoleCompletion(candidates[0] + " ", word, candidates);
		}

		var common = candidates[0];
		foreach (var candidate in candidates)
		{
			var length = 0;
			while (length < common.Length &&
			       length < candidate.Length &&
			       char.ToLowerInvariant(common[length]) == char.ToLowerInvariant(candidate[length]))
			{
				length++;
			}

			common = common[..length];
		}

		var text = common.Length > word.Length ? common : null;

		return new ConsoleCompletion(text, word, candidates);
	}
}

/// <summary>What Tab does to the input: the new text, or null to leave it, and the command names that matched.</summary>
internal readonly record struct ConsoleCompletion(string? Text, string Prefix, IReadOnlyList<string> Candidates);
