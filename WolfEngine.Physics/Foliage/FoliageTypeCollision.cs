using System.Numerics;
using System.Runtime.CompilerServices;
using JoltPhysicsSharp;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// One collider of a foliage type's prefab, in the type's space: the prefab root at the origin, the same space its
/// renderers are flattened into. Primitive sizes already include the collider entity's scale.
/// </summary>
/// <param name="Position">The shape's centre in type space.</param>
/// <param name="Rotation">The shape's rotation in type space. A capsule stands along its local Y axis.</param>
/// <param name="MeshToType">For a mesh, from the mesh's vertices to type space.</param>
internal readonly record struct FoliageColliderPart(
	FoliageCollisionShapeKind Kind,
	Vector3 Position,
	Quaternion Rotation,
	Vector3 BoxHalfExtents,
	float Radius,
	float HalfHeight,
	Mesh? Mesh,
	Matrix4x4 MeshToType,
	uint Layer,
	uint CollidesWith);

/// <summary>
/// The colliders of a foliage type's prefab, read the way placing the prefab in a scene would resolve them. A type whose
/// prefab has no solid collider has no parts and gets no bodies. See docs/foliage.md.
/// </summary>
/// <remarks>
/// Only box, sphere, capsule and mesh colliders on enabled entities count. Sensors (triggers) are left out, since a
/// foliage instance has no entity for a sensor callback to name. Any rigidbody on the prefab is ignored: foliage is
/// always static.
/// </remarks>
internal sealed class FoliageTypeCollision
{
	private const float MinimumExtent = 0.001f;

	private static readonly ConditionalWeakTable<FoliageType, FoliageTypeCollision> Cache = new();
	private static readonly Lock CacheLock = new();

	private readonly Lock _meshShapeLock = new();
	private Shape?[]? _meshShapes;

	private FoliageTypeCollision(Prefab? prefab, FoliageColliderPart[] parts)
	{
		Prefab = prefab;
		Parts = parts;
		BoundingRadius = MeasureBoundingRadius(parts);
	}

	/// <summary>The prefab the parts were read from, which <see cref="Get"/> compares to notice a replaced prefab.</summary>
	public Prefab? Prefab { get; }

	public IReadOnlyList<FoliageColliderPart> Parts { get; }

	public bool HasCollision => Parts.Count > 0;

	/// <summary>Radius around the type's origin that contains every part, in type space.</summary>
	public float BoundingRadius { get; }

	/// <summary>The type's colliders, read once per prefab and cached with the type.</summary>
	public static FoliageTypeCollision Get(FoliageType type)
	{
		ArgumentNullException.ThrowIfNull(type);

		var prefab = type.Prefab.IsValid ? type.Prefab.Asset : null;
		lock (CacheLock)
		{
			if (Cache.TryGetValue(type, out var cached) && ReferenceEquals(cached.Prefab, prefab))
			{
				return cached;
			}

			var created = Create(prefab);
			Cache.AddOrUpdate(type, created);

			return created;
		}
	}

	/// <summary>Instantiates the prefab into a private world and reads its colliders.</summary>
	internal static FoliageTypeCollision Create(Prefab? prefab)
	{
		if (prefab is null)
		{
			return new FoliageTypeCollision(null, []);
		}

		var world = new World(WorldTag.Editor);
		prefab.Instantiate(world, Vector3.Zero, Quaternion.Identity);
		new TransformSystem().PreRender(0.0f, world);

		var parts = new List<FoliageColliderPart>();
		AddParts(world, world.View<BoxCollider>(), parts);
		AddParts(world, world.View<SphereCollider>(), parts);
		AddParts(world, world.View<CapsuleCollider>(), parts);
		AddParts(world, world.View<MeshCollider>(), parts);

		return new FoliageTypeCollision(prefab, parts.ToArray());
	}

	/// <summary>
	/// The mesh part's shape in type space, built on first use and shared by every instance, which scale it with a
	/// <see cref="ScaledShape"/>.
	/// </summary>
	public Shape GetMeshShape(int partIndex)
	{
		var part = Parts[partIndex];
		if (part.Kind != FoliageCollisionShapeKind.Mesh || part.Mesh is null)
		{
			throw new InvalidOperationException($"Foliage collider part {partIndex} is not a mesh.");
		}

		lock (_meshShapeLock)
		{
			_meshShapes ??= new Shape?[Parts.Count];
			if (_meshShapes[partIndex] is { } existing)
			{
				return existing;
			}

			var mesh = part.Mesh;
			var vertices = new Vector3[mesh.Vertices.Length];
			for (var i = 0; i < vertices.Length; i++)
			{
				var vertex = mesh.Vertices[i];
				vertices[i] = Vector3.Transform(new Vector3(vertex.X, vertex.Y, vertex.Z), part.MeshToType);
			}

			var triangleCount = mesh.Indices.Length / 3;
			var triangles = new IndexedTriangle[triangleCount];
			for (var i = 0; i < triangleCount; i++)
			{
				var baseIndex = i * 3;
				triangles[i] = new IndexedTriangle(
					mesh.Indices[baseIndex],
					mesh.Indices[baseIndex + 1],
					mesh.Indices[baseIndex + 2]);
			}

			using var settings = new MeshShapeSettings(vertices, triangles);
			settings.Sanitize();
			var shape = new MeshShape(settings);
			_meshShapes[partIndex] = shape;

			return shape;
		}
	}

