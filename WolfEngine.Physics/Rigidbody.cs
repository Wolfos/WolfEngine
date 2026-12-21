using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

public enum RigidbodyBodyType
{
	Static,
	Kinematic,
	Dynamic
}

/// <summary>How a dynamic body is drawn between fixed physics steps.</summary>
public enum RigidbodySmoothing
{
	/// <summary>Drawn at its latest fixed-step pose.</summary>
	None,

	/// <summary>Blends the last two fixed-step poses.</summary>
	Blend,

	/// <summary>Advances the latest pose using its velocity.</summary>
	Predict
}

public struct Rigidbody : IEntityComponent, IPhysicsSyncedComponent
{
	public RigidbodyBodyType BodyType;
	[Unit("kg")]
	public float Mass;
	[NotSerialized]
	[Unit("m/s")]
	public Vector3 LinearVelocity;
	[NotSerialized]
	[Unit("rad/s")]
	public Vector3 AngularVelocity;
	public float GravityFactor;
	public bool StartActivated;
	public bool AllowSleeping;
	public bool UseManifoldReduction;
	public bool IsSensor;
	public RigidbodySmoothing Smoothing;
	[NotSerialized]
	[HideFromEditor]
	internal bool PhysicsCacheValid;
	[NotSerialized]
	[HideFromEditor]
	internal RigidbodyBodyType CachedBodyType;
	[NotSerialized]
	[HideFromEditor]
	internal float CachedMass;
	[NotSerialized]
	[HideFromEditor]
	internal Vector3 CachedLinearVelocity;
	[NotSerialized]
	[HideFromEditor]
	internal Vector3 CachedAngularVelocity;
	[NotSerialized]
	[HideFromEditor]
	internal float CachedGravityFactor;
	[NotSerialized]
	[HideFromEditor]
	internal bool CachedStartActivated;
	[NotSerialized]
	[HideFromEditor]
	internal bool CachedAllowSleeping;
	[NotSerialized]
	[HideFromEditor]
	internal bool CachedUseManifoldReduction;
	[NotSerialized]
	[HideFromEditor]
	internal bool CachedIsSensor;
	
	public void ApplyDefaultValues(World world, Entity entity)
	{
		BodyType = RigidbodyBodyType.Dynamic;
		Mass = 1.0f;
		LinearVelocity = Vector3.Zero;
		AngularVelocity = Vector3.Zero;
		GravityFactor = 1.0f;
		StartActivated = true;
		AllowSleeping = true;
		UseManifoldReduction = false;
		IsSensor = false;
		Smoothing = RigidbodySmoothing.None;
		PhysicsCacheValid = false;
	}

	public static Rigidbody CreateDefault()
	{
		var rb = new Rigidbody();
		rb.ApplyDefaultValues(null!, new Entity());
		return rb;
	}

	bool IPhysicsSyncedComponent.DiffersFromPhysics()
	{
		return PhysicsCacheValid == false ||
		       CachedBodyType != BodyType ||
		       MathF.Abs(CachedMass - Mass) > 0.0001f ||
		       CachedLinearVelocity != LinearVelocity ||
		       CachedAngularVelocity != AngularVelocity ||
		       MathF.Abs(CachedGravityFactor - GravityFactor) > 0.0001f ||
		       CachedStartActivated != StartActivated ||
		       CachedAllowSleeping != AllowSleeping ||
		       CachedUseManifoldReduction != UseManifoldReduction ||
		       CachedIsSensor != IsSensor;
	}
}
