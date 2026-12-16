using System.Numerics;
using System.Runtime.InteropServices;

namespace WolfEngine.ECS;

public class World
{
	private const int MaxWorldTransformRemovals = 1 << 16;
	private static int _nextId;
    private readonly FreeList _entities = new();
    private readonly Dictionary<Type, IComponentPool> _pools = new();
	private readonly List<WorldTransformRemoval> _worldTransformRemovals = new();
	private bool _worldTransformRemovalsOverflowed;
	private const int MaxTransformChanges = 1 << 16;
	private List<Entity>? _transformChanges;
	private bool _transformChangesOverflowed;
	private CoroutineScheduler? _coroutines;
	private SceneEntityTargetIndex? _sceneTargets;

    public WorldTag Tag { get; }

	/// <summary>The world's coroutines. See <see cref="CoroutineScheduler"/>.</summary>
	public CoroutineScheduler Coroutines => _coroutines ??= new CoroutineScheduler(this);

	internal CoroutineScheduler? CoroutinesIfCreated => _coroutines;

	/// <summary>The loaded <see cref="SceneEntityTarget"/> entities by scene GUID. See <see cref="SceneEntityTargetIndex"/>.</summary>
	internal SceneEntityTargetIndex SceneTargets => _sceneTargets ??= new SceneEntityTargetIndex(this);

	/// <summary>
	/// The asset id of the scene loaded into this world, such as one gameplay loaded with <c>ISceneLoadService</c>, or
	/// empty for a world that holds no saved scene, such as a test fixture or a scene never saved. Each scene load makes a
	/// new world, so it doesn't change while the world lives. The standalone runtime's and the editor's scene loaders set
	/// it.
	/// </summary>
	public Guid SceneId { get; internal set; }

	/// <summary>Set by the <see cref="WorldManager"/> that registers the world.</summary>
	internal CoroutineExceptionRoute? CoroutineExceptionRoute { get; set; }

	public int Id { get; }

	/// <summary>
	/// Why the world is paused: one bit per held <see cref="PauseReason"/>. Each pauser, such as a menu, holds its own
	/// reason, so closing one can't unpause another. Only a Game world's systems respond; see
	/// <see cref="ExecutionTag"/>.
	/// </summary>
	public uint PauseReasons { get; private set; }

	/// <summary>Whether any <see cref="PauseReason"/> is held.</summary>
	public bool IsPaused => PauseReasons != 0;

	/// <summary>
	/// The tag systems are matched against this frame. It is <see cref="Tag"/>, except that a Game world swaps
	/// <see cref="WorldTag.Game"/> for <see cref="WorldTag.GamePaused"/> while it <see cref="IsPaused"/>.
	/// </summary>
	internal WorldTag ExecutionTag
	{
		get
		{
			if ((Tag & WorldTag.Game) == 0)
			{
				return Tag;
			}

			if (IsPaused)
			{
				return (Tag & ~WorldTag.Game) | WorldTag.GamePaused;
			}

			return Tag & ~WorldTag.GamePaused;
		}
	}

    public World(WorldTag tag)
    {
		if ((tag & WorldTag.GamePaused) != 0 &&
		    (tag & WorldTag.Game) == 0)
		{
			throw new ArgumentException(
				$"{nameof(WorldTag.GamePaused)} is a Game world's paused state, not a kind of world.",
				nameof(tag));
		}

        Tag = tag;
		Id = Interlocked.Increment(ref _nextId);
    }

	/// <summary>Holds <paramref name="reason"/>. Holding a reason that is already held changes nothing.</summary>
	public void Pause(PauseReason reason)
	{
		PauseReasons |= RequireReason(reason).Mask;
	}

	/// <summary>
	/// Releases <paramref name="reason"/>. The world resumes once no reason is held. Releasing a reason that isn't held
	/// changes nothing.
	/// </summary>
	public void Resume(PauseReason reason)
	{
		PauseReasons &= ~RequireReason(reason).Mask;
	}

	/// <summary>
	/// Releases every reason. Hosts call this when the code that held them is gone, such as on a gameplay assembly
	/// reload, so the world can't be left paused with nothing able to resume it.
	/// </summary>
	internal void ClearPauseReasons()
	{
		PauseReasons = 0;
	}

	private static PauseReason RequireReason(PauseReason reason)
	{
		if (reason.Mask == 0)
		{
			throw new ArgumentException(
				$"default({nameof(PauseReason)}) is not a reason; declare one with new {nameof(PauseReason)}(index).",
				nameof(reason));
		}

		return reason;
	}

    public Entity CreateEntity() => _entities.Create();

    public Entity CreateEntity(string name)
    {
        var entity = _entities.Create();
        AddComponent(entity, new NameComponent{Name = name});
        return entity;
    }