	private static void AddParts<TCollider>(World world, View<TCollider> view, List<FoliageColliderPart> parts)
		where TCollider : struct, IEntityComponent
	{
		foreach (var entry in view)
		{
			var entity = entry.Entity;
			if (world.IsEnabled(entity) == false ||
			    IsSensor(world, entity) ||
			    world.TryGetWorldPoseAndScale(entity, out var position, out var rotation, out var scale) == false)
			{
				continue;
			}

			var filter = world.HasComponent<CollisionFilter>(entity)
				? world.GetComponent<CollisionFilter>(entity)
				: CollisionFilter.CreateDefault();
			var layer = Math.Min(filter.Layer, CollisionFilter.MaxLayer);
			rotation = rotation.LengthSquared() > 0.0f ? Quaternion.Normalize(rotation) : Quaternion.Identity;

			if (TryCreatePart(entry.First, position, rotation, scale, layer, filter.CollidesWith, out var part))
			{
				parts.Add(part);
			}
		}
	}

	private static bool TryCreatePart<TCollider>(
		TCollider collider,
		Vector3 position,
		Quaternion rotation,
		Vector3 scale,
		uint layer,
		uint collidesWith,
		out FoliageColliderPart part)
		where TCollider : struct, IEntityComponent
	{
		var absoluteScale = Vector3.Abs(scale);
		switch (collider)
		{
			case BoxCollider box:
			{
				var halfExtents = Vector3.Max(new Vector3(MinimumExtent), Vector3.Abs(box.HalfExtents) * absoluteScale);
				part = new FoliageColliderPart(
					FoliageCollisionShapeKind.Box,
					position + Vector3.Transform(box.Center * scale, rotation),
					rotation,
					halfExtents,
					0.0f,
					0.0f,
					null,
					Matrix4x4.Identity,
					layer,
					collidesWith);

				return true;
			}

			case SphereCollider sphere:
			{
				var radiusScale = MathF.Max(absoluteScale.X, MathF.Max(absoluteScale.Y, absoluteScale.Z));
				part = new FoliageColliderPart(
					FoliageCollisionShapeKind.Sphere,
					position + Vector3.Transform(sphere.Center * scale, rotation),
					rotation,
					Vector3.Zero,
					MathF.Max(MinimumExtent, MathF.Abs(sphere.Radius) * radiusScale),
					0.0f,
					null,
					Matrix4x4.Identity,
					layer,
					collidesWith);

				return true;
			}

			case CapsuleCollider capsule:
			{
				var radiusScale = MathF.Max(absoluteScale.X, absoluteScale.Z);
				part = new FoliageColliderPart(
					FoliageCollisionShapeKind.Capsule,
					position + Vector3.Transform(capsule.Center * scale, rotation),
					rotation,
					Vector3.Zero,
					MathF.Max(MinimumExtent, MathF.Abs(capsule.Radius) * radiusScale),
					MathF.Max(MinimumExtent, MathF.Abs(capsule.HalfHeight) * absoluteScale.Y),
					null,
					Matrix4x4.Identity,
					layer,
					collidesWith);

				return true;
			}

			case MeshCollider meshCollider:
			{
				if (meshCollider.TryValidate() == false ||
				    meshCollider.Mesh is not { } mesh ||
				    mesh.Indices.Length < 3)
				{
					part = default;

					return false;
				}

				var meshToType = Matrix4x4.CreateScale(scale) *
				                 Matrix4x4.CreateFromQuaternion(rotation) *
				                 Matrix4x4.CreateTranslation(position);
				part = new FoliageColliderPart(
					FoliageCollisionShapeKind.Mesh,
					position,
					rotation,
					Vector3.Zero,
					0.0f,
					0.0f,
					mesh,
					meshToType,
					layer,
					collidesWith);

				return true;
			}
		}

		part = default;

		return false;
	}

	private static bool IsSensor(World world, Entity entity)
	{
		return world.HasComponent<Rigidbody>(entity) && world.GetComponent<Rigidbody>(entity).IsSensor;
	}

	private static float MeasureBoundingRadius(IReadOnlyList<FoliageColliderPart> parts)
	{
		var radius = 0.0f;
		for (var i = 0; i < parts.Count; i++)
		{
			var part = parts[i];
			var partRadius = part.Kind switch
			{
				FoliageCollisionShapeKind.Box => part.Position.Length() + part.BoxHalfExtents.Length(),
				FoliageCollisionShapeKind.Sphere => part.Position.Length() + part.Radius,
				FoliageCollisionShapeKind.Capsule => part.Position.Length() + part.HalfHeight + part.Radius,
				FoliageCollisionShapeKind.Mesh => MeasureMeshRadius(part),
				_ => 0.0f
			};
			radius = MathF.Max(radius, partRadius);
		}

		return radius;
	}

	private static float MeasureMeshRadius(in FoliageColliderPart part)
	{
		var bounds = part.Mesh!.BoundingSphere;
		var center = Vector3.Transform(bounds.Center, part.MeshToType);
		var scale = MathF.Max(
			new Vector3(part.MeshToType.M11, part.MeshToType.M12, part.MeshToType.M13).Length(),
			MathF.Max(
				new Vector3(part.MeshToType.M21, part.MeshToType.M22, part.MeshToType.M23).Length(),
				new Vector3(part.MeshToType.M31, part.MeshToType.M32, part.MeshToType.M33).Length()));

		return center.Length() + bounds.Radius * scale;
	}
}
