using System.Text;
using WolfEngine.ConsoleCommands;

namespace WolfEngine.Audio;

/// <summary>The <c>music</c> console command: what the engine's <see cref="MusicPlayer"/> plays, from which layer, and why.</summary>
internal sealed class MusicConsoleCommand(MusicPlayer player) : ConsoleCommand
{
	private readonly MusicPlayer _player = player ?? throw new ArgumentNullException(nameof(player));

	public override string Name => "music";

	public override string Help => "Shows which music layer is heard, what it plays and every layer added.";

	public override ConsoleCommandResult Execute(ConsoleCommandContext context)
	{
		return ConsoleCommandResult.Success(Describe(_player.GetState()));
	}

	public static string Describe(MusicPlayerState state)
	{
		ArgumentNullException.ThrowIfNull(state);

		var text = new StringBuilder();
		if (state.CurrentLayer is null)
		{
			text.Append("No music layers.");
		}
		else
		{
			text.Append($"Layer '{state.CurrentLayer}': {DescribePhase(state)}");
			foreach (var layer in state.Layers)
			{
				var marks = layer.IsCurrent
					? " (heard)"
					: layer.IsPaused
						? " (paused)"
						: "";
				text.Append($"\n  {layer.Priority,5}  {layer.Name}{marks}");
			}
		}

		if (state.LastProblem is not null)
		{
			text.Append($"\nLast problem: {state.LastProblem}");
		}

		return text.ToString();
	}

	private static string DescribePhase(MusicPlayerState state)
	{
		return state.Phase switch
		{
			MusicPlaybackPhase.Playing => $"playing {state.Clip}",
			MusicPlaybackPhase.Waiting => $"waiting {state.PhaseRemaining.TotalSeconds:0.#} s for the music before it to fade",
			MusicPlaybackPhase.Silent when state.PhaseRemaining > TimeSpan.Zero => $"silent for {state.PhaseRemaining.TotalSeconds:0.#} s",
			MusicPlaybackPhase.Silent => "silent",
			_ => "starting"
		};
	}
}
