using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Physics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// What one Unity import shares between its prefabs and its scene: the export, where assets go, the caches of assets
/// already written, the game's converters and the counts the report gives.
/// </summary>
internal sealed class UnityImportSession(
	UnitySceneExport export,
	string unityProjectPath,
	string targetFolder,
	ICollection<string> warnings,
	UnityComponentConverters? converters,
	float localLightIntensityScale,
	float directionalLightIntensityScale = UnityLightConversion.DaylightIntensityScale)
{
	private readonly HashSet<string> _reservedNames = new(StringComparer.OrdinalIgnoreCase);

	public UnitySceneExport Export { get; } = export;
	public string UnityProjectPath { get; } = unityProjectPath;
	public string TargetFolder { get; } = targetFolder;
	public ICollection<string> Warnings { get; } = warnings;
	public UnityComponentConverters? Converters { get; } = converters;
	public float LocalLightIntensityScale { get; } = localLightIntensityScale;

	/// <summary>The scale for directional lights, the import's <c>LightIntensityScale</c>.</summary>
	public float DirectionalLightIntensityScale { get; } = directionalLightIntensityScale;
	public Dictionary<string, List<Guid?>> Meshes { get; } = new(StringComparer.Ordinal);
	public Dictionary<string, Guid> Materials { get; } = new(StringComparer.Ordinal);
	public Dictionary<string, Guid> Textures { get; } = new(StringComparer.Ordinal);

	/// <summary>The lowest alpha in each Unity texture read so far, by Unity path; null when it can't be read.</summary>
	public Dictionary<string, byte?> TextureMinimumAlpha { get; } = new(StringComparer.Ordinal);
	public Dictionary<string, IReadOnlyList<string>> MaterialApproximations { get; } = new(StringComparer.Ordinal);

	/// <summary>Prefabs converted so far, by Unity path, which asset references to prefabs resolve to.</summary>
	public Dictionary<string, UnityConvertedPrefab> ConvertedPrefabs { get; } = new(StringComparer.Ordinal);

	/// <summary>What converting components approximated, per kind, counted per conversion.</summary>
	public Dictionary<string, int> Approximations { get; } = new(StringComparer.Ordinal);

	/// <summary>The role of the prefab being converted.</summary>
	public UnityPrefabRole Role { get; set; }

	public void Approximate(string what)
	{
		Approximations[what] = Approximations.GetValueOrDefault(what) + 1;
	}

	/// <summary>
	/// Returns <paramref name="name"/>, or it with a number when this import already wrote an asset of that kind under
	/// the same name, as two Unity materials from different folders can share one.
	/// </summary>
	public string ReserveName(string kind, string name)
	{
		var candidate = name;
		var index = 2;
		while (_reservedNames.Add($"{kind}:{candidate}") == false)
		{
			candidate = $"{name} {index}";
			index++;
		}

		return candidate;
	}
}

/// <summary>A component of a node that was put on an entity other than the node's own, such as a second collider.</summary>
/// <param name="Type">The Unity component's full type name.</param>
/// <param name="Index">Its index among the node's components of that type.</param>
internal readonly record struct UnityComponentSlot(string NodeId, string Type, int Index);

/// <summary>The entities a prefab's or a scene's nodes became, by node id, which <c>{sceneObject}</c> references resolve to.</summary>
internal sealed class UnityNodeEntityMap
{
	private readonly Dictionary<string, Entity> _nodes = new(StringComparer.Ordinal);
	private readonly Dictionary<UnityComponentSlot, Entity> _components = new();

	public IReadOnlyDictionary<UnityComponentSlot, Entity> ComponentEntities => _components;

	/// <summary>Each mapped entity's node id, which <see cref="UnityImportIds.AssignEntityIds"/> derives its id from.</summary>
	public Dictionary<Entity, string> GetNodeKeys()
	{
		var keys = new Dictionary<Entity, string>();
		foreach (var (nodeId, entity) in _nodes)
		{
			keys.TryAdd(entity, nodeId);
		}

		return keys;
	}

	public void AddNode(string? nodeId, Entity entity)
	{
		if (string.IsNullOrEmpty(nodeId)) return;

		_nodes[nodeId] = entity;
	}

	public void AddComponent(UnityComponentSlot slot, Entity entity)
	{
		_components[slot] = entity;
	}

	public bool TryGetNode(string? nodeId, out Entity entity)
	{
		entity = default;

		return string.IsNullOrEmpty(nodeId) == false && _nodes.TryGetValue(nodeId, out entity);
	}

