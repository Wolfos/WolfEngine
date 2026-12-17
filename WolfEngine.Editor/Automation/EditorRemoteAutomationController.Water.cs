using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Editor.Automation;

/// <summary>An ocean an automation call set up; see <see cref="EditorRemoteAutomationController.SetWaterOceanAsync"/>.</summary>
/// <param name="MaxHeight">The most its waves raise or lower the surface, in metres.</param>
/// <param name="Wavelengths">Each of its waves' length, in metres.</param>
internal sealed record AutomationWaterOceanResult(
	string EntityId,
	float SeaLevel,
	float MaxHeight,
	float MaxHorizontalDisplacement,
	float[] Wavelengths);

/// <summary>What the engine's <see cref="IWaterQueries"/> answers at a point, for comparing with what is drawn there.</summary>
/// <param name="InWater">False when the point has no water above or below it; the other values are then zero.</param>
/// <param name="TimeSeconds">The world water clock the answer is for.</param>
/// <param name="ClockHeld">True while <c>set_water_time</c> holds the clock.</param>
internal sealed record AutomationWaterSampleResult(
	bool InWater,
	float Height,
	float Depth,
	float[] Normal,
	float[] Flow,
	float Foam,
	bool IsOcean,
	double TimeSeconds,
	bool ClockHeld,
	bool PlayMode);

/// <summary>Water automation: oceans, the world water clock and CPU queries of the active scene.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private bool _waterClockHeld;

	/// <summary>
	/// Makes an entity of the active scene an ocean, in memory: a <see cref="WaterBody"/> of kind Ocean with a Water
	/// material and these waves, its entity moved to the sea level. Without an entity id a new "Ocean" entity is made.
	/// </summary>
	public Task<AutomationWaterOceanResult> SetWaterOceanAsync(
		Guid? entityId,
		string materialPath,
		float seaLevel,
		WaterOceanSettings waves,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var material = ResolveCatalogAsset(materialPath, AssetType.Material, "materialPath");
			var scene = _playSession.ActiveScene;
			Entity entity;
			if (entityId.HasValue)
			{
				entity = GetActiveSceneEntity(scene, entityId.Value);
			}
			else
			{
				var created = _sceneAuthoring.CreateEntity(scene, EntityCreationPreset.Empty, Vector3.Zero, "Ocean");
				ThrowIfRefused(created.RefusalReason);
				entity = created.Value;
			}

			var edit = _sceneAuthoring.BeginTransformEdit(scene, [entity]);
			edit.SetWorldPosition(entity, new Vector3(0.0f, seaLevel, 0.0f));
			edit.Commit();

			var world = scene.World;
			var body = world.HasComponent<WaterBody>(entity) ? world.GetComponent<WaterBody>(entity) : new WaterBody();
			body.Enabled = true;
			body.Kind = WaterBodyKind.Ocean;
			body.Material = new AssetRef<Material> { NodeId = material.Id };
			body.Ocean = waves;
			if (world.HasComponent<WaterBody>(entity))
			{
				world.GetComponent<WaterBody>(entity) = body;
			}
			else
			{
				world.AddComponent(entity, body);
			}

			var built = WaterOceanWaves.Build(waves);

			return new AutomationWaterOceanResult(
				scene.EntityIds[entity].ToString("D"),
				seaLevel,
				built.MaxHeight,
				built.MaxHorizontalDisplacement,
				built.Waves.Select(wave => wave.Wavelength).ToArray());
		}, cancellationToken);

	/// <summary>
	/// Asks the engine's <see cref="IWaterQueries"/> for the water at a point of the active scene, at the world's water
	/// clock or at <paramref name="timeSeconds"/>.
	/// </summary>
	public Task<AutomationWaterSampleResult> SampleWaterAsync(
		Vector3 position,
		double? timeSeconds,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var world = _playSession.ActiveScene.World;
			var time = timeSeconds ?? WaterQuery.GetTimeSeconds(world);
			var found = WaterQuery.TrySample(world, position, time, out var sample);

			return new AutomationWaterSampleResult(
				found,
				sample.Height,
				sample.Depth,
				[sample.Normal.X, sample.Normal.Y, sample.Normal.Z],
				[sample.Flow.X, sample.Flow.Y, sample.Flow.Z],
				sample.Foam,
				sample.IsOcean,
				time,
				_waterClockHeld,
				_playSession.IsActive);
		}, cancellationToken);

	/// <summary>
	/// Sets the active scene's water clock, and with <paramref name="hold"/> keeps it there so the waves stand still for
	/// captures until it is set again without.
	/// </summary>
	public Task<string> SetWaterTimeAsync(double timeSeconds, bool hold, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var world = _playSession.ActiveScene.World;
			WaterQuery.SetTimeSeconds(world, timeSeconds, hold);
			_waterClockHeld = hold;

			return $"Water clock at {timeSeconds} s{(hold ? ", held" : ", running")}.";
		}, cancellationToken);
}
