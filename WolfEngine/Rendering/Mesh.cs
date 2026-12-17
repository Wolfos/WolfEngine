using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering;
using WolfEngine.AssetPipeline;

namespace WolfEngine;

[RuntimeAsset(AssetType.Mesh, typeof(ImportedMeshAssetFile), typeof(IMeshRuntimeAssetResolver))]
public class Mesh
{
    /// <summary>
    /// The CPU copy of the geometry. Once the renderer has uploaded it, a mesh with a
    /// <see cref="CpuGeometrySource"/> drops it, and the next reader reloads it from that source.
    /// </summary>
    private sealed class CpuGeometry
    {
        public required Vector4[] Vertices { get; init; }
        public required uint[] Indices { get; init; }
        public required uint[] ShadowOpaqueIndices { get; init; }
        public required uint[] ShadowAlphaTestIndices { get; init; }
        public required Vector3[] Normals { get; init; }
        public required Vector4[] Tangents { get; init; }
        public required Vector2[] UVs { get; init; }
        public uint[]? BoneIndices { get; init; }
        public float[]? BoneWeights { get; init; }
    }

    private readonly object _cpuGeometrySync = new();
    private CpuGeometry? _cpuGeometry;
    private readonly bool _isSkinned;

    public Vector4[] Vertices => GetCpuGeometry().Vertices;
    public uint[] Indices => GetCpuGeometry().Indices;
    public uint[] ShadowOpaqueIndices => GetCpuGeometry().ShadowOpaqueIndices;
    public uint[] ShadowAlphaTestIndices => GetCpuGeometry().ShadowAlphaTestIndices;
    public Vector3[] Normals => GetCpuGeometry().Normals;
    public Vector4[] Tangents => GetCpuGeometry().Tangents;
    public Vector2[] UVs => GetCpuGeometry().UVs;
    public int VertexCount { get; }
    public BoundingSphere BoundingSphere { get; }
    public Box BoundingBox { get; }

    /// <summary>
    /// Four bone influences per vertex, flattened, or null for static geometry. Kept out of the
    /// packed vertex format on purpose: widening every vertex in the world by 32 bytes to serve
    /// the handful of skinned meshes would be a poor trade.
    /// </summary>
    public uint[]? BoneIndices => GetCpuGeometry().BoneIndices;
    public float[]? BoneWeights => GetCpuGeometry().BoneWeights;

    /// <summary>
    /// Rebuilds this mesh's geometry from immutable content, such as a cooked pack. Set only when that content
    /// cannot change; it lets the CPU copy go once the renderer has uploaded it. The returned mesh must hold the
    /// same geometry.
    /// </summary>
    internal Func<Mesh>? CpuGeometrySource { get; set; }

    /// <summary>Diagnostic: whether the CPU copy of the geometry is currently held.</summary>
    internal bool HasCpuGeometry => Volatile.Read(ref _cpuGeometry) is not null || SkinningSource is not null;

    /// <summary>
    /// For a per-instance skinned clone, the bind-pose mesh the skinning pass reads from.
    /// Null for ordinary meshes, including the skinned source mesh itself.
    /// </summary>
    internal Mesh? SkinningSource { get; }

    // GPU resources are set by the renderer after creation, and cleared again when it releases them
    internal IGfxBuffer? VertexBuffer { get; set; }
    internal IGfxBuffer? IndexBuffer { get; set; }
    internal uint StrideInBytes { get; set; }
    internal uint IndexCount { get; set; }
    internal ulong PackedVertexOffsetBytes { get; set; }
    internal ulong PackedIndexOffsetBytes { get; set; }
    internal ulong PackedShadowOpaqueIndexOffsetBytes { get; set; }
    internal ulong PackedShadowAlphaTestIndexOffsetBytes { get; set; }
    internal int PackedBaseVertex { get; set; }