	/// <summary>The entity holding the referenced component when it was put on one of its own, else its node's.</summary>
	public bool TryResolve(UnitySceneObjectReference reference, out Entity entity)
	{
		if (reference.NodeId is not null &&
		    reference.Type is not null &&
		    _components.TryGetValue(new UnityComponentSlot(reference.NodeId, reference.Type, Math.Max(reference.ComponentIndex, 0)), out entity))
		{
			return true;
		}

		return TryGetNode(reference.NodeId, out entity);
	}

	/// <summary>The entity holding the component in <paramref name="slot"/>: one of its own, or its node's <paramref name="nodeEntity"/>.</summary>
	public Entity GetHolder(UnityComponentSlot slot, Entity nodeEntity)
	{
		return _components.GetValueOrDefault(slot, nodeEntity);
	}
}

/// <summary>
/// Converts the components on one node: colliders, the rigidbody, a light and a fog volume built in, and game
/// components through the session's converters.
/// </summary>
internal sealed class UnityNodeComponentConversion(Func<UnityImportSession, string, IReadOnlyList<Guid?>> getMeshes)
{
	/// <summary>The Unity type name of an exported collider type, as a <c>{sceneObject}</c> reference names it.</summary>
	public static string ColliderTypeName(string type)
	{
		return $"UnityEngine.{type}Collider";
	}

	/// <summary>
	/// Adds the built-in components of a node created here, a prefab node or a scene object: every collider (the first
	/// enabled solid one, else the first enabled one, else the first, on the node's entity and the others on child
	/// entities), the body, the collision filter, the light and a fog volume. A collider or light disabled in Unity is
	/// added disabled, so physics and lighting skip it until something switches it on.
	/// </summary>
	public void AddBuiltIns(UnityImportSession session, World world, Entity entity, UnityNodeExport node, UnityNodeEntityMap map)
	{
		var colliders = node.Colliders;
		var primary = GetPrimaryCollider(colliders);
		var typeIndices = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var i = 0; i < colliders.Count; i++)
		{
			var collider = colliders[i];
			var typeIndex = typeIndices.GetValueOrDefault(collider.Type);
			typeIndices[collider.Type] = typeIndex + 1;
			AddCollider(session, world, entity, node, collider, i == primary, map, new UnityComponentSlot(node.Id ?? string.Empty, ColliderTypeName(collider.Type), typeIndex));
		}

		if (node.Light is { } light)
		{
			AddLight(session, world, entity, node, light);
		}

