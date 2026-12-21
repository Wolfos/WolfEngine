using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.Audio;
using WolfEngine.ECS;

namespace WolfEngine.Editor.Automation;

/// <param name="Position">The listener's world position.</param>
/// <param name="Forward">The direction it faces; its right is +X of that frame.</param>
internal sealed record AutomationAudioListenerResult(string EntityName, float[] Position, float[] Forward);

/// <summary>One <see cref="AudioSource"/> in the Play-mode scene and the mix the audio thread last gave it.</summary>
/// <param name="Pan">From -1, fully left, to 1, fully right, as heard by the listener.</param>
/// <param name="SpatialGain">Linear volume multiplier from distance and spatial blend.</param>
/// <param name="EffectiveVolume">Source volume with fade and spatial gain applied, in decibels, before bus and master volume.</param>
internal sealed record AutomationAudioSourceResult(
	string? EntityId,
	string EntityName,
	string? ClipId,
	bool Playing,
	bool HasVoice,
	bool VoicePlaying,
	bool VoicePaused,
	string Bus,
	float[] Position,
	float Distance,
	float SpatialGain,
	float Fade,
	float EffectiveVolume,
	float Pan,
	float Pitch);

/// <param name="ClockSeconds">The <see cref="AudioClock"/>: real time that ignores the game pause.</param>
internal sealed record AutomationAudioStateResult(
	bool PlayMode,
	bool AudioAvailable,
	double ClockSeconds,
	uint GamePauseReasons,
	AutomationAudioListenerResult? Listener,
	IReadOnlyList<AutomationAudioSourceResult> Sources);