    internal ulong GetPackedIndexOffsetBytes(MeshIndexStream stream) => stream switch
    {
        MeshIndexStream.Main => PackedIndexOffsetBytes,
        MeshIndexStream.ShadowOpaque => PackedShadowOpaqueIndexOffsetBytes,
        MeshIndexStream.ShadowAlphaTest => PackedShadowAlphaTestIndexOffsetBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(stream))
    };

    /// <summary>Offset of this mesh's influences in the renderer's skin attribute buffer.</summary>
    internal ulong PackedSkinOffsetBytes { get; set; }

    internal bool HasSkinAttributeAllocation { get; set; }

    [MemberNotNullWhen(true, nameof(BoneIndices), nameof(BoneWeights))]
    public bool IsSkinned => _isSkinned;

    /// <summary>True when this mesh owns a per-instance vertex range written by the skinning pass.</summary>
    internal bool IsSkinnedInstance => SkinningSource is not null;

    /// <summary>Whether the renderer has backed this mesh with GPU geometry. Exposed for diagnostics.</summary>
    internal bool HasGpuVertexRange => VertexBuffer is not null;

    private IReadOnlyList<Mesh> _lodLevels = Array.Empty<Mesh>();

    /// <summary>
    /// Coarser levels of detail, finest first, so entry 0 is level 1. This mesh is level 0. Each level is a complete
    /// mesh in this mesh's local space, with its own GPU geometry, and has no levels of its own. Empty for a mesh
    /// without levels. See docs/mesh-lod.md.
    /// </summary>
    public IReadOnlyList<Mesh> LodLevels => _lodLevels;

    /// <summary>Number of levels of detail including this mesh.</summary>
    public int LodLevelCount => _lodLevels.Count + 1;

    /// <summary>Screen size the first coarser level starts below, when none are authored. Each further level halves it.</summary>
    public const float DefaultFirstLodScreenSize = 0.25f;

    private float[]? _lodScreenSizes;

    /// <summary>
    /// One threshold per coarser level, decreasing: level <c>n + 1</c> draws once the mesh's bounds cover less than
    /// <c>LodScreenSizes[n]</c> of the screen height. Defaults to <see cref="DefaultFirstLodScreenSize"/>, halving
    /// per level. See docs/mesh-lod.md.
    /// </summary>
    public IReadOnlyList<float> LodScreenSizes => _lodScreenSizes ??= CreateDefaultLodScreenSizes(_lodLevels.Count);

    /// <summary>Sets authored switch thresholds, one per coarser level, each smaller than the one before.</summary>
    public void SetLodScreenSizes(IReadOnlyList<float> screenSizes)
    {
        ArgumentNullException.ThrowIfNull(screenSizes);
        if (screenSizes.Count != _lodLevels.Count)
        {
            throw new ArgumentException(
                $"A mesh with {_lodLevels.Count} coarser levels needs {_lodLevels.Count} thresholds, not {screenSizes.Count}.",
                nameof(screenSizes));
        }

        for (var i = 0; i < screenSizes.Count; i++)
        {
            var screenSize = screenSizes[i];
            if (float.IsFinite(screenSize) == false || screenSize <= 0.0f)
            {
                throw new ArgumentException($"Threshold {i} must be a positive screen size.", nameof(screenSizes));
            }

            if (i > 0 && screenSize >= screenSizes[i - 1])
            {
                throw new ArgumentException("Each threshold must be smaller than the one before it.", nameof(screenSizes));
            }
        }

        _lodScreenSizes = screenSizes.ToArray();
    }

    /// <summary>
    /// Fits authored thresholds to this mesh's levels: extra ones are dropped, and missing ones continue halving from
    /// the last given, so a model's thresholds apply to each of its meshes whatever its level count.
    /// </summary>
    internal static float[] FitLodScreenSizes(IReadOnlyList<float> authored, int coarserLevelCount)
    {
        ArgumentNullException.ThrowIfNull(authored);
        var fitted = new float[coarserLevelCount];
        var screenSize = DefaultFirstLodScreenSize;
        for (var i = 0; i < coarserLevelCount; i++)
        {
            if (i < authored.Count && float.IsFinite(authored[i]) && authored[i] > 0.0f)
            {
                screenSize = authored[i];
            }
            else if (i > 0)
            {
                screenSize *= 0.5f;
            }

            // Thresholds must decrease; a non-decreasing authored value falls back to halving.
            if (i > 0 && screenSize >= fitted[i - 1])
            {
                screenSize = fitted[i - 1] * 0.5f;
            }

            fitted[i] = screenSize;
        }

        return fitted;
    }

    private static float[] CreateDefaultLodScreenSizes(int coarserLevelCount)
    {
        var screenSizes = new float[coarserLevelCount];
        var screenSize = DefaultFirstLodScreenSize;
        for (var i = 0; i < coarserLevelCount; i++)
        {
            screenSizes[i] = screenSize;
            screenSize *= 0.5f;
        }

        return screenSizes;
    }

    /// <summary>Attaches the coarser levels that asset loading resolved for this mesh.</summary>
    internal void SetLodLevels(IReadOnlyList<Mesh> levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        foreach (var level in levels)
        {
            if (level is null)
            {
                throw new ArgumentException("A level of detail cannot be null.", nameof(levels));
            }

            if (ReferenceEquals(level, this))
            {
                throw new ArgumentException("A mesh cannot be one of its own coarser levels.", nameof(levels));
            }

            if (level._lodLevels.Count > 0)
            {
                throw new ArgumentException("A level of detail cannot have levels of its own.", nameof(levels));
            }

            if (level.IsSkinned != IsSkinned)
            {
                throw new ArgumentException("Every level of detail must match the mesh's skinning.", nameof(levels));
            }
        }

        _lodLevels = levels.ToArray();
        _lodScreenSizes = null;
    }

    public Mesh(
        IReadOnlyList<Vector4> vertices,
        IReadOnlyList<uint> indices,
        IReadOnlyList<Vector3>? normals = null,
        IReadOnlyList<Vector2>? uvs = null,
        IReadOnlyList<Vector4>? tangents = null,
        IReadOnlyList<uint>? boneIndices = null,
        IReadOnlyList<float>? boneWeights = null,
        IReadOnlyList<uint>? shadowOpaqueIndices = null,
        IReadOnlyList<uint>? shadowAlphaTestIndices = null)
    {
        var vertexArray = vertices?.ToArray() ?? throw new ArgumentNullException(nameof(vertices));
        if (vertexArray.Length == 0)
        {
            throw new ArgumentException("Mesh must contain at least one vertex.", nameof(vertices));
        }

        var indexArray = indices?.ToArray() ?? throw new ArgumentNullException(nameof(indices));
        if (indexArray.Length == 0)
        {
            throw new ArgumentException("Mesh must contain at least one index.", nameof(indices));
        }

        Vector4[] tangentArray;
        if (tangents is not null)
        {
            if (tangents.Count != vertexArray.Length)
            {
                throw new ArgumentException("Tangent count must match vertex count.", nameof(tangents));
            }

            tangentArray = tangents.ToArray();
        }
        else
        {
            tangentArray = Enumerable.Repeat(new Vector4(1, 0, 0, 1), vertexArray.Length).ToArray();
        }

        Vector3[] normalArray;
        if (normals is not null)
        {
            if (normals.Count != vertexArray.Length)
            {
                throw new ArgumentException("Normal count must match vertex count.", nameof(normals));
            }

            normalArray = normals.ToArray();
        }
        else
        {
            normalArray = GenerateVertexNormals(vertexArray, indexArray);
        }

        Vector2[] uvArray;
        if (uvs is not null)
        {
            if (uvs.Count != vertexArray.Length)
            {
                throw new ArgumentException("UV count must match vertex count.", nameof(uvs));
            }

            uvArray = uvs.ToArray();
        }
        else
        {
            uvArray = Enumerable.Repeat(Vector2.Zero, vertexArray.Length).ToArray();
        }

        uint[]? boneIndexArray = null;
        float[]? boneWeightArray = null;
        if (boneIndices is not null && boneWeights is not null)
        {
            var expected = vertexArray.Length * InfluencesPerVertex;
            if (boneIndices.Count != expected || boneWeights.Count != expected)
            {
                throw new ArgumentException(
                    $"Skin influence arrays must hold {expected} entries ({InfluencesPerVertex} per vertex), " +
                    $"but hold {boneIndices.Count} indices and {boneWeights.Count} weights.",
                    nameof(boneIndices));
            }

            boneIndexArray = boneIndices.ToArray();
            boneWeightArray = boneWeights.ToArray();
        }
        else if (boneIndices is not null || boneWeights is not null)
        {
            throw new ArgumentException("Bone indices and bone weights must be supplied together.", nameof(boneIndices));
        }

        var shadowOpaqueIndexArray = ResolveShadowIndices(shadowOpaqueIndices, indexArray, vertexArray.Length);
        var shadowAlphaTestIndexArray = ResolveShadowIndices(shadowAlphaTestIndices, indexArray, vertexArray.Length);
        if (shadowAlphaTestIndexArray.AsSpan().SequenceEqual(shadowOpaqueIndexArray))
        {
            shadowAlphaTestIndexArray = shadowOpaqueIndexArray;
        }

        _cpuGeometry = new CpuGeometry
        {
            Vertices = vertexArray,
            Indices = indexArray,
            ShadowOpaqueIndices = shadowOpaqueIndexArray,
            ShadowAlphaTestIndices = shadowAlphaTestIndexArray,
            Normals = normalArray,
            Tangents = tangentArray,
            UVs = uvArray,
            BoneIndices = boneIndexArray,
            BoneWeights = boneWeightArray
        };
        _isSkinned = boneIndexArray is not null;
        VertexCount = vertexArray.Length;

        BoundingSphere = ComputeBoundingSphere(vertexArray);
        BoundingBox = ComputeBoundingBox(vertexArray);
    }

    /// <summary>
    /// Creates a per-instance skinned clone. The CPU-side geometry arrays are aliased rather than
    /// copied — every instance shares one bind pose, and only the GPU vertex range differs — so
    /// spawning a character does not duplicate its mesh in managed memory.
    /// </summary>
    private Mesh(Mesh source, float boundsExpansion)
    {
        _isSkinned = source._isSkinned;
        VertexCount = source.VertexCount;
        SkinningSource = source;

        // A deformed pose leaves the bind pose's bounds, and the exact per-frame bounds are not
        // known until after skinning has run on the GPU. Expanding is the conservative choice:
        // it costs some culling efficiency, where being too tight would pop limbs out of frame.
        BoundingSphere = new BoundingSphere(
            source.BoundingSphere.Center,
            source.BoundingSphere.Radius * boundsExpansion);
        BoundingBox = new Box
        {
            Center = source.BoundingBox.Center,
            Size = source.BoundingBox.Size * boundsExpansion
        };
    }

    /// <summary>Number of bone influences stored per vertex. Matches the skinning compute shader.</summary>
    public const int InfluencesPerVertex = 4;

    internal Mesh CreateSkinnedInstance(float boundsExpansion)
    {
        if (IsSkinned == false)
        {
            throw new InvalidOperationException("Only a skinned mesh can produce a skinned instance.");
        }

        if (IsSkinnedInstance)
        {
            throw new InvalidOperationException("A skinned instance cannot itself be instanced.");
        }

        return new Mesh(this, boundsExpansion);
    }


    /// <summary>
    /// Drops the CPU copy of the geometry once the renderer has uploaded it, when it can be rebuilt from
    /// <see cref="CpuGeometrySource"/>. Skinned meshes keep theirs: every spawned instance reads the bind pose.
    /// </summary>
    internal void ReleaseCpuGeometryAfterUpload()
    {
        if (CpuGeometrySource is null || _isSkinned || SkinningSource is not null)
        {
            return;
        }

        lock (_cpuGeometrySync)
        {
            _cpuGeometry = null;
        }
    }

    private CpuGeometry GetCpuGeometry()
    {
        if (SkinningSource is { } skinningSource)
        {
            return skinningSource.GetCpuGeometry();
        }

        var geometry = Volatile.Read(ref _cpuGeometry);
        if (geometry is not null)
        {
            return geometry;
        }

        lock (_cpuGeometrySync)
        {
            if (_cpuGeometry is not null)
            {
                return _cpuGeometry;
            }

            var source = CpuGeometrySource
                ?? throw new InvalidOperationException("Mesh geometry was released and has no source to reload it from.");
            var reloaded = source();
            if (reloaded.VertexCount != VertexCount)
            {
                throw new InvalidOperationException(
                    $"Reloaded mesh geometry has {reloaded.VertexCount} vertices where {VertexCount} were uploaded.");
            }

            // Kept from then on: a reader that needed it once, such as a mesh collider, often needs it again.
            Volatile.Write(ref _cpuGeometry, reloaded.GetCpuGeometry());

            return _cpuGeometry!;
        }
    }

    private static uint[] ResolveShadowIndices(IReadOnlyList<uint>? supplied, uint[] main, int vertexCount)
    {
        if (supplied is null || supplied.Count == 0) return main;
        if (supplied.Count != main.Length)
            throw new ArgumentException("Shadow index count must match the main triangle stream.", nameof(supplied));
        var indices = supplied.ToArray();
        foreach (var index in indices)
            if (index >= vertexCount)
                throw new ArgumentException("Shadow index is outside the vertex stream.", nameof(supplied));
        return indices.AsSpan().SequenceEqual(main) ? main : indices;
    }

    private static Vector3[] GenerateVertexNormals(Vector4[] vertices, uint[] indices)
    {
        var normals = new Vector3[vertices.Length];

        for (var i = 0; i < indices.Length; i += 3)
        {
            if (i + 2 >= indices.Length)
            {
                break;
            }

            var index0 = (int)indices[i];
            var index1 = (int)indices[i + 1];
            var index2 = (int)indices[i + 2];

            var p0 = ToVector3(vertices[index0]);
            var p1 = ToVector3(vertices[index1]);
            var p2 = ToVector3(vertices[index2]);

            var edge1 = p1 - p0;
            var edge2 = p2 - p0;

            var faceNormal = Vector3.Cross(edge1, edge2);
            if (faceNormal.LengthSquared() <= 0.0f)
            {
                continue;
            }

            normals[index0] += faceNormal;
            normals[index1] += faceNormal;
            normals[index2] += faceNormal;
        }

        for (var i = 0; i < normals.Length; i++)
        {
            var normal = normals[i];
            if (normal.LengthSquared() > 0.0f)
            {
                normals[i] = Vector3.Normalize(normal);
            }
            else
            {
                normals[i] = Vector3.UnitY;
            }
        }

        return normals;
    }

    private static Vector3 ToVector3(Vector4 vector)
    {
        return new Vector3(vector.X, vector.Y, vector.Z);
    }

    private static BoundingSphere ComputeBoundingSphere(Vector4[] vertices)
    {
        var min = ToVector3(vertices[0]);
        var max = min;

        for (var i = 1; i < vertices.Length; i++)
        {
            var point = ToVector3(vertices[i]);
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }

        var center = (min + max) * 0.5f;
        var radiusSquared = 0.0f;
        for (var i = 0; i < vertices.Length; i++)
        {
            var point = ToVector3(vertices[i]);
            var distanceSquared = Vector3.DistanceSquared(center, point);
            if (distanceSquared > radiusSquared)
            {
                radiusSquared = distanceSquared;
            }
        }

        return new BoundingSphere(center, MathF.Sqrt(radiusSquared));
    }

    private static Box ComputeBoundingBox(Vector4[] vertices)
    {
        var min = ToVector3(vertices[0]);
        var max = min;

        for (var i = 1; i < vertices.Length; i++)
        {
            var point = ToVector3(vertices[i]);
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }

        return new Box
        {
            Center = (min + max) * 0.5f,
            Size = max - min
        };
    }
}
