using System.Globalization;
using ImGuiNET;
using WolfEngine.Profiling;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.UI;

internal class ProfilerWindow: EditorWindow
{
	private readonly GpuProfiler _gpuProfiler;
	private readonly IGraphicsSettings _graphicsSettings;

	public ProfilerWindow(GpuProfiler gpuProfiler, IGraphicsSettings graphicsSettings)
	{
		_gpuProfiler = gpuProfiler;
		_graphicsSettings = graphicsSettings;
	}

	public override string Name => "Profiler";

	public override void Draw(EditorScene scene)
	{
		Begin();
		var enabled = FrameProfiler.Instance.Enabled;
		if (ImGui.Checkbox("Enable profiler", ref enabled))
		{
			FrameProfiler.Instance.Enabled = enabled;
			_gpuProfiler.RecordingEnabled = enabled;
		}
		if (ImGui.BeginTabBar("profiler-tabs"))
		{
			if (ImGui.BeginTabItem("CPU"))
			{
				DrawFrameTabs(gpu: false);
				ImGui.EndTabItem();
			}
			if (ImGui.BeginTabItem("GPU"))
			{
				DrawFrameTabs(gpu: true);
				ImGui.EndTabItem();
			}
			ImGui.EndTabBar();
		}
		ImGui.End();
	}

	private void DrawFrameTabs(bool gpu)
	{
		if (!ImGui.BeginTabBar("profiler-frame-tabs")) return;
		if (ImGui.BeginTabItem("Current"))
		{
			if (gpu) DrawGpuProfiler(spike: false);
			else DrawCpuProfiler(spike: false);
			ImGui.EndTabItem();
		}
		if (ImGui.BeginTabItem("Spike"))
		{
			ImGui.TextUnformatted(gpu
				? "Slowest completed GPU frame in the last five seconds."
				: "Slowest completed frame per thread in the last five seconds.");
			if (gpu) DrawGpuProfiler(spike: true);
			else DrawCpuProfiler(spike: true);
			ImGui.EndTabItem();
		}
		ImGui.EndTabBar();
	}

