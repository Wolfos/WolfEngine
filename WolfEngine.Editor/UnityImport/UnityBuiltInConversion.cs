using System.Globalization;
using System.Numerics;
using WolfEngine.Physics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UnityImport;

internal enum UnityColliderShape
{
	Box,
	Sphere,
	Capsule,
	Mesh
}

/// <summary>
/// The WolfEngine collider a Unity collider becomes, in the node's local space. A capsule along X or Z needs an entity
/// of its own turned by <see cref="Rotation"/> at <see cref="Center"/>, since WolfEngine capsules lie along Y.
/// </summary>
internal sealed class UnityColliderPlan
{
	public UnityColliderShape Shape { get; init; }
	public Vector3 Center { get; init; }
	public Vector3 HalfExtents { get; init; }
	public float Radius { get; init; }

	/// <summary>Half the length of the capsule's cylinder, without its caps.</summary>
	public float HalfHeight { get; init; }

	/// <summary>Key of the mesh in <see cref="UnitySceneExport.Meshes"/>, for a mesh collider.</summary>
	public string? MeshKey { get; init; }
	public Quaternion Rotation { get; init; } = Quaternion.Identity;
	public bool IsTrigger { get; init; }
	public IReadOnlyList<string> Approximations { get; init; } = [];

	/// <summary>Whether the collider needs an entity of its own, posed at <see cref="Center"/> and <see cref="Rotation"/>.</summary>
	public bool NeedsOwnPose => Rotation != Quaternion.Identity;

	public BoxCollider CreateBox()
	{
		var box = BoxCollider.CreateDefault();
		box.HalfExtents = HalfExtents;
		box.Center = NeedsOwnPose ? Vector3.Zero : Center;

		return box;
	}

	public SphereCollider CreateSphere()
	{
		var sphere = SphereCollider.CreateDefault();
		sphere.Radius = Radius;
		sphere.Center = NeedsOwnPose ? Vector3.Zero : Center;

		return sphere;
	}

	public CapsuleCollider CreateCapsule()
	{
		var capsule = CapsuleCollider.CreateDefault();
		capsule.Radius = Radius;
		capsule.HalfHeight = HalfHeight;
		capsule.Center = NeedsOwnPose ? Vector3.Zero : Center;

		return capsule;
	}
}

/// <summary>
/// Converts Unity colliders and rigidbodies to WolfEngine physics. WolfEngine holds one collider per entity and makes a
/// trigger a sensor body, so the caller puts a node's extra colliders on child entities.
/// </summary>
internal static class UnityPhysicsConversion
{
	/// <summary>
	/// Box, sphere and capsule carry over. A mesh collider stays a mesh on a static body; on a moving body, which
	/// WolfEngine's mesh colliders cannot be, it becomes the box of its mesh's bounds. Null for an unknown type.
	/// </summary>
	public static UnityColliderPlan? Describe(UnityColliderExport collider, UnityRigidbodyExport? body)
	{
		ArgumentNullException.ThrowIfNull(collider);

		var center = ToVector3(collider.Center, Vector3.Zero);
		switch (collider.Type)
		{
			case "Box":
				return new UnityColliderPlan
				{
					Shape = UnityColliderShape.Box,
					Center = center,
					HalfExtents = Vector3.Abs(ToVector3(collider.Size, Vector3.One)) * 0.5f,
					IsTrigger = collider.IsTrigger
				};

			case "Sphere":
				return new UnityColliderPlan
				{
					Shape = UnityColliderShape.Sphere,
					Center = center,
					Radius = MathF.Abs(collider.Radius),
					IsTrigger = collider.IsTrigger
				};

			case "Capsule":
				return DescribeCapsule(collider, center);

			case "Mesh":
				return DescribeMesh(collider, body);

			default:
				return null;
		}
	}

