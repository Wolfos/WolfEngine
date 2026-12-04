using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Editor.Automation;

/// <param name="Exposure">The linear multiplier the primary view applied, read back from the GPU.</param>
/// <param name="AdaptedEv100">The EV100 the view had adapted to.</param>
/// <param name="TargetEv100">The EV100 metered in that frame, clamped to the configured range.</param>
/// <param name="Metered">Whether auto exposure metered the frame; false in manual mode.</param>
/// <param name="CameraPosition">The camera the render volumes below were resolved for.</param>
/// <param name="ActiveVolumes">The render volumes affecting that camera, in the order they apply.</param>
/// <param name="Resolved">The render settings after those volumes, as the renderer uses them.</param>
public sealed record ExposureStateResult(
	bool PlayMode,
	float? Exposure,
	float? AdaptedEv100,
	float? TargetEv100,
	bool? Metered,
	float[] CameraPosition,
	IReadOnlyList<ActiveRenderVolumeResult> ActiveVolumes,
	ResolvedRenderSettingsResult Resolved);

public sealed record ActiveRenderVolumeResult(string? EntityId, string Name, float Weight, float Priority);

/// <summary>The visual settings render volumes can override, after resolving them for the camera.</summary>
public sealed record ResolvedRenderSettingsResult(
	bool AutoExposureEnabled,
	float ManualExposure,
	float MinEv100,
	float MaxEv100,
	float Compensation,
	float AdaptationSpeedUp,
	float AdaptationSpeedDown,
	bool FogEnabled,
	float FogExtinction,
	float FogLocalVolumeDensityScale,
	float[] FogAlbedo,
	float[] SkyTint,
	float DiffuseIndirectMultiplier,
	float SpecularIndirectMultiplier,
	float BloomThreshold,
	float BloomIntensity,
	string? ColorGradingLookupTable,
	float ColorGradingContribution);

/// <param name="EntityId">The new volume entity's persistent id.</param>
/// <param name="ProfileId">The node id of the profile the volume uses.</param>
/// <param name="ProfilePath">The profile's project-relative path when this call created it.</param>
public sealed record RenderVolumeCreationResult(
	string EntityId,
	string Name,
	string ProfileId,
	string? ProfilePath,
	string Shape,
	float[] Position);

/// <summary>Auto exposure settings, render volumes and the exposure the renderer applied, for validating them.</summary>
public sealed partial class EditorRemoteAutomationController
{
	private readonly Projects.IDataAssetCreator _dataAssetCreator;