	private void DrawCpuProfiler(bool spike)
	{
		var settings = _graphicsSettings.Current;
		var vsyncEnabled = settings.VSync;
		if (ImGui.Checkbox("VSync", ref vsyncEnabled))
		{
			_graphicsSettings.Apply(settings with { VSync = vsyncEnabled });
		}

		ImGui.Separator();
		var frames = spike ? FrameProfiler.Instance.GetSpikeFrames() : FrameProfiler.Instance.GetLastFrames();
		if (frames.Count == 0)
		{
			ImGui.TextUnformatted("No profiler data available.");
			return;
		}

		for (int i = 0; i < frames.Count; i++)
		{
			var frame = frames[i];
			var header = $"{frame.ThreadName} ({frame.ThreadId})";
			ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0);
			var pushedBoldHeader = ImGuiUiSystem.PushBoldFont();
			var headerOpen = ImGui.CollapsingHeader(header, ImGuiTreeNodeFlags.DefaultOpen);
			ImGuiUiSystem.PopFontIfPushed(pushedBoldHeader);
			ImGui.PopStyleVar();
			if (headerOpen)
			{
				double frameMs = frame.Root.DurationMs;
				ImGui.Text($"Frame: {frameMs:0.00} ms");
				ImGui.SameLine();
				ImGui.Text($"GC Alloc: {ProfilerWindowModelBuilder.FormatAllocatedBytes(frame.Root.AllocatedBytes)}");
				ImGui.Separator();
				DrawNodes(ProfilerWindowModelBuilder.AggregateChildren(frame.Root), frameMs, $"profiler-{frame.ThreadId}");
			}
		}
	}

	private void DrawGpuProfiler(bool spike)
	{
		var unsupportedReason = _gpuProfiler.UnsupportedReason;
		var enabled = _gpuProfiler.Enabled;
		if (unsupportedReason is not null)
		{
			ImGui.BeginDisabled();
		}
		if (ImGui.Checkbox("Enable GPU profiling", ref enabled))
		{
			_gpuProfiler.Enabled = enabled;
		}
		if (unsupportedReason is not null)
		{
			ImGui.EndDisabled();
		}

		ImGui.TextWrapped("GPU profiling inserts timestamp samples into shader stages and pipeline scopes and has significant overhead.");
		ImGui.Separator();

		if (unsupportedReason is not null)
		{
			ImGui.TextWrapped(unsupportedReason);
			return;
		}

		var frame = spike ? _gpuProfiler.SpikeFrame : _gpuProfiler.LatestFrame;
		if (frame is null)
		{
			ImGui.TextUnformatted(enabled && _gpuProfiler.RecordingEnabled
				? "Waiting for a completed GPU profile frame..."
				: "GPU profiling is disabled or paused.");
			return;
		}

		ImGui.Text($"Frame {frame.FrameIndex}");
		if (frame.ElapsedMs is double elapsed && frame.UnaccountedMs is double gaps)
		{
			ImGui.SameLine();
			ImGui.Text($"GPU elapsed  {elapsed:0.00} ms");
			ImGui.TextWrapped($"Measured passes  {frame.DurationMs:0.00} ms    Unaccounted  {gaps:0.00} ms");
			if (ImGui.IsItemHovered())
			{
				ImGui.SetTooltip(
					"Unaccounted time includes stalls and unmeasured work between GPU timestamps.\n" +
					"Overlapping passes can increase the measured sum beyond elapsed time.");
			}
		}
		else
		{
			ImGui.Text($"Measured passes  {frame.DurationMs:0.00} ms");
		}

		if (!enabled || !_gpuProfiler.RecordingEnabled)
		{
			ImGui.TextUnformatted("Showing the last captured frame.");
		}
		ImGui.Separator();

		if (ImGui.BeginTable(
			    "gpu-profiler",
			    2,
			    ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg |
			    ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp))
		{
			ImGui.TableSetupColumn("Pass / Shader", ImGuiTableColumnFlags.WidthStretch, 2.4f);
			ImGui.TableSetupColumn("GPU Time", ImGuiTableColumnFlags.WidthStretch, 1.2f);
			ImGui.TableHeadersRow();
			for (var i = 0; i < frame.Passes.Count; i++)
			{
				DrawGpuPass(frame.Passes[i], frame.ElapsedMs ?? frame.DurationMs, i);
			}
			ImGui.EndTable();
		}
	}

	private static void DrawGpuPass(GpuProfilePass pass, double frameMs, int index)
	{
		ImGui.PushID(index);
		ImGui.TableNextRow();
		ImGui.TableSetColumnIndex(0);
		var open = ImGui.TreeNodeEx(
			pass.Name,
			ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.SpanFullWidth);
		ImGui.TableSetColumnIndex(1);
		ImGui.TextUnformatted(ProfilerWindowModelBuilder.FormatGpuTime(pass.DurationMs, frameMs));
		if (open)
		{
			for (var i = 0; i < pass.Scopes.Count; i++)
			{
				var scope = pass.Scopes[i];
				ImGui.PushID(i);
				ImGui.TableNextRow();
				ImGui.TableSetColumnIndex(0);
				ImGui.TreeNodeEx(
					scope.Name,
					ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen |
					ImGuiTreeNodeFlags.SpanFullWidth);
				ImGui.TableSetColumnIndex(1);
				ImGui.TextUnformatted(ProfilerWindowModelBuilder.FormatGpuTime(scope.DurationMs, frameMs));
				ImGui.PopID();
			}
			ImGui.TreePop();
		}
		ImGui.PopID();
	}

	private static void DrawNodes(IReadOnlyList<ProfilerDisplayNode> nodes, double frameMs, string tableId)
	{
		if (ImGui.BeginTable(tableId, 3, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp))
		{
			ImGui.TableSetupColumn("Sample", ImGuiTableColumnFlags.WidthStretch, 2.4f);
			ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthStretch, 1.2f);
			ImGui.TableSetupColumn("GC Alloc", ImGuiTableColumnFlags.WidthStretch, 1.0f);
			ImGui.TableHeadersRow();
			DrawRows(nodes, frameMs);
			ImGui.EndTable();
		}
	}

	private static void DrawRows(IReadOnlyList<ProfilerDisplayNode> nodes, double frameMs)
	{
		for (int i = 0; i < nodes.Count; i++)
		{
			var child = nodes[i];
			double ms = child.DurationMs;
			double pct = frameMs > 0.0 ? (ms / frameMs) * 100.0 : 0.0;
			var timeDetails = $"{ms:0.00} ms ({pct:0.0}%)";
			var allocDetails = ProfilerWindowModelBuilder.FormatAllocatedBytes(child.AllocatedBytes);

			ImGui.PushID(i);
			ImGui.TableNextRow();

			ImGui.TableSetColumnIndex(0);
			if (child.Children.Count > 0)
			{
				bool open = ImGui.TreeNodeEx(child.Name, ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.SpanFullWidth);

				ImGui.TableSetColumnIndex(1);
				ImGui.TextUnformatted(timeDetails);

				ImGui.TableSetColumnIndex(2);
				ImGui.TextUnformatted(allocDetails);

				if (open)
				{
					DrawRows(child.Children, frameMs);
					ImGui.TreePop();
				}
			}
			else
			{
				ImGui.TreeNodeEx(child.Name, ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanFullWidth);

				ImGui.TableSetColumnIndex(1);
				ImGui.TextUnformatted(timeDetails);

				ImGui.TableSetColumnIndex(2);
				ImGui.TextUnformatted(allocDetails);
			}
			ImGui.PopID();
		}
	}
}

