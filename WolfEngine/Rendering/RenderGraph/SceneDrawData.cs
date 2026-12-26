using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Rendering;

/// <summary>
/// Holds the scene data (camera and draw commands) needed for rendering a frame.
/// </summary>
internal sealed class SceneDrawData
{
	public SceneDrawData(
		Matrix4x4 viewMatrix,
		Matrix4x4 viewProjection,
		Matrix4x4 unjitteredProjection,
		Matrix4x4 unjitteredViewProjection,
		Matrix4x4 previousProjection,
		Matrix4x4 previousViewProjection,
		Matrix4x4 inverseProjection,
		Matrix4x4 inverseViewProjection,
		Vector3 cameraOrigin,
		Vector3 previousCameraOrigin,
		Int2 sceneFramebufferSize,
		float nearPlane,
		float farPlane,
		Vector2 jitterPixels,
		Vector2 previousJitterPixels,
		Vector2 jitterNdc,
		bool resetHistory,
		IReadOnlyList<LightPacket> lights,
		IReadOnlyList<DecalProjectorPacket> decals,
		IReadOnlyList<FogVolumePacket> fogVolumes,
		IReadOnlyList<OutlinePacket> outlines)
	{
		ViewMatrix = viewMatrix;
		ViewProjection = viewProjection;
		UnjitteredProjection = unjitteredProjection;
		UnjitteredViewProjection = unjitteredViewProjection;
		PreviousProjection = previousProjection;
		PreviousViewProjection = previousViewProjection;
		InverseProjection = inverseProjection;
		InverseViewProjection = inverseViewProjection;
		CameraOrigin = cameraOrigin;
		PreviousCameraOrigin = previousCameraOrigin;
		SceneFramebufferSize = sceneFramebufferSize;
		NearPlane = nearPlane;
		FarPlane = farPlane;
		JitterPixels = jitterPixels;
		PreviousJitterPixels = previousJitterPixels;
		JitterNdc = jitterNdc;
		ResetHistory = resetHistory;
		Lights = lights ?? throw new ArgumentNullException(nameof(lights));
		Decals = decals ?? throw new ArgumentNullException(nameof(decals));
		FogVolumes = fogVolumes ?? throw new ArgumentNullException(nameof(fogVolumes));
		Outlines = outlines ?? throw new ArgumentNullException(nameof(outlines));
	}

	public Matrix4x4 ViewMatrix { get; }

	public Matrix4x4 ViewProjection { get; }

	public Matrix4x4 UnjitteredProjection { get; }

	public Matrix4x4 UnjitteredViewProjection { get; }

	public Matrix4x4 PreviousProjection { get; }

	public Matrix4x4 PreviousViewProjection { get; }

	public Matrix4x4 InverseProjection { get; }

	public Matrix4x4 InverseViewProjection { get; }
	
	public Vector3 CameraOrigin { get; }

	public Vector3 PreviousCameraOrigin { get; }

	public Int2 SceneFramebufferSize { get; }

	public float NearPlane { get; }

	public float FarPlane { get; }

	public Vector2 JitterPixels { get; }

	public Vector2 PreviousJitterPixels { get; }

	public Vector2 JitterNdc { get; }

	public bool ResetHistory { get; }

	/// <summary>
	/// LOD bias for scene material textures. Non-zero only when a temporal upscaler reconstructs detail
	/// beyond what the render resolution's own mips would show.
	/// </summary>
	public float MaterialMipBias { get; init; }

	/// <summary>How this view's sky dims and tints its directional lights.</summary>
	public SunLightAttenuation SunLightAttenuation { get; init; }

	/// <summary>This frame's wind, from <see cref="WindConfig"/>.</summary>
	public WindFrameState Wind { get; init; } = WindFrameState.Calm;

	/// <summary>The wind the view rendered with last frame, for motion vectors; equal to <see cref="Wind"/> after a reset.</summary>
	public WindFrameState PreviousWind { get; init; } = WindFrameState.Calm;

	/// <summary>The frame's water, or null when its worlds have none. See docs/water.md.</summary>
	public WaterFrame? Water { get; init; }

	/// <summary>The clock water animates by, in seconds. It is the wind's, so both move together.</summary>
	public float WaterTimeSeconds { get; init; }

	public IReadOnlyList<LightPacket> Lights { get; }

	/// <summary>
	/// The direction toward the sun, the first directional light, and one; zero without a sun. Lighting passes give
	/// directional lights in this order, so it is their first one.
	/// </summary>
	public Vector4 GetSunDirection()
	{
		for (var i = 0; i < Lights.Count; i++)
		{
			if (Lights[i].Light.Type == LightType.Directional)
			{
				return new Vector4(-Vector3.Normalize(GetDirectionalLightForward(Lights[i])), 1.0f);
			}
		}

		return Vector4.Zero;
	}

	/// <summary>The direction a directional light shines in, not normalised; straight down if its transform has none.</summary>
	public static Vector3 GetDirectionalLightForward(in LightPacket light)
	{
		var forward = Vector3.TransformNormal(Vector3.UnitZ, light.Transform);

		return forward == Vector3.Zero
			? new Vector3(0.0f, -1.0f, 0.0f)
			: forward;
	}

	public IReadOnlyList<DecalProjectorPacket> Decals { get; }
	public IReadOnlyList<FogVolumePacket> FogVolumes { get; }

	/// <summary>Meshes to outline, in absolute world space.</summary>
	public IReadOnlyList<OutlinePacket> Outlines { get; }
}

internal readonly struct LightPacket
{
	public LightPacket(Light light, Matrix4x4 transform)
	{
		Light = light;
		Transform = transform;
	}

	public Light Light { get; }

	public Matrix4x4 Transform { get; }
}