	/// <summary>Unity's height includes the caps; WolfEngine's half height is the cylinder's alone.</summary>
	private static UnityColliderPlan DescribeCapsule(UnityColliderExport collider, Vector3 center)
	{
		var radius = MathF.Abs(collider.Radius);
		var rotation = collider.Direction switch
		{
			0 => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI * 0.5f),
			2 => Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI * 0.5f),
			_ => Quaternion.Identity
		};

		return new UnityColliderPlan
		{
			Shape = UnityColliderShape.Capsule,
			Center = center,
			Radius = radius,
			HalfHeight = MathF.Max(0.0f, (MathF.Abs(collider.Height) * 0.5f) - radius),
			Rotation = rotation,
			IsTrigger = collider.IsTrigger
		};
	}

	private static UnityColliderPlan DescribeMesh(UnityColliderExport collider, UnityRigidbodyExport? body)
	{
		var hasMesh = string.IsNullOrEmpty(collider.Mesh) == false;
		if (body is null && hasMesh)
		{
			return new UnityColliderPlan
			{
				Shape = UnityColliderShape.Mesh,
				MeshKey = collider.Mesh,
				IsTrigger = collider.IsTrigger,
				Approximations = collider.Convex ? ["a convex mesh collider collides as its triangle mesh"] : []
			};
		}

		var bounds = collider.MeshBounds;
		var approximation = hasMesh
			? "a mesh collider on a moving body became the box of its mesh's bounds"
			: "a mesh collider without a mesh became a unit box";

		return new UnityColliderPlan
		{
			Shape = UnityColliderShape.Box,
			Center = bounds is null ? Vector3.Zero : ToVector3(bounds.Center, Vector3.Zero),
			HalfExtents = bounds is null ? new Vector3(0.5f) : Vector3.Abs(ToVector3(bounds.Size, Vector3.One)) * 0.5f,
			IsTrigger = collider.IsTrigger,
			Approximations = [approximation]
		};
	}

	/// <summary>
	/// The body of an entity holding a collider: Unity's rigidbody when there is one (kinematic or dynamic, its mass and
	/// whether gravity applies), a kinematic sensor for a trigger without one, so it reports what moves through it, and
	/// none for a solid collider without one, which WolfEngine makes static.
	/// </summary>
	public static Rigidbody? DescribeBody(UnityRigidbodyExport? body, UnityColliderPlan collider)
	{
		ArgumentNullException.ThrowIfNull(collider);

		if (body is null)
		{
			if (collider.IsTrigger == false)
			{
				return null;
			}

			var sensor = Rigidbody.CreateDefault();
			sensor.BodyType = collider.Shape == UnityColliderShape.Mesh ? RigidbodyBodyType.Static : RigidbodyBodyType.Kinematic;
			sensor.GravityFactor = 0.0f;
			sensor.IsSensor = true;

			return sensor;
		}

		var rigidbody = Rigidbody.CreateDefault();
		rigidbody.BodyType = body.IsKinematic ? RigidbodyBodyType.Kinematic : RigidbodyBodyType.Dynamic;
		rigidbody.Mass = body.Mass > 0.0f ? body.Mass : 1.0f;
		rigidbody.GravityFactor = body.UseGravity ? 1.0f : 0.0f;
		rigidbody.IsSensor = collider.IsTrigger;

		return rigidbody;
	}

	/// <summary>
	/// The filter of an entity on Unity layer <paramref name="layer"/>: that layer, colliding with the layers Unity's
	/// collision matrix lets it. Null where that is WolfEngine's default, layer 0 colliding with everything.
	/// </summary>
	public static CollisionFilter? DescribeFilter(int layer, UnityPhysicsLayersExport? physics)
	{
		var clamped = (uint)Math.Clamp(layer, 0, (int)CollisionFilter.MaxLayer);
		var mask = physics is not null && clamped < physics.LayerCollisionMasks.Count
			? unchecked((uint)physics.LayerCollisionMasks[(int)clamped])
			: CollisionFilter.DefaultLayerMask;
		if (clamped == CollisionFilter.DefaultLayer && mask == CollisionFilter.DefaultLayerMask)
		{
			return null;
		}

		return new CollisionFilter
		{
			Layer = clamped,
			CollidesWith = mask
		};
	}

	private static Vector3 ToVector3(float[]? values, Vector3 fallback)
	{
		return values is { Length: 3 } ? new Vector3(values[0], values[1], values[2]) : fallback;
	}
}