    public Entity CreateEntity(string name, Vector3 localPosition, Quaternion localRotation, Vector3 localScale)
    {
        var entity = CreateEntity(name);
        AddTransform(entity, new LocalTransform(localPosition, localRotation, localScale));
        return entity;
    }
    
    public Entity CreateEntity(string name, Matrix4x4 fromTransform)
    {
        var entity = CreateEntity(name);
        AddTransform(entity, new LocalTransform(fromTransform));
        return entity;
    }

    
    public void DestroyEntity(Entity e)
    {
        if (!IsAlive(e))
        {
            return;
        }

        DestroyEntityRecursive(e);
    }

    /// <summary>
    /// Adds <paramref name="value"/> to <paramref name="e"/>, enabled, or replaces the value of the component it already
    /// has, keeping that component's enabled state. On a disabled entity the new component starts in its pool's disabled
    /// range and joins the enabled range when the entity is enabled.
    /// </summary>
    public void AddComponent<T>(Entity e, in T value = default) where T : struct, IEntityComponent
        => Pool<T>().Add(e, value, _entities.IsEnabled(e));

    public ref T GetComponent<T>(Entity e) where T : struct, IEntityComponent
        => ref Pool<T>().Get(e);

    public bool HasComponent<T>(Entity e) where T : struct, IEntityComponent
        => Pool<T>().Has(e);

    public bool HasComponent(Entity e, Type componentType)
    {
        ValidateComponentType(componentType);
        return _pools.TryGetValue(componentType, out var pool) && pool.Has(e);
    }

    public void RemoveComponent<T>(Entity e) where T : struct, IEntityComponent
    {
        var pool = Pool<T>();
        if (RemovalTracking<T>.Enabled && pool.Has(e))
        {
            RecordWorldTransformRemoval(e);
        }

        pool.Remove(e);
    }

    public void RemoveComponent(Entity e, Type componentType)
    {
        ValidateComponentType(componentType);
        if (_pools.TryGetValue(componentType, out var pool) == false)
        {
            return;
        }

        if (TracksRemovalOf(componentType) && pool.Has(e))
        {
            RecordWorldTransformRemoval(e);
        }

        pool.Remove(e);
    }

    internal void RemoveComponentPool(Type componentType)
    {
        ValidateComponentType(componentType);
        _pools.Remove(componentType);
    }

    /// <summary>The entities whose <typeparamref name="T1"/> is effectively enabled. See <see cref="ComponentPool{T}"/>.</summary>
    public View<T1> View<T1>()
        where T1:struct, IEntityComponent
        => new(Pool<T1>());

    /// <summary>The entities whose <typeparamref name="T1"/> and <typeparamref name="T2"/> are both effectively enabled.</summary>
    public View<T1,T2> View<T1,T2>()
        where T1:struct, IEntityComponent where T2:struct, IEntityComponent
        => new(Pool<T1>(), Pool<T2>());

    /// <summary>The entities whose three components are all effectively enabled.</summary>
    public View<T1,T2,T3> View<T1,T2,T3>()
        where T1:struct, IEntityComponent where T2:struct, IEntityComponent where T3:struct, IEntityComponent
        => new(Pool<T1>(), Pool<T2>(), Pool<T3>());

    /// <summary>
    /// Every entity with <typeparamref name="T1"/>, disabled components and disabled entities included. For code that
    /// means all, such as serialization, the editor and hierarchy bookkeeping; systems use <see cref="View{T1}"/>.
    /// </summary>
    public View<T1> ViewIncludingDisabled<T1>()
        where T1:struct, IEntityComponent
        => new(Pool<T1>(), true);

    /// <summary>Every entity with both components, disabled ones included. See <see cref="ViewIncludingDisabled{T1}"/>.</summary>
    public View<T1,T2> ViewIncludingDisabled<T1,T2>()
        where T1:struct, IEntityComponent where T2:struct, IEntityComponent
        => new(Pool<T1>(), Pool<T2>(), true);

    /// <summary>Every entity with all three components, disabled ones included. See <see cref="ViewIncludingDisabled{T1}"/>.</summary>
    public View<T1,T2,T3> ViewIncludingDisabled<T1,T2,T3>()
        where T1:struct, IEntityComponent where T2:struct, IEntityComponent where T3:struct, IEntityComponent
        => new(Pool<T1>(), Pool<T2>(), Pool<T3>(), true);

    /// <summary>How many entities have <typeparamref name="T"/>, disabled ones included.</summary>
    internal int GetComponentCount<T>() where T : struct, IEntityComponent
        => Pool<T>().Count;