internal static class ProfilerWindowModelBuilder
{
	public static List<ProfilerDisplayNode> AggregateChildren(FrameProfiler.ProfileNode node)
	{
		var aggregated = new List<ProfilerDisplayNode>();
		var indicesByName = new Dictionary<string, int>();

		for (int i = 0; i < node.Children.Count; i++)
		{
			var child = node.Children[i];
			var children = AggregateChildren(child);
			if (indicesByName.TryGetValue(child.Name, out var index))
			{
				aggregated[index].AddMetrics(child.DurationMs, child.AllocatedBytes);
				aggregated[index].MergeChildren(children);
				continue;
			}

			indicesByName[child.Name] = aggregated.Count;
			aggregated.Add(new ProfilerDisplayNode(child.Name, child.DurationMs, child.AllocatedBytes, children));
		}

		return aggregated;
	}

	public static string FormatAllocatedBytes(long bytes)
	{
		const double kiloByte = 1024.0;
		const double megaByte = kiloByte * 1024.0;

		if (bytes >= megaByte)
		{
			return string.Create(CultureInfo.InvariantCulture, $"{bytes / megaByte:0.00} MB");
		}

		if (bytes >= kiloByte)
		{
			return string.Create(CultureInfo.InvariantCulture, $"{bytes / kiloByte:0.00} KB");
		}

		return $"{bytes} B";
	}

	public static string FormatGpuTime(double durationMs, double frameMs)
	{
		var percentage = frameMs > 0.0 ? durationMs / frameMs * 100.0 : 0.0;
		return string.Create(CultureInfo.InvariantCulture, $"{durationMs:0.00} ms ({percentage:0.0}%)");
	}
}

internal sealed class ProfilerDisplayNode
{
	private readonly Dictionary<string, int> _childIndicesByName = new();

	public ProfilerDisplayNode(string name, double durationMs, long allocatedBytes, List<ProfilerDisplayNode> children)
	{
		Name = name;
		DurationMs = durationMs;
		AllocatedBytes = allocatedBytes;
		Children = children;
		for (int i = 0; i < children.Count; i++)
		{
			_childIndicesByName[children[i].Name] = i;
		}
	}

	public string Name { get; }
	public double DurationMs { get; private set; }
	public long AllocatedBytes { get; private set; }
	public List<ProfilerDisplayNode> Children { get; }

	public void AddMetrics(double durationMs, long allocatedBytes)
	{
		DurationMs += durationMs;
		AllocatedBytes += allocatedBytes;
	}

	public void MergeChildren(List<ProfilerDisplayNode> children)
	{
		for (int i = 0; i < children.Count; i++)
		{
			var child = children[i];
			if (_childIndicesByName.TryGetValue(child.Name, out var index))
			{
				Children[index].AddMetrics(child.DurationMs, child.AllocatedBytes);
				Children[index].MergeChildren(child.Children);
				continue;
			}

			_childIndicesByName[child.Name] = Children.Count;
			Children.Add(child);
		}
	}
}
