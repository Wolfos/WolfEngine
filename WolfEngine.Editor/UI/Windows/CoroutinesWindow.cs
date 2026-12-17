using System.Globalization;
using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

/// <summary>
/// Lists the coroutines running on the Play-mode world: name, owner entity, what each is waiting on and how long it
/// has run.
/// </summary>
internal sealed class CoroutinesWindow : EditorWindow
{
	private readonly IEditorPlaySession _playSession;
	private readonly List<CoroutineInfo> _coroutines = new();

	public CoroutinesWindow(IEditorPlaySession playSession)
	{
		_playSession = playSession ?? throw new ArgumentNullException(nameof(playSession));
	}

	public override string Name => "Coroutines";

	public override void Draw(EditorScene scene)
	{
		// Wide enough for the four columns when it first opens floating.
		ImGui.SetNextWindowSize(new Vector2(720.0f, 320.0f), ImGuiCond.FirstUseEver);
		Begin();

		if (_playSession.RuntimeScene is not { } runtimeScene)
		{
			ImGui.TextWrapped("Coroutines run in Play mode. Enter Play mode to see them.");
			ImGui.End();

			return;
		}

		var world = runtimeScene.World;
		var scheduler = world.Coroutines;
		scheduler.GetRunning(_coroutines);
		ImGui.TextUnformatted(string.Create(
			CultureInfo.InvariantCulture,
			$"World {world.Id}: {_coroutines.Count} running, game time {scheduler.GameTime:0.00} s, real time {scheduler.RealTime:0.00} s"));
		if (world.IsPaused)
		{
			ImGui.SameLine();
			ImGui.TextDisabled("(game paused)");
		}

		ImGui.Separator();
		DrawTable(world);

		ImGui.End();
	}

	private void DrawTable(World world)
	{
		if (_coroutines.Count == 0)
		{
			ImGui.TextDisabled("No coroutines are running.");

			return;
		}

		var flags = ImGuiTableFlags.RowBg |
		            ImGuiTableFlags.BordersInnerV |
		            ImGuiTableFlags.Resizable |
		            ImGuiTableFlags.ScrollY;
		if (ImGui.BeginTable("coroutines", 4, flags) == false)
		{
			return;
		}

		ImGui.TableSetupScrollFreeze(0, 1);
		ImGui.TableSetupColumn("Name");
		ImGui.TableSetupColumn("Owner");
		ImGui.TableSetupColumn("Waiting on");
		ImGui.TableSetupColumn("Running");
		ImGui.TableHeadersRow();

		foreach (var coroutine in _coroutines)
		{
			ImGui.TableNextRow();

			ImGui.TableNextColumn();
			ImGui.TextUnformatted(coroutine.Name);

			ImGui.TableNextColumn();
			ImGui.TextUnformatted(DescribeOwner(world, coroutine.Owner));

			ImGui.TableNextColumn();
			ImGui.TextUnformatted(DescribeWait(coroutine));

			ImGui.TableNextColumn();
			ImGui.TextUnformatted(string.Create(CultureInfo.InvariantCulture, $"{coroutine.RunningTime:0.0} s"));
		}

		ImGui.EndTable();
	}

	internal static string DescribeOwner(World world, Entity owner)
	{
		if (owner.IsValid == false)
		{
			return "-";
		}

		if (world.IsAlive(owner) == false)
		{
			return $"#{owner.Index} (destroyed)";
		}

		if (world.HasComponent<NameComponent>(owner))
		{
			return world.GetComponent<NameComponent>(owner).Name;
		}

		return $"#{owner.Index}";
	}

	internal static string DescribeWait(CoroutineInfo coroutine)
	{
		var wait = coroutine.Wait switch
		{
			CoroutineWait.NextFrame => "next frame",
			CoroutineWait.Delay => string.Create(CultureInfo.InvariantCulture, $"delay, {coroutine.WaitRemaining:0.00} s left"),
			CoroutineWait.DelayRealtime => string.Create(CultureInfo.InvariantCulture, $"realtime delay, {coroutine.WaitRemaining:0.00} s left"),
			CoroutineWait.Until => "condition",
			CoroutineWait.NextPhysicsUpdate => "next physics step",
			_ => "other awaitable"
		};

		return coroutine.IsCancelling ? $"{wait} (cancelling)" : wait;
	}
}