    /// <summary>How many entities have <typeparamref name="T"/> effectively enabled: what <see cref="View{T1}"/> visits.</summary>
    internal int GetEnabledComponentCount<T>() where T : struct, IEntityComponent
        => Pool<T>().EnabledCount;

    /// <summary>The pool itself, for code that visits so many components that looking it up for each one adds up.</summary>
    internal ComponentPool<T> GetPool<T>() where T : struct, IEntityComponent
        => Pool<T>();

    public void GetAllEntities(List<Entity> entities)
    {
        entities.Clear();
        _entities.GetAllEntities(entities);
    }

    public bool IsAlive(Entity entity)
    {
        return _entities.IsAlive(entity);
    }

	/// <summary>The entity's own enabled setting. False for a dead entity.</summary>
    public bool IsEnabled(Entity e)
    {
        return _entities.IsEnabled(e);
    }

	/// <summary>
	/// Enables or disables <paramref name="e"/> alone; its children keep their own settings. Disabling it moves every
	/// component it has into the disabled range of its pool, so views and the systems that use them skip it without
	/// checking. Enabling it moves back the components whose own setting is enabled (see <see cref="SetEnabled{T}"/>).
	/// </summary>
    public void SetEnabled(Entity e, bool enabled)
    {
		var wasEnabled = IsEnabled(e);
        _entities.SetEnabled(e, enabled);
		var isEnabled = IsEnabled(e);
		if (wasEnabled == isEnabled)
		{
			return;
		}

		if (isEnabled == false)
		{
			RecordWorldTransformRemoval(e);
		}

		foreach (var pool in _pools.Values)
		{
			pool.SetEntityEnabled(e, isEnabled);
		}

		MarkWorldTransformChanged(e);
    }

	/// <summary>
	/// The component's own enabled setting, as Unity's <c>Behaviour.enabled</c>: true for a component that is switched
	/// on even while its entity is disabled. False when the entity doesn't have <typeparamref name="T"/>.
	/// </summary>
	public bool IsEnabled<T>(Entity e) where T : struct, IEntityComponent
		=> Pool<T>().IsEnabled(e);

	/// <summary>
	/// Whether views visit the component: the entity has it, and it and the entity are both enabled. This is Unity's
	/// <c>isActiveAndEnabled</c>.
	/// </summary>
	public bool IsEffectivelyEnabled<T>(Entity e) where T : struct, IEntityComponent
		=> Pool<T>().HasEnabled(e);

	/// <summary>
	/// Sets the component's own enabled setting. A disabled component stays on its entity, where
	/// <see cref="HasComponent{T}"/> and <see cref="GetComponent{T}"/> still find it, but views skip it. Throws when the
	/// entity doesn't have <typeparamref name="T"/>.
	/// </summary>
	/// <remarks>
	/// Switching moves the component within its pool, so take a <c>ref</c> to it again afterwards rather than writing
	/// through one taken before. Switching the entity a view is visiting is safe; switching other entities of the
	/// pool being iterated can make the view skip or repeat one. Scenes and prefabs save a disabled component as
	/// <c>"Enabled": false</c>.
	/// </remarks>
	/// <example>
	/// <code>
	/// // Swap a door's closed mesh for its open one without removing either.
	/// world.SetEnabled&lt;MeshRenderer&gt;(closedMesh, false);
	/// world.SetEnabled&lt;MeshRenderer&gt;(openMesh, true);
	/// </code>
	/// </example>
	public void SetEnabled<T>(Entity e, bool enabled) where T : struct, IEntityComponent
	{
		SetComponentEnabled(Pool<T>(), RemovalTracking<T>.Enabled, e, enabled);
	}

	/// <summary>The component's own enabled setting, by type. See <see cref="IsEnabled{T}"/>.</summary>
	public bool IsComponentEnabled(Entity e, Type componentType)
	{
		ValidateComponentType(componentType);
		return _pools.TryGetValue(componentType, out var pool) && pool.IsEnabled(e);
	}

	/// <summary>Whether views visit the component, by type. See <see cref="IsEffectivelyEnabled{T}"/>.</summary>
	public bool IsComponentEffectivelyEnabled(Entity e, Type componentType)
	{
		ValidateComponentType(componentType);
		return _pools.TryGetValue(componentType, out var pool) && pool.IsEffectivelyEnabled(e);
	}

	/// <summary>Sets the component's own enabled setting, by type. See <see cref="SetEnabled{T}"/>.</summary>
	public void SetComponentEnabled(Entity e, Type componentType, bool enabled)
	{
		ValidateComponentType(componentType);
		if (_pools.TryGetValue(componentType, out var pool) == false || pool.Has(e) == false)
		{
			throw new InvalidOperationException($"Component {componentType.Name} not found for entity {e.Index}:{e.Generation}.");
		}

		SetComponentEnabled(pool, TracksRemovalOf(componentType), e, enabled);
	}