		if (node.FogVolume is { } fog)
		{
			AddFogVolume(session, world, entity, fog);
		}
	}

	/// <summary>
	/// Applies to a placed prefab instance's entity what the instance overrides or adds of the built-in components,
	/// over what the prefab's conversion gave it. Overrides to colliders other than the one on the node's own entity are
	/// reported, not applied, since an instance cannot drop the child entities its prefab gave it.
	/// </summary>
	public void ApplyInstanceBuiltIns(
		UnityImportSession session,
		World world,
		Entity entity,
		UnityPrefabInstanceNodeExport node,
		UnityPrefabNodeExport prefabNode,
		UnityNodeEntityMap map)
	{
		var colliders = node.Colliders;
		var collidersChanged = colliders.Any(collider => collider.Overridden || collider.Added) ||
		                       node.Rigidbody is { Overridden: true } or { Added: true };
		if (collidersChanged && prefabNode.Colliders.Count == 0)
		{
			var fresh = new UnityPrefabInstanceNodeExport
			{
				Id = node.Id,
				Name = node.Name,
				Layer = node.Layer,
				Colliders = colliders,
				Rigidbody = node.Rigidbody
			};
			AddBuiltIns(session, world, entity, fresh, map);
		}
		else if (collidersChanged)
		{
			var primary = GetPrimaryCollider(colliders);
			for (var i = 0; i < colliders.Count; i++)
			{
				var changed = colliders[i].Overridden || colliders[i].Added;
				if (i == primary && (changed || node.Rigidbody is { Overridden: true }))
				{
					ReplacePrimaryCollider(session, world, entity, node, colliders[i]);
				}
				else if (changed)
				{
					session.Approximate("instance overrides to a node's second and later colliders are not applied");
				}
			}
		}

		ApplyLayerOverrides(session, world, entity, node, prefabNode, map);

		if (node.Light is { } light && (light.Overridden || light.Added))
		{
			AddLight(session, world, entity, node, light);
		}

		if (node.FogVolume is { } fog && (fog.Overridden || fog.Added))
		{
			AddFogVolume(session, world, entity, fog);
		}

		foreach (var removed in node.RemovedComponents)
		{
			session.Approximate($"components removed from a prefab instance are kept: {removed}");
		}
	}

	/// <summary>
	/// Moves an instance's colliders to its layer where that isn't its prefab's. The layer is the GameObject's, so Unity
	/// doesn't count a collider as overridden when only the layer is.
	/// </summary>
	private static void ApplyLayerOverrides(
		UnityImportSession session,
		World world,
		Entity entity,
		UnityPrefabInstanceNodeExport node,
		UnityPrefabNodeExport prefabNode,
		UnityNodeEntityMap map)
	{
		var typeIndices = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var i = 0; i < node.Colliders.Count && i < prefabNode.Colliders.Count; i++)
		{
			var collider = node.Colliders[i];
			var typeIndex = typeIndices.GetValueOrDefault(collider.Type);
			typeIndices[collider.Type] = typeIndex + 1;
			if (collider.Added || collider.Layer == prefabNode.Colliders[i].Layer)
			{
				continue;
			}

			var slot = new UnityComponentSlot(node.Id ?? string.Empty, ColliderTypeName(collider.Type), typeIndex);
			var holder = map.GetHolder(slot, entity);
			if (HasCollider(world, holder) == false)
			{
				continue;
			}

			// Layer 0 needs no filter of its own, but it has to replace the prefab's.
			world.AddComponent(
				holder,
				UnityPhysicsConversion.DescribeFilter(collider.Layer, session.Export.Physics) ?? CollisionFilter.CreateDefault());
		}
	}

	private static bool HasCollider(World world, Entity entity)
	{
		return world.HasComponent<BoxCollider>(entity) ||
		       world.HasComponent<SphereCollider>(entity) ||
		       world.HasComponent<CapsuleCollider>(entity) ||
		       world.HasComponent<MeshCollider>(entity);
	}

	/// <summary>
	/// Runs the registered converter of each of the node's game components that <paramref name="include"/> accepts.
	/// A converter that throws is reported and the rest go on.
	/// </summary>
	public static void RunConverters(
		UnityImportSession session,
		World world,
		Entity entity,
		UnityNodeExport node,
		UnityComponentSite site,
		IUnityReferenceResolver resolver,
		Func<UnityGameComponentExport, bool> include)
	{
		if (session.Converters is not { } converters) return;

		foreach (var component in node.Components)
		{
			if (include(component) == false || converters.TryGet(component.Type, out var converter) == false)
			{
				continue;
			}

			var context = new UnityComponentConversionContext(component, node, site, world, entity, resolver, session.Warnings);
			try
			{
				converter.Convert(context);
			}
			catch (Exception exception)
			{
				session.Warnings.Add($"Converting {component.Type} on '{node.Name}' ({node.Id}) failed: {exception.Message}");
			}
		}
	}

	/// <summary>
	/// Enables each entity as Unity's activeInHierarchy would: when it and every node above it is active. Entities that
	/// are not nodes themselves, such as a renderer's submesh or a second collider, follow their parent.
	/// </summary>
	public static void ApplyActiveStates(World world, IReadOnlyDictionary<Entity, bool> nodeActive, IEnumerable<Entity> entities)
	{
		var cache = new Dictionary<Entity, bool>();
		foreach (var entity in entities)
		{
			var active = IsActiveInHierarchy(world, entity, nodeActive, cache);
			if (world.IsEnabled(entity) != active)
			{
				world.SetEnabled(entity, active);
			}
		}
	}

	private static bool IsActiveInHierarchy(World world, Entity entity, IReadOnlyDictionary<Entity, bool> nodeActive, Dictionary<Entity, bool> cache)
	{
		if (cache.TryGetValue(entity, out var known)) return known;

		var active = nodeActive.GetValueOrDefault(entity, true);
		if (active && world.HasComponent<Parent>(entity))
		{
			var parent = world.GetComponent<Parent>(entity).Value;
			active = parent.IsValid == false || world.IsAlive(parent) == false || IsActiveInHierarchy(world, parent, nodeActive, cache);
		}

		cache[entity] = active;

		return active;
	}

	/// <summary>Every entity at and below <paramref name="root"/>.</summary>
	public static void CollectSubtree(World world, Entity root, List<Entity> entities)
	{
		entities.Add(root);
		if (world.HasComponent<Children>(root) == false) return;

		var child = world.GetComponent<Children>(root).First;
		while (child.IsValid && world.IsAlive(child))
		{
			CollectSubtree(world, child, entities);
			child = world.HasComponent<Sibling>(child) ? world.GetComponent<Sibling>(child).Next : default;
		}
	}

	/// <summary>
	/// The collider on the node's own entity: its first enabled solid one, else its first enabled one, else its first.
	/// </summary>
	private static int GetPrimaryCollider(IReadOnlyList<UnityColliderExport> colliders)
	{
		if (colliders.Count == 0)
		{
			return -1;
		}

		var firstEnabled = -1;
		for (var i = 0; i < colliders.Count; i++)
		{
			if (colliders[i].Enabled == false)
			{
				continue;
			}

			if (colliders[i].IsTrigger == false)
			{
				return i;
			}

			if (firstEnabled < 0)
			{
				firstEnabled = i;
			}
		}

		return firstEnabled >= 0 ? firstEnabled : 0;
	}

	private void AddCollider(
		UnityImportSession session,
		World world,
		Entity entity,
		UnityNodeExport node,
		UnityColliderExport collider,
		bool isPrimary,
		UnityNodeEntityMap map,
		UnityComponentSlot slot)
	{
		var plan = UnityPhysicsConversion.Describe(collider, node.Rigidbody);
		if (plan is null)
		{
			session.Warnings.Add($"Collider type '{collider.Type}' on '{node.Name}' is not supported.");
			return;
		}

		foreach (var approximation in plan.Approximations)
		{
			session.Approximate(approximation);
		}

		var dynamicBody = node.Rigidbody is { IsKinematic: false };
		if (isPrimary == false && dynamicBody && plan.IsTrigger == false)
		{
			session.Approximate("a dynamic body keeps only its first solid collider");
			return;
		}

		var ownPose = plan.NeedsOwnPose;
		if (ownPose && isPrimary && dynamicBody)
		{
			ownPose = false;
			plan = new UnityColliderPlan
			{
				Shape = plan.Shape,
				Center = plan.Center,
				Radius = plan.Radius,
				HalfHeight = plan.HalfHeight,
				IsTrigger = plan.IsTrigger
			};
			session.Approximate("a dynamic body's capsule along X or Z stands along Y");
		}

		var target = entity;
		if (isPrimary == false || ownPose)
		{
			target = world.CreateEntity(
				$"{node.Name} {collider.Type} Collider {slot.Index + 1}",
				ownPose ? plan.Center : Vector3.Zero,
				ownPose ? plan.Rotation : Quaternion.Identity,
				Vector3.One);
			world.SetParent(target, entity);
		}

		if (AddShape(session, world, target, node, plan, collider.Enabled) == false)
		{
			return;
		}

		var body = isPrimary
			? UnityPhysicsConversion.DescribeBody(node.Rigidbody, plan)
			: UnityPhysicsConversion.DescribeBody(node.Rigidbody is { IsKinematic: true } ? node.Rigidbody : null, plan);
		if (body is { } rigidbody)
		{
			world.AddComponent(target, rigidbody);
		}

		if (UnityPhysicsConversion.DescribeFilter(collider.Layer, session.Export.Physics) is { } filter)
		{
			world.AddComponent(target, filter);
		}

		if (target != entity)
		{
			map.AddComponent(slot, target);
		}
	}

	/// <summary>Sets the collider, body and filter of an instance's entity from the instance's values.</summary>
	private void ReplacePrimaryCollider(UnityImportSession session, World world, Entity entity, UnityNodeExport node, UnityColliderExport collider)
	{
		var plan = UnityPhysicsConversion.Describe(collider, node.Rigidbody);
		if (plan is null || plan.NeedsOwnPose)
		{
			session.Approximate("instance overrides to a collider on an entity of its own are not applied");
			return;
		}

		if (AddShape(session, world, entity, node, plan, collider.Enabled) == false)
		{
			return;
		}

		if (UnityPhysicsConversion.DescribeBody(node.Rigidbody, plan) is { } rigidbody)
		{
			world.AddComponent(entity, rigidbody);
		}

		if (UnityPhysicsConversion.DescribeFilter(collider.Layer, session.Export.Physics) is { } filter)
		{
			world.AddComponent(entity, filter);
		}
	}

	/// <summary>
	/// Adds the plan's shape to <paramref name="target"/>. A mesh collider gets its mesh's first submesh there and each
	/// further submesh on a child entity of its own, since a WolfEngine mesh collider holds one mesh.
	/// </summary>
	/// <summary>Adds the collider's shape component, disabled when <paramref name="enabled"/> is false.</summary>
	private bool AddShape(
		UnityImportSession session,
		World world,
		Entity target,
		UnityNodeExport node,
		UnityColliderPlan plan,
		bool enabled)
	{
		switch (plan.Shape)
		{
			case UnityColliderShape.Box:
				world.AddComponent(target, plan.CreateBox());
				world.SetEnabled<BoxCollider>(target, enabled);
				return true;

			case UnityColliderShape.Sphere:
				world.AddComponent(target, plan.CreateSphere());
				world.SetEnabled<SphereCollider>(target, enabled);
				return true;

			case UnityColliderShape.Capsule:
				world.AddComponent(target, plan.CreateCapsule());
				world.SetEnabled<CapsuleCollider>(target, enabled);
				return true;

			case UnityColliderShape.Mesh:
				var meshes = getMeshes(session, plan.MeshKey ?? string.Empty);
				var added = 0;
				for (var submesh = 0; submesh < meshes.Count; submesh++)
				{
					if (meshes[submesh] is not { } meshId)
					{
						continue;
					}

					var holder = target;
					if (added > 0)
					{
						holder = world.CreateEntity($"{node.Name} Mesh Collider sub{submesh}", Vector3.Zero, Quaternion.Identity, Vector3.One);
						world.SetParent(holder, target);
					}

					var collider = MeshCollider.CreateDefault();
					collider.MeshAsset = new AssetRef<Mesh> { NodeId = meshId };
					world.AddComponent(holder, collider);
					world.SetEnabled<MeshCollider>(holder, enabled);
					added++;
				}

				if (added == 0)
				{
					session.Warnings.Add($"Mesh collider on '{node.Name}' uses mesh '{plan.MeshKey}', which is not in the export.");
				}

				return added > 0;

			default:
				return false;
		}
	}

	private static void AddLight(UnityImportSession session, World world, Entity entity, UnityNodeExport node, UnityLocalLightExport light)
	{
		if (string.Equals(light.Type, "Directional", StringComparison.Ordinal))
		{
			world.AddComponent(entity, UnityLightConversion.DescribeDirectional(light, session.DirectionalLightIntensityScale));
			world.SetEnabled<Light>(entity, light.Enabled);

			return;
		}

		var plan = UnityLightConversion.Describe(light, session.LocalLightIntensityScale, out var skipReason);
		if (plan is null)
		{
			session.Approximate($"{light.Type} lights on nodes are skipped: {skipReason}");
			return;
		}

		foreach (var approximation in plan.Approximations)
		{
			session.Approximate(approximation);
		}

		world.AddComponent(entity, plan.Light);
		world.SetEnabled<Light>(entity, light.Enabled);
	}

	private static void AddFogVolume(UnityImportSession session, World world, Entity entity, UnityFogVolumeExport fog)
	{
		var approximations = new List<string>();
		if (UnityFogConversion.Convert(fog, approximations) is { } volume)
		{
			world.AddComponent(entity, volume);
		}

		foreach (var approximation in approximations)
		{
			session.Approximate($"fog volume: {approximation}");
		}
	}
}

