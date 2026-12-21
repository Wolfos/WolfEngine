# Audio

WolfEngine stores sounds and music as **audio clips**. An **AudioSource** plays a clip from an entity in the scene. The **AudioListener**, usually on the camera, determines where you hear it from. Game code can also play clips directly.

For example, as the player walks away from a campfire, the crackling gets quieter. The exploration theme keeps playing. When a fight starts, the combat theme takes over.

## Guides

- [Sound effects (SFX)](SFX.md) shows how to set up a campfire, adjust how far the sound carries, and play a sound when a hit lands.
- [Music](Music.md) covers looping a track, fading between themes, and switching to combat music during a fight.

## Import a clip

1. Choose **Import > Import Audio...** and select a mono or stereo WAV, FLAC, MP3, or Ogg Vorbis file.
2. In the **Assets** workspace, select the clip. The **Asset Editor** shows its duration and how WolfEngine prepared it under **Cooked as**.
3. Leave **Usage** on **Auto** or choose **Sfx** or **Music** to override it.

![The 0.35-second Impact clip is predecoded. The Usage menu offers Auto, Sfx, and Music.](images/audio/usage.png)

| Usage | How WolfEngine prepares the clip |
| --- | --- |
| **Auto** | Uses **Sfx** for clips shorter than 10 seconds and **Music** for clips of 10 seconds or longer. |
| **Sfx** | **Predecoded**. Converts the clip to 48 kHz, 16-bit PCM on import so it can start quickly. |
| **Music** | **Streaming**. Keeps the original encoding and decodes the clip as it plays. |

**Usage** and **Bus** are independent. For example, choose **Music** to stream a long recording of a river and play it on the **Ambient** bus.

## Use clips in game code

Add a public `AssetRef<AudioClip>` field to a component or data asset for each clip you want to assign in the editor. For example, give a shield a sound to play when a sword hits it.

```csharp
using WolfEngine.AssetPipeline;
using WolfEngine.Audio;
using WolfEngine.ECS;

public struct ShieldSounds : IEntityComponent
{
	public AssetRef<AudioClip> Impact;
}
```

Add **ShieldSounds** to the shield and choose a clip in **Impact**. Ask for `IAudioService` in your [gameplay system's constructor](Gameplay.md#registering-services). The examples call it `audio`. Call its methods from your normal game update. WolfEngine handles playback on a separate thread.

## Adjust the mix

A **bus** groups sounds so you can adjust them together. Use **Sfx** for effects, **Ambient** for sounds such as wind and running water, and **Music** for the score. The master volume affects all three.

Volumes are in decibels (dB). **0** plays the sound as recorded. **−6** roughly halves its amplitude. The range is **−80** (`AudioVolume.Silence`) to **12** (`AudioVolume.Maximum`).

For a settings slider that runs from 0 to 1, use `AudioVolume.FromGain` to convert its value to decibels. Use `AudioVolume.ToGain` to go back.

```csharp
audio.SetMasterVolume(AudioVolume.FromGain(masterSlider));
audio.SetBusVolume(AudioBus.Music, AudioVolume.FromGain(musicSlider));
```

Set a bus to `AudioVolume.Silence` to mute it while its sounds keep playing. Call `audio.StopBus(AudioBus.Sfx)` to stop all effects on that bus.