	// A tracked component switching off leaves the rendered set the way removing it does, so it records a removal;
	// switching back on dirties the transform so the renderer adds it again. Both record a transform change for
	// consumers such as physics that only revisit entities that changed.
	private void SetComponentEnabled(IComponentPool pool, bool tracked, Entity e, bool enabled)
	{
		var wasEffective = pool.IsEffectivelyEnabled(e);
		if (tracked && wasEffective && enabled == false)
		{
			RecordWorldTransformRemoval(e);
		}

		if (pool.SetEnabled(e, enabled, IsEnabled(e)) == false || tracked == false)
		{
			return;
		}

		if (enabled)
		{
			MarkWorldTransformChanged(e);
		}
		else
		{
			RecordTransformChange(e);
		}
	}

	public void MarkWorldTransformChanged(Entity entity)
	{
		if (IsAlive(entity) == false || HasComponent<WorldTransform>(entity) == false)
		{
			return;
		}

		ref var worldTransform = ref GetComponent<WorldTransform>(entity);
		worldTransform.Version = unchecked(worldTransform.Version + 1);
		RecordTransformChange(entity);

		var pool = Pool<DirtyWorldTransform>();
		if (pool.Has(entity))
		{
			pool.Get(entity).Consumed = 0;
		}
		else
		{
			pool.Add(entity, default, IsEnabled(entity));
		}
	}

    public void GetAllComponents(Entity entity, List<IEntityComponent> components)
    {
        components.Clear();
        if (!_entities.IsAlive(entity)) return;

        foreach (var pool in _pools.Values)
        {
            if (pool.TryGetComponent(entity, out var component))
                components.Add(component);
        }
    }

    public void GetComponentTypes(Entity entity, List<Type> componentTypes)
    {
        componentTypes.Clear();
        if (!_entities.IsAlive(entity)) return;

        foreach (var kvp in _pools)
        {
            if (kvp.Value.Has(entity))
                componentTypes.Add(kvp.Key);
        }
    }

    private void DestroyEntityRecursive(Entity entity)
    {
        if (!IsAlive(entity))
        {
            return;
        }

        if (HasComponent<Children>(entity))
        {
            var child = GetComponent<Children>(entity).First;
            while (child.IsValid)
            {
                var next = HasComponent<Sibling>(child)
                    ? GetComponent<Sibling>(child).Next
                    : default;
                DestroyEntityRecursive(child);
                child = next;
            }
        }

        if (HasComponent<Parent>(entity))
        {
            RemoveParent(entity);
        }

        RecordWorldTransformRemoval(entity);
        foreach (var pool in _pools.Values)
        {
            pool.Remove(entity);
        }

        _entities.Destroy(entity);
    }

	// Render snapshots increment Consumed on each entry, then prune entries every snapshot has seen.
	internal Span<WorldTransformRemoval> WorldTransformRemovals => CollectionsMarshal.AsSpan(_worldTransformRemovals);

	// True once if removals were dropped because nobody consumed them; the consumer must rebuild from the live world.
	internal bool ConsumeWorldTransformRemovalOverflow()
	{
		var overflowed = _worldTransformRemovalsOverflowed;
		_worldTransformRemovalsOverflowed = false;
		return overflowed;
	}

	internal void PruneWorldTransformRemovals(int consumedCount)
	{
		var writeIndex = 0;
		for (var readIndex = 0; readIndex < _worldTransformRemovals.Count; readIndex++)
		{
			var removal = _worldTransformRemovals[readIndex];
			if (removal.Consumed < consumedCount)
			{
				_worldTransformRemovals[writeIndex++] = removal;
			}
		}

		_worldTransformRemovals.RemoveRange(writeIndex, _worldTransformRemovals.Count - writeIndex);
	}

	private void RecordWorldTransformRemoval(Entity entity)
	{
		if (HasComponent<WorldTransform>(entity) == false)
		{
			return;
		}

		if (_worldTransformRemovals.Count >= MaxWorldTransformRemovals)
		{
			_worldTransformRemovals.Clear();
			_worldTransformRemovalsOverflowed = true;
		}

		_worldTransformRemovals.Add(new WorldTransformRemoval { Entity = entity });
	}

	// Hierarchy and transform tags are ECS bookkeeping. Removing WorldTransform or a component
	// defined outside the ECS (such as a renderer) can take an entity out of the rendered set.
	private static bool TracksRemovalOf(Type componentType)
		=> componentType == typeof(WorldTransform) || componentType.Assembly != typeof(World).Assembly;

	private static class RemovalTracking<T> where T : struct, IEntityComponent
	{
		public static readonly bool Enabled = TracksRemovalOf(typeof(T));
	}

