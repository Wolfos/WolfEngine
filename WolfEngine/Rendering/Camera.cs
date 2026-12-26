using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine;

[DefaultIcon("camera")]
public struct Camera: IEntityComponent, IJsonOnDeserialized
{
	public const float DefaultNearPlane = 0.03f;
	public const float DefaultFarPlane = 10000.0f;
	private const float DefaultFov = 70.0f;

	[JsonIgnore]
	internal Matrix4x4 Perspective { get; private set; }
	public Int2 ScreenResolution;
	[Unit("°")]
	public float Fov;
	[Unit("m")]
	public float NearPlane;
	[Unit("m")]
	public float FarPlane;

	public void SetPerspective(float fov)
	{
		if (fov < 1)
		{
			return;
		}
		
		Fov = fov;
		NearPlane = EffectiveNearPlane;
		FarPlane = EffectiveFarPlane;

		ScreenResolution = new Int2(
			Math.Max(ScreenResolution.X, 1),
			Math.Max(ScreenResolution.Y, 1));

		Perspective = GetPerspective(ScreenResolution);
	}

	/// <summary>The near plane in use: <see cref="NearPlane"/>, or the default when it is not set.</summary>
	internal readonly float EffectiveNearPlane => NearPlane > 0.0f ? NearPlane : DefaultNearPlane;

	/// <summary>The far plane in use: <see cref="FarPlane"/>, or the default when it is not beyond the near plane.</summary>
	internal readonly float EffectiveFarPlane => FarPlane > EffectiveNearPlane ? FarPlane : DefaultFarPlane;

	/// <summary>The vertical field of view in use, in degrees.</summary>
	internal readonly float EffectiveFov => Fov < 1.0f ? DefaultFov : Fov;

	public Matrix4x4 GetPerspective(Int2 targetSize)
	{
		return Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(
			float.DegreesToRadians(EffectiveFov),
			GetAspect(targetSize),
			EffectiveNearPlane,
			EffectiveFarPlane);
	}

	/// <summary>
	/// The projection the renderer draws this camera with, which writes <see cref="SceneDepth"/>'s reversed depth.
	/// <see cref="GetPerspective"/> covers the same view with depth 0 at the near plane, for camera maths on the CPU.
	/// </summary>
	internal readonly Matrix4x4 GetRenderProjection(Int2 targetSize)
	{
		return SceneDepth.CreatePerspective(
			float.DegreesToRadians(EffectiveFov),
			GetAspect(targetSize),
			EffectiveNearPlane,
			EffectiveFarPlane);
	}

	private static float GetAspect(Int2 targetSize)
	{
		return Math.Max(targetSize.X, 1) / (float)Math.Max(targetSize.Y, 1);
	}

	/// <summary>
	/// Builds a world-space ray from normalized viewport coordinates using this camera's current projection
	/// settings and world transform. Coordinates use a top-left origin and extrapolate outside 0..1.
	/// </summary>
	/// <remarks>Returns an invalid default ray when the camera, transform, or viewport point is invalid.</remarks>
	public Ray ViewportPointToRay(Vector2 viewportPoint, in WorldTransform cameraWorldTransform)
	{
		TryViewportPointToRay(viewportPoint, cameraWorldTransform, out var ray);
		return ray;
	}

	/// <summary>Tries to build a ray from this camera's current projection settings and world transform.</summary>
	public bool TryViewportPointToRay(
		Vector2 viewportPoint,
		in WorldTransform cameraWorldTransform,
		out Ray ray)
	{
		ray = default;
		if (TryGetViewProjection(cameraWorldTransform.LocalToWorld, out var viewProjection) == false)
		{
			return false;
		}

		return viewProjection.TryViewportPointToRay(viewportPoint, out ray);
	}

	/// <summary>
	/// Projects a world-space point to normalized viewport coordinates using this camera's current projection
	/// settings, the inverse of <see cref="TryViewportPointToRay"/>. Coordinates use a top-left origin and
	/// extrapolate outside 0..1 for points off the edge of the view.
	/// </summary>
	/// <remarks>Returns false when the camera or transform is invalid, or the point is behind the camera.</remarks>
	public bool TryWorldPointToViewport(
		Vector3 worldPoint,
		in Matrix4x4 cameraLocalToWorld,
		out Vector2 viewportPoint)
	{
		viewportPoint = default;
		if (TryGetViewProjection(cameraLocalToWorld, out var viewProjection) == false)
		{
			return false;
		}

		return viewProjection.TryWorldPointToViewport(worldPoint, out viewportPoint);
	}

	/// <summary>Builds the projection snapshot for this camera at <paramref name="cameraLocalToWorld"/>.</summary>
	public bool TryGetViewProjection(in Matrix4x4 cameraLocalToWorld, out ViewProjection viewProjection)
	{
		viewProjection = default;
		if (ScreenResolution.X <= 0 || ScreenResolution.Y <= 0 ||
		    float.IsFinite(Fov) == false || float.IsFinite(NearPlane) == false || float.IsFinite(FarPlane) == false ||
		    Matrix4x4.Invert(cameraLocalToWorld, out var view) == false)
		{
			return false;
		}

		var fovRadians = float.DegreesToRadians(EffectiveFov);
		if (EffectiveFov >= 180.0f ||
		    fovRadians >= MathF.PI ||
		    EffectiveFarPlane <= EffectiveNearPlane)
		{
			return false;
		}

		return ViewProjection.TryCreate(view, GetPerspective(ScreenResolution), out viewProjection);
	}

	public void OnDeserialized()
	{
		ScreenResolution = new Int2(
			Math.Max(ScreenResolution.X, 1),
			Math.Max(ScreenResolution.Y, 1));
		SetPerspective(Fov > 0.0f ? Fov : DefaultFov);
	}
	
	public void ApplyDefaultValues(World world, Entity entity)
	{
		Fov = DefaultFov;
		NearPlane = DefaultNearPlane;
		FarPlane = DefaultFarPlane;
	}
}
