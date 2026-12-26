# Music

Use `PlayMusic` to play a theme and crossfade to another track. When several parts of the game can change the music, use [music layers](#switch-to-combat-music). For example, a fight can interrupt the exploration theme and let it continue when the last enemy falls.

Both approaches play on the **Music** bus and keep playing across scene changes and game pauses. Choose one approach for the score. Calling `PlayMusic` while a layer is playing starts a second track alongside it.

## Play a theme

1. [Import a track](Audio.md#import-a-clip). In **Assets**, select it and set **Usage** to **Music**. Check that the **Asset Editor** shows **Streaming** under **Cooked as**.
2. [Assign the track](Audio.md#use-clips-in-game-code) to an `AssetRef<AudioClip>` field called `Exploration`.
3. Call `audio.PlayMusic(Exploration)` once when the player starts exploring. The track loops until you stop or replace it.

![The 32-second Exploration clip in the Asset Editor with Usage set to Music and Cooked as set to Streaming.](images/audio/streaming.png)

To play a victory theme once, assign a second track to `Victory`. When the player wins, call `PlayMusic` again.

```csharp
audio.PlayMusic(Victory, new AudioMusicOptions
{
	Loop = false,
	Volume = -3.0f,
	CrossfadeDuration = TimeSpan.FromSeconds(2)
});
```

Over two seconds, Exploration fades out while Victory fades in. When Victory finishes, the music stops. The default crossfade lasts one second. Use `TimeSpan.Zero` for an immediate switch.

To end the music early, call `audio.StopMusic(TimeSpan.FromMilliseconds(500))` for a half-second fade.

## Switch to combat music

A **layer** gives a theme a name, a priority, and a rule for choosing what to play. The layer with the highest priority takes over. If two priorities match, the one added last wins.

To try this example, assign two clips to `Exploration` and `Battle`. Request `IMusicPlayer` in your [gameplay service](Gameplay.md#registering-services). The examples call it `music`.

### Choose a track

Each layer asks a **selector** for a **cue**. The cue tells the player which clip to play and whether to repeat it. This selector always loops the same clip.

```csharp
using WolfEngine.AssetPipeline;
using WolfEngine.Audio;

internal sealed class Theme(AssetRef<AudioClip> clip) : IMusicSelector
{
	public MusicCue SelectNext(in MusicSelection selection)
	{
		return MusicCue.Looping(clip);
	}
}
```

### Set up the layers

Create the two layers once and keep them in your service. Give Exploration a priority of **0** and Combat a priority of **10**.

```csharp
var exploration = new MusicLayer("Exploration", 0, new Theme(Exploration))
{
	Resume = MusicResumeMode.Continue
};

var combat = new MusicLayer("Combat", 10, new Theme(Battle))
{
	Enter = MusicTransition.Cut
};
```

1. When exploration starts, call `music.Add(exploration)`. Wait until you hear the theme.
2. When combat starts, call `music.Add(combat)`. Battle starts immediately and Exploration pauses.
3. When combat ends, call `music.Remove(combat)`. Exploration continues from where it paused, fading back in over two seconds as Battle fades out.

Use the same layer instances for `Add` and `Remove`. Adding the same instance twice has no effect. If a layer should last for one scene, remove it when you leave that scene.

### Check which layer is playing

In Play mode, open **Console** next to **Log**. Type `music` and press **Enter** after each step above.

![Three runs of the music command. Exploration is heard first, then Combat is heard while Exploration is paused, then Exploration is heard again.](images/audio/layers.png)

The first line shows the current layer and the clip's asset ID. The list below shows the priorities. Look for `(heard)` beside Combat and `(paused)` beside Exploration during the fight. After the fight, the same Exploration clip should be playing again.

The command reports layers. If you see `No music layers.` while a theme is playing, check whether you started it with `PlayMusic`.

## Change how themes switch

The incoming layer's `Enter` controls the change. In the example, Combat chooses how the fight starts. Exploration chooses how the music changes back.

| Transition | What you hear |
| --- | --- |
| `MusicTransition.Cut` | The old track stops and the new one starts immediately. |
| `MusicTransition.Crossfade(duration)` | One track fades out as the other fades in. The default is two seconds. |
| `MusicTransition.FadeOutThenPlay(duration)` | The old track fades out completely before the new one starts at full volume. |

Set `Resume` to `MusicResumeMode.Continue` to keep the layer's place in a track or a silence between tracks. The default, `MusicResumeMode.Restart`, asks the selector for a new cue when the layer takes over again.

For a quiet area, add a layer that plays silence. Give it a higher priority than Combat if the area should stay quiet even during a fight.

```csharp
var cave = MusicLayer.Silence("Cave", 20);
music.Add(cave);
```

Call `music.Remove(cave)` when the player leaves. The highest remaining layer takes over.

## Play a random playlist without repeating a track

Give a scene three exploration tracks called Forest, Meadow, and River. If Forest plays first, the player waits five seconds after it ends, then picks either Meadow or River. Each has an equal chance. Forest can play again after that.

![The ScenePlaylist component with Forest, Meadow, and River assigned to the three entries in Tracks.](images/audio/playlist.png)

### Create the playlist

Add `ScenePlaylist.cs` to your gameplay project. Each entry in the **Tracks** array has a **Clip** field you can set in the editor. The selector makes a new choice each time the music player asks for a cue.

```csharp
using System;
using System.Linq;
using WolfEngine.AssetPipeline;
using WolfEngine.Audio;
using WolfEngine.ECS;

public struct PlaylistTrack
{
	public AssetRef<AudioClip> Clip;
}

public struct ScenePlaylist : IEntityComponent
{
	public PlaylistTrack[] Tracks;
}

internal sealed class PlaylistSelector : IMusicSelector
{
	private readonly AssetRef<AudioClip>[] _tracks;

	public PlaylistSelector(PlaylistTrack[] tracks)
	{
		_tracks = tracks
			.Select(track => track.Clip)
			.Where(track => track.IsValid)
			.DistinctBy(track => track.NodeId)
			.ToArray();
	}

	public MusicCue SelectNext(in MusicSelection selection)
	{
		var previous = Array.IndexOf(_tracks, selection.Previous);
		var choices = previous < 0 ? _tracks.Length : _tracks.Length - 1;

		if (choices == 0) return MusicCue.SilenceForever;

		var index = Random.Shared.Next(choices);
		if (previous >= 0 && index >= previous)
		{
			index++;
		}

		return MusicCue.Track(_tracks[index], TimeSpan.FromSeconds(5));
	}
}
```

The selector ignores empty slots and counts each clip once. On the first pick, every track is available. After that, the random index skips over the previous track. With two tracks the player alternates between them. A single track plays once, then the layer stays quiet. An empty playlist stays silent.

Change `TimeSpan.FromSeconds(5)` to adjust the gap. The music player starts counting when the track ends.

### Start and stop the playlist

Use this playlist in place of the looping Exploration layer above. In your [gameplay module](Gameplay.md#lifecycle), import `Microsoft.Extensions.DependencyInjection` and `WolfEngine.Audio`. Add the two fields below and merge the methods into your module.

If `CreateSystems` already returns systems, just add the line that sets `_music` before the first `yield return` or `return`.

```csharp
private IMusicPlayer _music = null!;
private MusicLayer? _exploration;

public IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider)
{
	_music = serviceProvider.GetRequiredService<IMusicPlayer>();

	return Array.Empty<ISystem>();
}

public void OnLoaded(World world)
{
	foreach (var entry in world.View<ScenePlaylist>())
	{
		var selector = new PlaylistSelector(entry.First.Tracks ?? []);
		_exploration = new MusicLayer("Exploration", 0, selector)
		{
			Resume = MusicResumeMode.Continue
		};

		_music.Add(_exploration);

		break;
	}
}

public void OnUnloading(World world)
{
	if (_exploration is null) return;

	_music.Remove(_exploration);
	_exploration = null;
}
```

The module uses the first enabled playlist in the scene and removes its layer when the scene unloads. If combat interrupts the playlist, `Continue` preserves the position in the track or the time left in the gap.

### Try it in Play mode

1. [Import three tracks](Audio.md#import-a-clip) and click **Build and reload gameplay**.
2. In **Scene**, add **ScenePlaylist** to one entity. Expand **Tracks** and click **Add** three times. Expand each entry and choose a different **Clip**.
3. Enter Play mode and run `music` in **Console**. Run it again during the gap and after the next track starts. You should see the remaining silence, then a different clip ID.

![The Console shows Meadow playing, 3.4 seconds of silence remaining, then Forest playing with a different clip ID.](images/audio/playlist-console.png)

To add a skip button, call `_music.Repick(_exploration)` while the layer is active. The player asks for another track immediately and uses the layer's `Enter` transition. The selector still skips the previous track.

## Check the timing

- **Opening a menu.** The gap between tracks continues during a game pause. Pausing Play mode in the editor freezes both playback and the gap. For your own timers, use `audio.Clock.StartTimer(duration)` and `audio.Clock.HasElapsed(timer)` to follow the same clock.
- **Unexpected silence.** Run `music` to see how much silence or fade time remains. Check `Last problem` for a selector error or a track that ended in less than a second. The player waits at least ten seconds before retrying. For a short victory sting, use a [sound effect](SFX.md#play-a-sound-on-impact).