    private ComponentPool<T> Pool<T>() where T:struct, IEntityComponent
        => (ComponentPool<T>) (_pools.TryGetValue(typeof(T), out var p)
            ? p : _pools[typeof(T)] = new ComponentPool<T>());

    private static void ValidateComponentType(Type? componentType)
    {
        if (componentType is null ||
            componentType.IsValueType == false ||
            typeof(IEntityComponent).IsAssignableFrom(componentType) == false)
        {
            throw new InvalidOperationException($"'{componentType?.FullName ?? "<null>"}' is not a valid entity component type.");
        }
    }

    public void AddTransform(Entity entity, in LocalTransform transform)
    {
        AddComponent(entity, transform);
        AddComponent(entity, new WorldTransform());
        MarkDirty(entity);
    }

    public void AddTransform(Entity entity, Matrix4x4 transform)
    {
        AddTransform(entity, new LocalTransform(transform));
    }

    /// <summary>Adds a transform from an already decomposed pose, skipping the matrix decomposition.</summary>
    public void AddTransform(Entity entity, Vector3 localPosition, Quaternion localRotation, Vector3 localScale)
    {
        AddTransform(entity, new LocalTransform(localPosition, localRotation, localScale));
    }

    public void SetParent(Entity child, Entity parent)
    {
        if (!parent.IsValid)
        {
            throw new ArgumentException("Parent entity must be valid.", nameof(parent));
        }

        if (child == parent)
        {
            throw new InvalidOperationException("An entity cannot be parented to itself.");
        }

        if (HasComponent<Parent>(child))
        {
            var currentParent = GetComponent<Parent>(child).Value;
            if (currentParent == parent)
            {
                return;
            }

            RemoveParent(child);
        }

        if (HasComponent<Sibling>(child))
        {
            RemoveComponent<Sibling>(child);
        }

        AddComponent(child, new Parent { Value = parent });

        if (HasComponent<Children>(parent))
        {
            ref var children = ref GetComponent<Children>(parent);
            if (!children.First.IsValid)
            {
                children.First = child;
            }
            else
            {
                var current = children.First;
                while (HasComponent<Sibling>(current))
                {
                    ref var currentSibling = ref GetComponent<Sibling>(current);
                    if (!currentSibling.Next.IsValid)
                    {
                        currentSibling.Next = child;
                        if (HasComponent<LocalTransform>(child))
                        {
                            MarkDirty(child);
                        }

                        return;
                    }

                    current = currentSibling.Next;
                }

                AddComponent(current, new Sibling { Next = child });
            }
        }
        else
        {
            AddComponent(parent, new Children { First = child });
        }

        if (HasComponent<LocalTransform>(child))
        {
            MarkDirty(child);
        }
    }

    public void RemoveParent(Entity child)
    {
        if (!HasComponent<Parent>(child))
        {
            if (HasComponent<Sibling>(child))
            {
                RemoveComponent<Sibling>(child);
            }

            return;
        }

        var parent = GetComponent<Parent>(child).Value;
        if (HasComponent<Children>(parent))
        {
            ref var children = ref GetComponent<Children>(parent);
            if (children.First == child)
            {
                var childNext = HasComponent<Sibling>(child) ? GetComponent<Sibling>(child).Next : default;
                if (childNext.IsValid)
                {
                    children.First = childNext;
                }
                else
                {
                    RemoveComponent<Children>(parent);
                }
            }
            else
            {
                var current = children.First;
                while (current.IsValid && HasComponent<Sibling>(current))
                {
                    ref var currentSibling = ref GetComponent<Sibling>(current);
                    if (currentSibling.Next == child)
                    {
                        var childNext = HasComponent<Sibling>(child) ? GetComponent<Sibling>(child).Next : default;
                        if (childNext.IsValid)
                        {
                            currentSibling.Next = childNext;
                        }
                        else
                        {
                            RemoveComponent<Sibling>(current);
                        }

                        break;
                    }

                    current = currentSibling.Next;
                }
            }
        }

        RemoveComponent<Parent>(child);

        if (HasComponent<Sibling>(child))
        {
            RemoveComponent<Sibling>(child);
        }

        if (HasComponent<LocalTransform>(child))
        {
            MarkDirty(child);
        }
    }

    internal void MarkDirty(Entity entity)
    {
        GetComponent<LocalTransform>(entity).IsDirty = true;
        AddComponent<DirtyTransformRoot>(entity);
        RecordTransformChange(entity);
    }

