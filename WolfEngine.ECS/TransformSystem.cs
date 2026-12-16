using System.Numerics;

namespace WolfEngine.ECS;

internal class TransformSystem : IPreRender
{
    private readonly List<Entity> _dirtyRoots = new();
    private (Entity entity, Matrix4x4 parentWorld)[] _stack = new (Entity, Matrix4x4)[256];

    public void PreRender(float deltaTime, World world)
    {
        // Select disjoint subtrees before clearing any tags. A dirty ancestor
        // covers this entity even when it was marked later or resolved by physics.
        // Snapshot the roots so subtree updates do not mutate the enumerated view.
        // Disabled entities are included: an enabled child of a disabled parent still follows it, as in Unity.
        _dirtyRoots.Clear();
        foreach (var entry in world.ViewIncludingDisabled<LocalTransform, WorldTransform, DirtyTransformRoot>())
        {
            if (!HasDirtyAncestor(entry.Entity, world))
                _dirtyRoots.Add(entry.Entity);
        }

        foreach (var root in _dirtyRoots)
        {
            var parentWorld = Matrix4x4.Identity;
            if (world.HasComponent<Parent>(root))
            {
                var parent = world.GetComponent<Parent>(root).Value;
                if (parent.IsValid && world.HasComponent<WorldTransform>(parent))
                    parentWorld = world.GetComponent<WorldTransform>(parent).LocalToWorld;
            }

            UpdateSubtreeIterative(root, parentWorld, world);
        }
        _dirtyRoots.Clear();
    }

    public WorldTag GetTag() => WorldTag.All;

    private static bool HasDirtyAncestor(Entity entity, World world)
    {
        while (world.HasComponent<Parent>(entity))
        {
            entity = world.GetComponent<Parent>(entity).Value;
            if (world.HasComponent<DirtyTransformRoot>(entity))
                return true;
        }

        return false;
    }

    private void UpdateSubtreeIterative(Entity root, in Matrix4x4 parentWorld, World world)
    {
        // An explicit stack, kept between updates so a large hierarchy allocates nothing once it has grown.
        var stackSize = 0;
        Push(root, parentWorld, ref stackSize);

        while (stackSize > 0)
        {
            var frame = _stack[--stackSize];
            var e = frame.entity;
            var parentMatrix = frame.parentWorld;

            ref var local = ref world.GetComponent<LocalTransform>(e);
            ref var worldTransform = ref world.GetComponent<WorldTransform>(e);

            // compute local matrix
            var localM = ComposeTRS(local);
            var worldM = localM * parentMatrix;

            worldTransform.LocalToWorld = worldM;
            Matrix4x4.Invert(worldM, out worldTransform.WorldToLocal);
            local.IsDirty = false;
            world.RemoveComponent<DirtyTransformRoot>(e);

			world.MarkWorldTransformChanged(e);

            // push children with this world matrix as their parent
            if (world.HasComponent<Children>(e))
            {
                var childEntity = world.GetComponent<Children>(e).First;
                while (childEntity.IsValid)
                {
                    Push(childEntity, worldM, ref stackSize);

                    if (world.HasComponent<Sibling>(childEntity))
                        childEntity = world.GetComponent<Sibling>(childEntity).Next;
                    else
                        break;
                }
            }
        }
    }

    private void Push(Entity entity, in Matrix4x4 parentWorld, ref int size)
    {
        if (size >= _stack.Length)
        {
            Array.Resize(ref _stack, _stack.Length * 2);
        }

        _stack[size++] = (entity, parentWorld);
    }

    private static Matrix4x4 ComposeTRS(in LocalTransform local)
    {
        var matrix = Matrix4x4.CreateFromQuaternion(local.LocalRotation);
        matrix.M11 *= local.LocalScale.X; matrix.M12 *= local.LocalScale.X; matrix.M13 *= local.LocalScale.X;
        matrix.M21 *= local.LocalScale.Y; matrix.M22 *= local.LocalScale.Y; matrix.M23 *= local.LocalScale.Y;
        matrix.M31 *= local.LocalScale.Z; matrix.M32 *= local.LocalScale.Z; matrix.M33 *= local.LocalScale.Z;
        matrix.M41 = local.LocalPosition.X; matrix.M42 = local.LocalPosition.Y; matrix.M43 = local.LocalPosition.Z;
        return matrix;
    }

}