/// <summary>
/// Resolves a prefab's or a scene's references: entities through its node map, assets through the game's resolver
/// first and then the prefabs and meshes this import converted.
/// </summary>
internal sealed class UnityReferenceResolver(
	UnityImportSession session,
	UnityNodeEntityMap map,
	Func<UnityImportSession, string, IReadOnlyList<Guid?>> getMeshes) : IUnityReferenceResolver
{
	public bool TryResolveEntity(UnitySceneObjectReference reference, out Entity entity)
	{
		return map.TryResolve(reference, out entity);
	}

	public bool TryResolveAsset(UnityAssetReference reference, out Guid assetId)
	{
		if (session.Converters?.AssetResolver is { } resolver && resolver.TryResolve(reference, out assetId))
		{
			return true;
		}

		assetId = Guid.Empty;
		if (reference.AssetPath is { } path && session.ConvertedPrefabs.TryGetValue(path, out var prefab))
		{
			assetId = prefab.PrefabId;
			return true;
		}

		if (reference.Key is { } key && session.Export.Meshes.Any(mesh => string.Equals(mesh.Key, key, StringComparison.Ordinal)))
		{
			var meshes = getMeshes(session, key);
			if (meshes.Count > 0 && meshes[0] is { } meshId)
			{
				assetId = meshId;
				return true;
			}
		}

		return false;
	}
}