	/// <summary>
	/// Changes the active scene's auto exposure in memory, without saving its render config. Settings left null keep
	/// their current values.
	/// </summary>
	public Task<string> SetAutoExposureAsync(AutoExposureOverrides overrides, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var config = GetActiveRenderConfig();
			var autoExposure = overrides.ApplyTo(config.AutoExposure);
			config.AutoExposure = autoExposure;

			return $"Auto exposure: enabled {autoExposure.Enabled}, EV100 {autoExposure.MinEv100}..{autoExposure.MaxEv100}, " +
			       $"compensation {autoExposure.Compensation}, adaptation up {autoExposure.AdaptationSpeedUp}/s, " +
			       $"down {autoExposure.AdaptationSpeedDown}/s, percentiles {autoExposure.LowPercentile}..{autoExposure.HighPercentile}. " +
			       "Changed in memory only.";
		}, cancellationToken);

	/// <summary>
	/// Reads the primary view's exposure back from the GPU and resolves the active scene's render volumes for the
	/// camera the view renders from: the gameplay camera in Play mode, the editor camera otherwise.
	/// </summary>
	public async Task<ExposureStateResult> GetExposureStateAsync(CancellationToken cancellationToken)
	{
		await Enqueue(() => _renderGraph.RequestExposureReadback(), cancellationToken).ConfigureAwait(false);
		var before = await Enqueue(() => _renderGraph.GetExposureReadback(), cancellationToken).ConfigureAwait(false);

		// The copy is recorded in one frame and read at the start of the next frame's exposure pass.
		ExposureReadback? readback = null;
		for (var attempt = 0; attempt < 10; attempt++)
		{
			await WaitForRenderFramesAsync(1, cancellationToken).ConfigureAwait(false);
			readback = await Enqueue(() => _renderGraph.GetExposureReadback(), cancellationToken).ConfigureAwait(false);
			if (readback is not null && ReferenceEquals(readback, before) == false)
			{
				break;
			}
		}

		return await Enqueue(() =>
		{
			var scene = _playSession.RuntimeScene ?? _sceneWorkspace.CurrentScene;
			var cameraPosition = GetRenderingCameraPosition();
			var resolved = GetActiveRenderConfig().Clone();
			var volumes = new List<ActiveRenderVolume>();
			RenderVolumeResolver.Collect(scene.World, cameraPosition, volumes);
			RenderVolumeResolver.Resolve(resolved, volumes);

			var activeVolumes = volumes
				.Select(volume => new ActiveRenderVolumeResult(
					scene.EntityIds.TryGetValue(volume.Entity, out var id) ? id.ToString("D") : null,
					scene.World.HasComponent<NameComponent>(volume.Entity)
						? scene.World.GetComponent<NameComponent>(volume.Entity).Name
						: string.Empty,
					volume.Weight,
					volume.Priority))
				.ToList();
			var fog = resolved.VolumetricFog;
			var skyTint = resolved.Sky.Tint;
			var grading = resolved.ColorGrading;
			var settings = new ResolvedRenderSettingsResult(
				resolved.AutoExposure.Enabled,
				resolved.Tonemapping.Exposure,
				resolved.AutoExposure.MinEv100,
				resolved.AutoExposure.MaxEv100,
				resolved.AutoExposure.Compensation,
				resolved.AutoExposure.AdaptationSpeedUp,
				resolved.AutoExposure.AdaptationSpeedDown,
				fog.Enabled,
				fog.Extinction,
				fog.LocalVolumeDensityScale,
				[fog.Albedo.R, fog.Albedo.G, fog.Albedo.B],
				[skyTint.R, skyTint.G, skyTint.B],
				resolved.Lighting.DiffuseIndirectMultiplier,
				resolved.Lighting.SpecularIndirectMultiplier,
				resolved.Bloom.Threshold,
				resolved.Bloom.Intensity,
				grading.LookupTable.IsValid ? grading.LookupTable.NodeId.ToString("D") : null,
				grading.Contribution);

			return new ExposureStateResult(
				_playSession.RuntimeScene is not null,
				readback?.Exposure,
				readback?.AdaptedEv100,
				readback?.TargetEv100,
				readback?.Metered,
				[cameraPosition.X, cameraPosition.Y, cameraPosition.Z],
				activeVolumes,
				settings);
		}, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Creates a render volume entity in the active scene, the way adding a RenderVolume component in the editor
	/// does, with a profile: an existing one by path, or a new one written from <paramref name="profileJson"/>. The
	/// entity is not saved; the new profile is written to disk at once.
	/// </summary>
	public Task<RenderVolumeCreationResult> CreateRenderVolumeAsync(
		string? name,
		string shape,
		Vector3 position,
		Vector3 size,
		float radius,
		float blendDistance,
		float priority,
		float weight,
		string? profilePath,
		string? profileJson,
		string profileFolder,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (Enum.TryParse<RenderVolumeShape>(shape, true, out var parsedShape) == false ||
			    Enum.IsDefined(parsedShape) == false)
			{
				throw new ArgumentException("Shape must be Global, Box or Sphere.", nameof(shape));
			}

			var (profileId, createdPath) = ResolveRenderVolumeProfile(profilePath, profileJson, profileFolder, name);

			var scene = _playSession.ActiveScene;
			var created = _sceneAuthoring.CreateEntity(scene, EntityCreationPreset.Empty, position, name ?? "Render Volume");
			ThrowIfRefused(created.RefusalReason);
			var entity = created.Value;
			ThrowIfRefused(_sceneAuthoring.AddComponent(scene, entity, typeof(RenderVolume)).RefusalReason);

			scene.World.SetLocalPosition(entity, position);
			ref var volume = ref scene.World.GetComponent<RenderVolume>(entity);
			volume.Shape = parsedShape;
			volume.Size = size;
			volume.Radius = radius;
			volume.BlendDistance = blendDistance;
			volume.Priority = priority;
			volume.Weight = weight;
			volume.Profile = new AssetRef<RenderVolumeProfile> { NodeId = profileId };

			return new RenderVolumeCreationResult(
				scene.EntityIds[entity].ToString("D"),
				scene.World.GetComponent<NameComponent>(entity).Name,
				profileId.ToString("D"),
				createdPath,
				parsedShape.ToString(),
				[position.X, position.Y, position.Z]);
		}, cancellationToken);

	private (Guid ProfileId, string? CreatedPath) ResolveRenderVolumeProfile(
		string? profilePath,
		string? profileJson,
		string profileFolder,
		string? name)
	{
		if (string.IsNullOrWhiteSpace(profilePath) == false)
		{
			if (_assetPipelineService.TryGetPrimaryNodeIdForRelativeSourcePath(
				    _projectService.ProjectRootPath!,
				    profilePath,
				    out var existingId) == false)
			{
				throw new InvalidOperationException($"No asset at '{profilePath}'.");
			}

			return (existingId, null);
		}

		var profile = string.IsNullOrWhiteSpace(profileJson)
			? new RenderVolumeProfile()
			: JsonSerializer.Deserialize<RenderVolumeProfile>(profileJson, AssetJson.SerializerOptions) ??
			  throw new ArgumentException("The profile JSON is empty.", nameof(profileJson));
		var baseName = string.IsNullOrWhiteSpace(name) ? "Render Volume Profile" : $"{name} Profile";
		var result = _dataAssetCreator.CreateDataAsset(typeof(RenderVolumeProfile), profileFolder, baseName, profile);
		if (result.Success == false || result.AssetId is not { } createdId)
		{
			throw new InvalidOperationException($"Could not create the render volume profile: {result.ErrorMessage}");
		}

		var createdPath = _assetPipelineService.TryGetAsset(_projectService.ProjectRootPath!, createdId, out var entry)
			? entry.RelativeSourcePath
			: null;

		return (createdId, createdPath);
	}

	/// <summary>The position the primary view renders from: the gameplay camera in Play mode, else the editor camera.</summary>
	private Vector3 GetRenderingCameraPosition()
	{
		if (_playSession.State == EditorPlayState.Playing || _playSession.State == EditorPlayState.Paused)
		{
			if (_playSession.RuntimeScene is { } runtimeScene)
			{
				foreach (var entry in runtimeScene.World.View<Camera, WorldTransform>())
				{
					if (runtimeScene.World.IsEnabled(entry.Entity))
					{
						return entry.Second.LocalToWorld.Translation;
					}
				}
			}
		}

		if (_cameraSystem.TryGetCameraPose(RenderViewId.Primary, out var position, out _) == false)
		{
			throw new InvalidOperationException("The editor camera is not ready; wait for render frames first.");
		}

		return position;
	}
}