/// <summary>A Unity light as a WolfEngine point light, with what the conversion approximated.</summary>
/// <param name="LuminousIntensity">The candela of a point light emitting what the Unity light emits.</param>
public sealed record UnityLocalLightPlan(Light Light, float LuminousIntensity, IReadOnlyList<string> Approximations);

/// <summary>
/// Converts Unity's point, spot and area lights to WolfEngine point lights, the only local light WolfEngine has.
/// </summary>
/// <remarks>
/// <para>
/// HDRP keeps a punctual light's intensity in candela and an area light's in nits. Each becomes the candela of a point
/// light emitting the same flux: a spot's candela times its cone's share of the sphere, and a one-sided area light's
/// luminance times its area over four (its flux, π·L·A, spread over 4π).
/// </para>
/// <para>
/// WolfEngine lights are photometric, like HDRP's: a light's intensity times its falloff is the illuminance it gives a
/// surface facing it, and auto exposure meters the result in HDRP's EV100 (see docs/auto-exposure.md). The scale differs.
/// HDRP shows a scene at the exposure of its EV100, a sunny day at about <see cref="DaylightEv100"/>; WolfEngine scenes
/// are lit for an exposure of about one, EV100 0, with a sun of 1 to 4. Multiplying every light of a scene by
/// <see cref="GetIntensityScale"/> of the EV100 Unity shows it at, and lowering its exposure limits by as many stops,
/// keeps the image and brings the lights to WolfEngine's scale: <see cref="DaylightIntensityScale"/> makes a
/// 100,000 lux sun 3.
/// </para>
/// <para>
/// A point light falls off as (1 − d/range)², with no inverse square, so no intensity matches Unity's I/d² at every
/// distance. The conversion matches it at a quarter of the range, which is also where a least-squares fit in stops
/// over the range puts the match: from 15% of the range out the light is within about a stop of Unity's, a stop
/// brighter around half the range and darker close in, four stops at 5%. Rooms lit by such lights fall off more gently
/// than in Unity. <c>intensityScale</c> multiplies the result: the scene's <see cref="GetIntensityScale"/>, or one to keep
/// HDRP's values.
/// </para>
/// </remarks>
public static class UnityLightConversion
{
	/// <summary>Where along the range the converted light matches Unity's illuminance, as a share of the range.</summary>
	public const float ReferenceDistanceFraction = 0.25f;

	/// <summary>The EV100 HDRP shows a sunlit scene at: full sun on a bright surface, the "sunny 16" exposure.</summary>
	public const float DaylightEv100 = 15.0f;

	/// <summary>
	/// <see cref="GetIntensityScale"/> of <see cref="DaylightEv100"/>: the scale for a daylight scene, which puts a
	/// 106,000 lux sun at 3.2. The import's default for every light.
	/// </summary>
	public const float DaylightIntensityScale = 1.0f / 32768.0f;

	/// <summary>
	/// The factor that brings the photometric lights of a scene Unity shows at <paramref name="ev100"/> to WolfEngine's
	/// scale, where that scene shows at EV100 0: two to the minus <paramref name="ev100"/>. A scene at a fixed EV100 of 0,
	/// as a torch-lit dungeon, keeps HDRP's values.
	/// </summary>
	public static float GetIntensityScale(float ev100)
	{
		return MathF.Pow(2.0f, -ev100);
	}

	/// <summary>The range a converted directional light gets, which directional lights don't use.</summary>
	public const float DirectionalRange = 25.0f;

	/// <summary>
	/// A Unity directional light as a WolfEngine one: its lux times <paramref name="intensityScale"/>, fading out at the
	/// horizon. Its colour is taken as it is, times its colour temperature, as the directional lights of export format 1
	/// always were.
	/// </summary>
	public static Light DescribeDirectional(UnityLocalLightExport light, float intensityScale)
	{
		ArgumentNullException.ThrowIfNull(light);

		return new Light
		{
			Type = LightType.Directional,
			Intensity = light.Intensity * intensityScale,
			Range = DirectionalRange,
			Color = GetDirectionalColor(light.Color, light.UseColorTemperature, light.ColorTemperature),
			HorizonFade = true
		};
	}