	/// <summary>
	/// Starts recording which entities' transforms change, for one consumer that keeps its own copy of positions,
	/// such as physics, so it can bring that copy up to date without visiting every entity. Each local edit
	/// (<see cref="MarkDirty"/>) and each resolved world change (<see cref="MarkWorldTransformChanged"/>) records the
	/// entity. Recording stays on once started.
	/// </summary>
	internal void TrackTransformChanges() => _transformChanges ??= new List<Entity>();

	/// <summary>
	/// Moves the entities recorded since the last drain into <paramref name="entities"/>, clearing the record. An
	/// entity can appear more than once. Returns false when the record is incomplete, because tracking is off or more
	/// changes piled up than it keeps; the consumer then has to check every entity itself.
	/// </summary>
	internal bool DrainTransformChanges(List<Entity> entities)
	{
		ArgumentNullException.ThrowIfNull(entities);
		entities.Clear();
		if (_transformChanges is null)
		{
			return false;
		}

		var complete = _transformChangesOverflowed == false;
		entities.AddRange(_transformChanges);
		_transformChanges.Clear();
		_transformChangesOverflowed = false;
		return complete;
	}

	private void RecordTransformChange(Entity entity)
	{
		if (_transformChanges is null || _transformChangesOverflowed)
		{
			return;
		}

		if (_transformChanges.Count >= MaxTransformChanges)
		{
			_transformChanges.Clear();
			_transformChangesOverflowed = true;
			return;
		}

		_transformChanges.Add(entity);
	}

    public void Translate(Entity e, Vector3 translation, bool isLocal = false)
    {
        ref var localTransform = ref GetComponent<LocalTransform>(e);

        if (isLocal)
        {
            localTransform.LocalPosition += translation;
        }
        else
        {
            ref var worldTransform = ref GetComponent<WorldTransform>(e);
            localTransform.LocalPosition += Vector3.TransformNormal(translation, worldTransform.WorldToLocal);
        }

        MarkDirty(e);
    }
    
    public void SetLocalPosition(Entity e, Vector3 position)
    {
        ref var localTransform = ref GetComponent<LocalTransform>(e);
        if (localTransform.LocalPosition == position) return;
        localTransform.LocalPosition = position;
        MarkDirty(e);
    }

    public void SetLocalRotation(Entity e, Quaternion rotation)
    {
        ref var localTransform = ref GetComponent<LocalTransform>(e);
        if (localTransform.LocalRotation == rotation) return;
        localTransform.LocalRotation = rotation;
        MarkDirty(e);
    }

    public void SetLocalScale(Entity e, Vector3 scale)
    {
        ref var localTransform = ref GetComponent<LocalTransform>(e);
        if (localTransform.LocalScale == scale) return;
        localTransform.LocalScale = scale;
        MarkDirty(e);
    }

    /// <summary>Updates a complete local pose and dirties its subtree only when it changes.</summary>
    public bool SetLocalTransform(Entity e, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        ref var localTransform = ref GetComponent<LocalTransform>(e);
        if (localTransform.LocalPosition == position && localTransform.LocalRotation == rotation && localTransform.LocalScale == scale)
            return false;
        localTransform.LocalPosition = position;
        localTransform.LocalRotation = rotation;
        localTransform.LocalScale = scale;
        MarkDirty(e);
        return true;
    }

    public void SetWorldPosition(Entity e, Vector3 position)
    {
        SetWorldTransform(e, position: position);
    }
    
    public void SetWorldRotation(Entity e, Quaternion rotation)
    {
        SetWorldTransform(e, rotation: rotation);
    }

    public void SetWorldScale(Entity e, Vector3 scale)
    {
        SetWorldTransform(e, scale: scale);
    }

    public void SetWorldTransform(Entity e, Vector3? position = null, Quaternion? rotation = null, Vector3? scale = null)
    {
        ref var localTransform = ref GetComponent<LocalTransform>(e);
        if (TryGetCurrentWorldMatrix(e, out var currentWorldMatrix) == false ||
            Matrix4x4.Decompose(currentWorldMatrix, out var currentScale, out var currentRotation, out var currentPosition) == false ||
            TryGetCurrentParentWorldToLocal(e, out var parentWorldToLocal) == false)
        {
            return;
        }

        var targetPosition = position ?? currentPosition;
        var targetRotation = NormalizeOrIdentity(rotation ?? currentRotation);
        var targetScale = scale ?? currentScale;
        var worldMatrix = ComposeTrs(targetScale, targetRotation, targetPosition);
        var localMatrix = worldMatrix * parentWorldToLocal;
        if (Matrix4x4.Decompose(localMatrix, out var localScale, out var localRotation, out var localPosition) == false)
        {
            return;
        }

        localTransform.LocalPosition = localPosition;
        localTransform.LocalRotation = NormalizeOrIdentity(localRotation);
        localTransform.LocalScale = localScale;
        MarkDirty(e);
    }