/// <summary>Spatial audio automation: positional sources and the listener in the Play-mode scene, and their reported mix.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private const string AutomationAudioListenerName = "Automation Audio Listener";

	/// <summary>
	/// Gives an entity of the Play-mode scene an <see cref="AudioSource"/> playing a clip, or makes a new entity for it
	/// at <paramref name="position"/>. Returns its state once the spatial audio system has started it.
	/// </summary>
	public Task<AutomationAudioSourceResult> PlayAudioSourceAsync(
		string clipPath,
		Vector3 position,
		Guid? entityId,
		bool loop,
		float volume,
		float minDistance,
		float maxDistance,
		string falloff,
		float spatialBlend,
		string bus,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _playSession.RuntimeScene
				?? throw new InvalidOperationException("Audio sources play in Play mode. Call enter_play_mode first.");
			var clip = ResolveAudioClip(clipPath);
			if (Enum.TryParse<AudioFalloff>(falloff, ignoreCase: true, out var falloffMode) == false)
			{
				throw new InvalidOperationException($"Unknown falloff '{falloff}'. Use InverseDistance, Linear or Curve.");
			}

			if (Enum.TryParse<AudioBus>(bus, ignoreCase: true, out var audioBus) == false)
			{
				throw new InvalidOperationException($"Unknown bus '{bus}'. Use Sfx, Music or Ambient.");
			}

			var world = scene.World;
			Entity entity;
			if (entityId is { } id)
			{
				if (scene.TryGetEntity(id, out entity) == false)
				{
					throw new InvalidOperationException($"Entity '{id:D}' was not found in the Play-mode scene.");
				}
			}
			else
			{
				entity = world.CreateEntity("Automation Audio Source", Matrix4x4.CreateTranslation(position));
			}

			var source = AudioSource.CreateDefault();
			source.Clip = new AssetRef<AudioClip>
			{
				NodeId = clip.Id
			};
			source.Playing = true;
			source.Loop = loop;
			source.Volume = volume;
			source.MinDistance = minDistance;
			source.MaxDistance = maxDistance;
			source.Falloff = falloffMode;
			source.SpatialBlend = spatialBlend;
			source.Bus = audioBus;
			if (world.HasComponent<AudioSource>(entity))
			{
				world.GetComponent<AudioSource>(entity) = source;
			}
			else
			{
				world.AddComponent(entity, source);
			}

			return DescribeAudioSource(scene, entity);
		}, cancellationToken);

	/// <summary>
	/// Puts an <see cref="AudioListener"/> at <paramref name="position"/> facing <paramref name="target"/> in the
	/// Play-mode scene. It is the scene's first listener, so it is heard from instead of the camera.
	/// </summary>
	public Task<AutomationAudioListenerResult> PlaceAudioListenerAsync(
		Vector3 position,
		Vector3 target,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _playSession.RuntimeScene
				?? throw new InvalidOperationException("The listener is placed in Play mode. Call enter_play_mode first.");
			var world = scene.World;
			var rotation = LookRotation(target - position);

			// Disable other listeners, so this one is heard regardless of which comes first.
			var listeners = new List<Entity>();
			foreach (var entry in world.View<AudioListener>())
			{
				listeners.Add(entry.Entity);
			}

			var automationListener = default(Entity);
			foreach (var listener in listeners)
			{
				if (world.HasComponent<NameComponent>(listener) &&
				    world.GetComponent<NameComponent>(listener).Name == AutomationAudioListenerName)
				{
					automationListener = listener;
				}
				else
				{
					world.SetEnabled(listener, false);
				}
			}

			if (automationListener.IsValid == false)
			{
				automationListener = world.CreateEntity(AutomationAudioListenerName, position, rotation, Vector3.One);
				world.AddComponent(automationListener, new AudioListener());
			}
			else
			{
				world.SetWorldPosition(automationListener, position);
				world.SetWorldRotation(automationListener, rotation);
			}

			var forward = Vector3.Transform(Vector3.UnitZ, rotation);

			return new AutomationAudioListenerResult(AutomationAudioListenerName, AudioVector(position), AudioVector(forward));
		}, cancellationToken);

	/// <summary>Every audio source in the Play-mode scene with the mix the audio thread last reported for it.</summary>
	public Task<AutomationAudioStateResult> GetAudioStateAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var clockSeconds = _audio.Clock.Now.TotalSeconds;
			if (_playSession.RuntimeScene is not { } scene)
			{
				return new AutomationAudioStateResult(false, _audio.IsAvailable, clockSeconds, 0, null, []);
			}

			var world = scene.World;
			AutomationAudioListenerResult? listener = null;
			foreach (var entry in world.View<AudioListener>())
			{
				if (world.HasComponent<WorldTransform>(entry.Entity))
				{
					var matrix = world.GetComponent<WorldTransform>(entry.Entity).LocalToWorld;
					var forward = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, matrix));
					listener = new AutomationAudioListenerResult(DescribeAudioEntityName(world, entry.Entity), AudioVector(matrix.Translation), AudioVector(forward));
					break;
				}
			}

			var entities = new List<Entity>();
			foreach (var entry in world.View<AudioSource>())
			{
				entities.Add(entry.Entity);
			}

			var sources = entities.Select(entity => DescribeAudioSource(scene, entity)).ToList();

			return new AutomationAudioStateResult(true, _audio.IsAvailable, clockSeconds, world.PauseReasons, listener, sources);
		}, cancellationToken);

	private AutomationAudioSourceResult DescribeAudioSource(EditorScene scene, Entity entity)
	{
		var world = scene.World;
		var source = world.GetComponent<AudioSource>(entity);
		var position = world.TryGetCurrentWorldMatrix(entity, out var matrix) ? matrix.Translation : Vector3.Zero;
		var hasVoice = _audio.TryGetVoiceState(source.Handle, out var voice);

		return new AutomationAudioSourceResult(
			scene.EntityIds.TryGetValue(entity, out var id) ? id.ToString("D") : null,
			DescribeAudioEntityName(world, entity),
			source.Clip.IsValid ? source.Clip.NodeId.ToString("D") : null,
			source.Playing,
			hasVoice,
			voice.IsPlaying,
			voice.IsPaused,
			source.Bus.ToString(),
			AudioVector(position),
			voice.Distance,
			voice.SpatialGain,
			voice.Fade,
			hasVoice ? voice.EffectiveVolume : AudioVolume.Silence,
			voice.Pan,
			voice.Pitch);
	}

	private static string DescribeAudioEntityName(World world, Entity entity)
	{
		return world.HasComponent<NameComponent>(entity)
			? world.GetComponent<NameComponent>(entity).Name
			: $"Entity {entity}";
	}

	private AssetDatabaseEntry ResolveAudioClip(string clipPath)
	{
		if (string.IsNullOrWhiteSpace(clipPath))
		{
			throw new InvalidOperationException("clip_path is required.");
		}

		var fullProjectPath = Path.GetFullPath(_projectPath);
		var fullClipPath = Path.GetFullPath(Path.IsPathRooted(clipPath)
			? clipPath
			: Path.Combine(fullProjectPath, clipPath));
		var relativePath = Normalize(Path.GetRelativePath(fullProjectPath, fullClipPath));
		var clip = _projectService.CurrentAssetDatabase.Assets.FirstOrDefault(candidate =>
			candidate.Type == AssetType.AudioClip &&
			(string.Equals(Normalize(candidate.RelativeAssetPath), relativePath, StringComparison.OrdinalIgnoreCase) ||
			 string.Equals(Normalize(candidate.RelativeSourcePath), relativePath, StringComparison.OrdinalIgnoreCase)));

		return clip ?? throw new InvalidOperationException(
			$"Audio clip '{clipPath}' was not found in the open project's asset database.");
	}

	/// <summary>The rotation that turns +Z, the forward axis, towards <paramref name="direction"/>, with +Y kept up.</summary>
	private static Quaternion LookRotation(Vector3 direction)
	{
		if (direction.LengthSquared() < 1e-8f)
		{
			return Quaternion.Identity;
		}

		direction = Vector3.Normalize(direction);
		var yaw = MathF.Atan2(direction.X, direction.Z);
		var pitch = -MathF.Asin(Math.Clamp(direction.Y, -1.0f, 1.0f));

		return Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0.0f);
	}

	private static float[] AudioVector(Vector3 value) => [value.X, value.Y, value.Z];
}