	/// <summary>A directional light's colour: Unity's colour as it is, times its colour temperature when it uses one.</summary>
	public static ColorRGBA GetDirectionalColor(float[] unityColor, bool useColorTemperature, float colorTemperature)
	{
		ArgumentNullException.ThrowIfNull(unityColor);

		var color = UnitySpace.ToVector3(unityColor.Take(3).ToArray());
		if (useColorTemperature)
		{
			color *= UnitySpace.ColorTemperatureToLinear(colorTemperature);
		}

		return new ColorRGBA(color.X, color.Y, color.Z, 1.0f);
	}

	/// <returns>Null, with <paramref name="skipReason"/>, for a light WolfEngine has nothing like.</returns>
	public static UnityLocalLightPlan? Describe(UnityLocalLightExport light, float intensityScale, out string? skipReason)
	{
		ArgumentNullException.ThrowIfNull(light);

		skipReason = null;
		var approximations = new List<string>();
		float candela;
		switch (light.Type)
		{
			case "Point":
				candela = light.Intensity;
				break;

			case "Spot":
			case "Pyramid":
				var halfAngle = Math.Clamp(light.SpotAngle, 1.0f, 179.0f) * 0.5f * (MathF.PI / 180.0f);
				var coneShare = (1.0f - MathF.Cos(halfAngle)) * 0.5f;
				candela = light.Intensity * coneShare;
				approximations.Add($"{light.Type} light became a point light emitting the same light in every direction");
				break;

			case "Rectangle":
			case "Disc":
			case "Tube":
			case "Area":
				candela = light.Intensity * GetArea(light) * 0.25f;
				approximations.Add($"{light.Type} area light became a point light emitting the same light");
				break;

			case "Directional":
				skipReason = "directional lights take the import's directional scale; see DescribeDirectional";
				return null;

			default:
				skipReason = $"{light.Type} lights have no WolfEngine counterpart";
				return null;
		}

		if (string.Equals(light.IntensityUnit, "Candela", StringComparison.Ordinal) == false &&
		    string.Equals(light.IntensityUnit, "Nits", StringComparison.Ordinal) == false)
		{
			approximations.Add($"its intensity is in {light.IntensityUnit}, read as {(light.Type == "Point" ? "candela" : "its type's unit")}");
		}

		var range = MathF.Max(light.Range, 0.01f);
		var referenceDistance = range * ReferenceDistanceFraction;
		var falloff = 1.0f - ReferenceDistanceFraction;
		var intensity = intensityScale * candela / (referenceDistance * referenceDistance) / (falloff * falloff);
		var color = SrgbToLinear(light.Color);
		if (light.UseColorTemperature)
		{
			color *= UnitySpace.ColorTemperatureToLinear(light.ColorTemperature);
		}

		if (light.Shadows)
		{
			approximations.Add("WolfEngine point lights cast no shadows");
		}

		var converted = new Light
		{
			Type = LightType.Point,
			Intensity = intensity,
			Range = range,
			Color = new ColorRGBA(color.X, color.Y, color.Z, 1.0f)
		};

		return new UnityLocalLightPlan(converted, candela, approximations);
	}

	private static float GetArea(UnityLocalLightExport light)
	{
		var width = light.AreaSize.Length > 0 ? MathF.Abs(light.AreaSize[0]) : 1.0f;
		var height = light.AreaSize.Length > 1 ? MathF.Abs(light.AreaSize[1]) : 1.0f;

		return light.Type switch
		{
			"Disc" => MathF.PI * width * width,
			"Tube" => width * MathF.Max(height, 0.01f),
			_ => width * height
		};
	}

	private static Vector3 SrgbToLinear(float[] color)
	{
		return new Vector3(
			ChannelToLinear(color.Length > 0 ? color[0] : 1.0f),
			ChannelToLinear(color.Length > 1 ? color[1] : 1.0f),
			ChannelToLinear(color.Length > 2 ? color[2] : 1.0f));
	}

	private static float ChannelToLinear(float value)
	{
		return value <= 0.04045f
			? value / 12.92f
			: MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
	}
}

/// <summary>Converts HDRP local volumetric fog to WolfEngine fog volumes.</summary>
public static class UnityFogConversion
{
	/// <summary>
	/// Whether HDRP blends the volume by multiplying the fog already there (<c>Multiply</c>, <c>Min</c>) rather than
	/// adding its own. Such a volume's "mean free path" gives a factor, not a density: one over it multiplies the global
	/// fog's extinction inside the box, so a mean free path of 5 thins it to a fifth.
	/// </summary>
	public static bool ScalesExistingFog(UnityFogVolumeExport fog)
	{
		ArgumentNullException.ThrowIfNull(fog);

		return string.Equals(fog.BlendingMode, "Multiply", StringComparison.Ordinal) ||
		       string.Equals(fog.BlendingMode, "Min", StringComparison.Ordinal);
	}