    private bool TryGetCurrentParentWorldToLocal(Entity entity, out Matrix4x4 parentWorldToLocal)
    {
        parentWorldToLocal = Matrix4x4.Identity;
        if (HasComponent<Parent>(entity) == false)
        {
            return true;
        }

        var parent = GetComponent<Parent>(entity).Value;
        if (parent.IsValid == false || HasComponent<WorldTransform>(parent) == false)
        {
            return true;
        }

        return TryGetCurrentWorldMatrix(parent, out var parentWorld) && Matrix4x4.Invert(parentWorld, out parentWorldToLocal);
    }

    /// <summary>Computes the current hierarchy transform before the pre-render transform pass runs.</summary>
    public bool TryGetCurrentWorldMatrix(Entity entity, out Matrix4x4 worldMatrix)
    {
        worldMatrix = Matrix4x4.Identity;
        if (HasComponent<LocalTransform>(entity) == false || HasComponent<WorldTransform>(entity) == false)
        {
            return false;
        }

        var parentWorld = Matrix4x4.Identity;
        if (HasComponent<Parent>(entity))
        {
            var parent = GetComponent<Parent>(entity).Value;
            if (parent.IsValid && HasComponent<WorldTransform>(parent))
            {
                if (TryGetCurrentWorldMatrix(parent, out var resolvedParentWorld) == false)
                {
                    return false;
                }

                parentWorld = resolvedParentWorld;
            }
        }

        worldMatrix = GetComponent<LocalTransform>(entity).GetTransform() * parentWorld;
        return true;
    }

    internal bool TryGetWorldPoseAndScale(Entity entity, out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        var found = TryGetWorldPoseAndSignedScale(entity, out position, out rotation, out scale);
        scale = new Vector3(MathF.Abs(scale.X), MathF.Abs(scale.Y), MathF.Abs(scale.Z));
        return found;
    }

    /// <summary>
    /// Decomposes the entity's world transform keeping the sign of its scale. Under a mirrored transform one axis of
    /// <paramref name="scale"/> is negative and <paramref name="rotation"/> is the proper rotation that remains, so
    /// scaling a local offset by <paramref name="scale"/> and then rotating it lands where the world matrix puts it.
    /// </summary>
    internal bool TryGetWorldPoseAndSignedScale(Entity entity, out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        position = Vector3.Zero;
        rotation = Quaternion.Identity;
        scale = Vector3.One;

        if (HasComponent<LocalTransform>(entity) == false || HasComponent<WorldTransform>(entity) == false)
        {
            return false;
        }

        EnsureWorldTransformUpToDate(entity);
        var worldTransform = GetComponent<WorldTransform>(entity).LocalToWorld;
        if (Matrix4x4.Decompose(worldTransform, out scale, out rotation, out position) == false)
        {
            rotation = Quaternion.Identity;
            scale = Vector3.One;
            return false;
        }

        rotation = rotation.LengthSquared() > 0.0f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
        return true;
    }

    internal Matrix4x4 GetParentWorldToLocalMatrix(Entity entity)
    {
        if (HasComponent<Parent>(entity) == false)
        {
            return Matrix4x4.Identity;
        }

        var parent = GetComponent<Parent>(entity).Value;
        if (parent.IsValid == false || HasComponent<WorldTransform>(parent) == false)
        {
            return Matrix4x4.Identity;
        }

        EnsureWorldTransformUpToDate(parent);
        return GetComponent<WorldTransform>(parent).WorldToLocal;
    }

    internal Matrix4x4 GetParentLocalToWorldMatrix(Entity entity)
    {
        if (HasComponent<Parent>(entity) == false)
        {
            return Matrix4x4.Identity;
        }

        var parent = GetComponent<Parent>(entity).Value;
        if (parent.IsValid == false || HasComponent<WorldTransform>(parent) == false)
        {
            return Matrix4x4.Identity;
        }

        EnsureWorldTransformUpToDate(parent);
        return GetComponent<WorldTransform>(parent).LocalToWorld;
    }

    internal void ApplyPhysicsWorldPoses(IReadOnlyList<PhysicsWorldPoseSyncItem> poses)
    {
        if (poses.Count == 0)
        {
            return;
        }

        var posesByEntity = new Dictionary<Entity, PhysicsWorldPoseSyncItem>(poses.Count);
        for (var index = 0; index < poses.Count; index++)
        {
            var pose = poses[index];
            posesByEntity[pose.Entity] = pose;
        }

        var applied = new HashSet<Entity>();
        for (var index = 0; index < poses.Count; index++)
        {
            ApplyPhysicsWorldPoseRecursive(poses[index].Entity, posesByEntity, applied);
        }
    }