/// <summary>Auto exposure settings an automation call changes; null leaves a setting as it is.</summary>
public readonly record struct AutoExposureOverrides(
	bool? Enabled,
	float? MinEv100,
	float? MaxEv100,
	float? Compensation,
	float? AdaptationSpeedUp,
	float? AdaptationSpeedDown,
	float? LowPercentile,
	float? HighPercentile)
{
	public AutoExposureConfig ApplyTo(AutoExposureConfig autoExposure)
	{
		if (Enabled.HasValue)
		{
			autoExposure.Enabled = Enabled.Value;
		}

		if (MinEv100.HasValue)
		{
			autoExposure.MinEv100 = MinEv100.Value;
		}

		if (MaxEv100.HasValue)
		{
			autoExposure.MaxEv100 = MaxEv100.Value;
		}

		if (Compensation.HasValue)
		{
			autoExposure.Compensation = Compensation.Value;
		}

		if (AdaptationSpeedUp.HasValue)
		{
			autoExposure.AdaptationSpeedUp = AdaptationSpeedUp.Value;
		}

		if (AdaptationSpeedDown.HasValue)
		{
			autoExposure.AdaptationSpeedDown = AdaptationSpeedDown.Value;
		}

		if (LowPercentile.HasValue)
		{
			autoExposure.LowPercentile = LowPercentile.Value;
		}

		if (HighPercentile.HasValue)
		{
			autoExposure.HighPercentile = HighPercentile.Value;
		}

		return autoExposure;
	}
}