	/// <summary>
	/// The factor a <see cref="ScalesExistingFog"/> volume multiplies the fog's extinction by: one over its mean free path.
	/// </summary>
	public static float GetDensityFactor(UnityFogVolumeExport fog)
	{
		ArgumentNullException.ThrowIfNull(fog);

		return 1.0f / MathF.Max(fog.MeanFreePath, 0.01f);
	}

	/// <summary>
	/// The box and albedo carry over and the extinction is one over HDRP's mean free path. HDRP fades each face by its
	/// own fraction of the size; WolfEngine fades every face by one distance, the mean of those. A density mask, a
	/// distance fade and an <c>Overwrite</c> or <c>Max</c> blending mode are reported, not converted.
	/// </summary>
	/// <returns>
	/// Null for a volume that scales the fog already there (<see cref="ScalesExistingFog"/>): WolfEngine fog volumes only
	/// add fog, and adding one over the mean free path would fill the box with fog instead of thinning it. The reason is
	/// added to <paramref name="approximations"/>.
	/// </returns>
	public static FogVolume? Convert(UnityFogVolumeExport fog, ICollection<string> approximations)
	{
		ArgumentNullException.ThrowIfNull(fog);
		ArgumentNullException.ThrowIfNull(approximations);

		if (ScalesExistingFog(fog))
		{
			var factor = GetDensityFactor(fog).ToString("0.###", CultureInfo.InvariantCulture);
			approximations.Add($"it blends as {fog.BlendingMode}, multiplying the fog inside it by {factor}; " +
				"WolfEngine fog volumes only add fog, so it is left out");
			return null;
		}

		var size = Vector3.Abs(new Vector3(At(fog.Size, 0, 1.0f), At(fog.Size, 1, 1.0f), At(fog.Size, 2, 1.0f)));
		var fades = new float[6];
		for (var axis = 0; axis < 3; axis++)
		{
			var extent = axis == 0 ? size.X : axis == 1 ? size.Y : size.Z;
			fades[axis * 2] = Math.Clamp(At(fog.PositiveFade, axis, 0.0f), 0.0f, 1.0f) * extent;
			fades[(axis * 2) + 1] = Math.Clamp(At(fog.NegativeFade, axis, 0.0f), 0.0f, 1.0f) * extent;
		}

		var blend = fades.Average();
		if (fades.Max() - fades.Min() > 0.01f)
		{
			approximations.Add($"its faces fade over {fades.Min():0.##} to {fades.Max():0.##} m; every face fades over {blend:0.##} m");
		}

		if (fog.HasMask)
		{
			approximations.Add("its density mask is not converted");
		}

		if (fog.DistanceFadeEnd > 0.0f)
		{
			approximations.Add("its fade with camera distance is not converted");
		}

		if (fog.BlendingMode is not null && string.Equals(fog.BlendingMode, "Additive", StringComparison.Ordinal) == false)
		{
			approximations.Add($"it blends as {fog.BlendingMode}; it adds its fog, as WolfEngine fog volumes do");
		}

		return new FogVolume
		{
			Enabled = fog.Enabled,
			Shape = FogVolumeShape.Box,
			Size = size,
			Extinction = 1.0f / MathF.Max(fog.MeanFreePath, 0.01f),
			Albedo = new Vector3(At(fog.Albedo, 0, 1.0f), At(fog.Albedo, 1, 1.0f), At(fog.Albedo, 2, 1.0f)),
			Anisotropy = fog.Anisotropy,
			BlendDistance = blend
		};
	}

	private static float At(float[] values, int index, float fallback)
	{
		return index < values.Length ? values[index] : fallback;
	}
}
