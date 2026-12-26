using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Rendering;

/// <summary>Where a <see cref="RenderVolume"/> applies.</summary>
public enum RenderVolumeShape
{
	/// <summary>Everywhere in the world, whatever the transform.</summary>
	Global,

	/// <summary>Inside a box of <see cref="RenderVolume.Size"/> centred on the entity, turned and scaled with it.</summary>
	Box,

	/// <summary>Inside a sphere of <see cref="RenderVolume.Radius"/> around the entity, scaled by its largest axis.</summary>
	Sphere
}

/// <summary>
/// Overrides some of the scene's visual render settings while the camera is inside it: fog, exposure, sky tint,
/// ambient light, bloom and colour grading. Only the settings its <see cref="Profile"/> marks as overridden change;
/// everything else keeps the scene's render config. Volumes are applied from the lowest <see cref="Priority"/> to the
/// highest, each blending its settings over the result so far by its weight. A local volume's weight is one inside
/// its shape and falls to zero over <see cref="BlendDistance"/> outside it. Quality and performance settings, such as
/// anti-aliasing or render scale, are never overridden. See docs/render-volumes.md.
/// </summary>
public struct RenderVolume : IEntityComponent
{
	public RenderVolume()
	{
	}

	public bool Enabled = true;
	public RenderVolumeShape Shape = RenderVolumeShape.Global;

	/// <summary>Full size of a <see cref="RenderVolumeShape.Box"/> in the entity's local space.</summary>
	[Unit("m")]
	public Vector3 Size = new(10.0f, 10.0f, 10.0f);

	/// <summary>Radius of a <see cref="RenderVolumeShape.Sphere"/> in the entity's local space.</summary>
	[Unit("m")]
	public float Radius = 5.0f;

	/// <summary>
	/// Distance in metres outside the shape over which the volume fades in, so entering it is a transition rather
	/// than a switch. Zero switches at the boundary. Unused by global volumes.
	/// </summary>
	[Unit("m")]
	public float BlendDistance = 2.0f;

	/// <summary>Volumes with a higher priority are applied later and so win where several overlap.</summary>
	public float Priority;

	/// <summary>Scales the volume's influence, in 0..1.</summary>
	public float Weight = 1.0f;

	/// <summary>The settings the volume overrides. A volume without a profile does nothing.</summary>
	public AssetRef<RenderVolumeProfile> Profile;

	/// <summary>
	/// Gives a volume added in the editor the defaults above. The editor adds components as zeroed structs, which
	/// would leave a new volume disabled and weightless.
	/// </summary>
	public void ApplyDefaultValues(World world, Entity entity)
	{
		this = new RenderVolume();
	}
}