    internal void ApplyPhysicsWorldPose(Entity entity, Vector3 worldPosition, Quaternion worldRotation)
    {
        if (HasComponent<LocalTransform>(entity) == false || HasComponent<WorldTransform>(entity) == false)
        {
            return;
        }

        ref var localTransform = ref GetComponent<LocalTransform>(entity);
        worldRotation = worldRotation.LengthSquared() > 0.0f ? Quaternion.Normalize(worldRotation) : Quaternion.Identity;

        var preservedLocalScale = localTransform.LocalScale;
        var worldMatrix = ComposeTrs(preservedLocalScale, worldRotation, worldPosition);
        var localMatrix = worldMatrix * GetParentWorldToLocalMatrix(entity);
        if (Matrix4x4.Decompose(localMatrix, out _, out var localRotation, out var localPosition) == false)
        {
            return;
        }

        localTransform.LocalPosition = localPosition;
        localTransform.LocalRotation = localRotation.LengthSquared() > 0.0f ? Quaternion.Normalize(localRotation) : Quaternion.Identity;
        localTransform.LocalScale = preservedLocalScale;
        localTransform.IsDirty = false;

        var finalLocalMatrix = ComposeTrs(localTransform.LocalScale, localTransform.LocalRotation, localTransform.LocalPosition);
        var parentLocalToWorld = GetParentLocalToWorldMatrix(entity);

        ref var worldTransform = ref GetComponent<WorldTransform>(entity);
        worldTransform.LocalToWorld = finalLocalMatrix * parentLocalToWorld;
        Matrix4x4.Invert(worldTransform.LocalToWorld, out worldTransform.WorldToLocal);
		MarkWorldTransformChanged(entity);

        if (HasComponent<DirtyTransformRoot>(entity))
        {
            RemoveComponent<DirtyTransformRoot>(entity);
        }

        MarkChildTransformsDirty(entity);
    }

    private void ApplyPhysicsWorldPoseRecursive(
        Entity entity,
        IReadOnlyDictionary<Entity, PhysicsWorldPoseSyncItem> posesByEntity,
        ISet<Entity> applied)
    {
        if (applied.Contains(entity))
        {
            return;
        }

        if (posesByEntity.TryGetValue(entity, out var pose) == false)
        {
            return;
        }

        if (HasComponent<Parent>(entity))
        {
            var parent = GetComponent<Parent>(entity).Value;
            if (parent.IsValid && posesByEntity.ContainsKey(parent))
            {
                ApplyPhysicsWorldPoseRecursive(parent, posesByEntity, applied);
            }
        }

        ApplyPhysicsWorldPose(entity, pose.WorldPosition, pose.WorldRotation);
        applied.Add(entity);
    }

    private void EnsureWorldTransformUpToDate(Entity entity)
    {
        if (HasComponent<LocalTransform>(entity) == false || HasComponent<WorldTransform>(entity) == false)
        {
            return;
        }

        ref var localTransform = ref GetComponent<LocalTransform>(entity);
        if (localTransform.IsDirty == false)
        {
            return;
        }

        ref var worldTransform = ref GetComponent<WorldTransform>(entity);
        var parentWorld = Matrix4x4.Identity;
        if (HasComponent<Parent>(entity))
        {
            var parent = GetComponent<Parent>(entity).Value;
            if (parent.IsValid && HasComponent<WorldTransform>(parent))
            {
                EnsureWorldTransformUpToDate(parent);
                parentWorld = GetComponent<WorldTransform>(parent).LocalToWorld;
            }
        }

        var worldMatrix = localTransform.GetTransform() * parentWorld;
        worldTransform.LocalToWorld = worldMatrix;
        Matrix4x4.Invert(worldMatrix, out worldTransform.WorldToLocal);
        localTransform.IsDirty = false;
		MarkWorldTransformChanged(entity);
    }

    private void MarkChildTransformsDirty(Entity entity)
    {
        if (HasComponent<Children>(entity) == false)
        {
            return;
        }

        var child = GetComponent<Children>(entity).First;
        while (child.IsValid)
        {
            if (HasComponent<LocalTransform>(child))
            {
                MarkDirty(child);
            }

            child = HasComponent<Sibling>(child)
                ? GetComponent<Sibling>(child).Next
                : default;
        }
    }

    private static Matrix4x4 ComposeTrs(Vector3 scale, Quaternion rotation, Vector3 position)
    {
        return
            Matrix4x4.CreateScale(scale) *
            Matrix4x4.CreateFromQuaternion(rotation) *
            Matrix4x4.CreateTranslation(position);
    }

    private static Quaternion NormalizeOrIdentity(Quaternion rotation)
    {
        return rotation.LengthSquared() > 0.0f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
    }
}
