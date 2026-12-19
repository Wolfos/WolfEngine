using System.Numerics;

namespace WolfEngine.Rendering.Abstraction;

internal interface IGfxBottomLevelAccelerationStructure : IGfxResource
{
	BottomLevelAccelerationStructureDescriptor Descriptor { get; }

	/// <summary>
	/// Where the structure is in being compacted: a compactable structure is built at its largest size, and once its
	/// build has finished on the GPU it can be copied into the smaller size the build reports.
	/// </summary>
	AccelerationStructureCompactionState CompactionState => AccelerationStructureCompactionState.NotCompactable;

	/// <summary>The bytes a compacted copy takes, known once <see cref="CompactionState"/> is Ready; otherwise 0.</summary>
	ulong CompactedSizeInBytes => 0;
}

internal enum AccelerationStructureCompactionState
{
	/// <summary>Not built to be compacted, or freed.</summary>
	NotCompactable,

	/// <summary>Its last build has not finished on the GPU, so its compacted size is not known yet.</summary>
	Pending,

	/// <summary>Its compacted size is known: IGfxCommandList.CompactBottomLevelAccelerationStructure can move it.</summary>
	Ready,

	/// <summary>Already moved into its compacted size, until it is built again.</summary>
	Compacted
}

internal interface IGfxTopLevelAccelerationStructure : IGfxResource
{
	TopLevelAccelerationStructureDescriptor Descriptor { get; }
}

internal readonly struct BottomLevelAccelerationStructureDescriptor
{
	public BottomLevelAccelerationStructureDescriptor(
		IGfxBuffer vertexBuffer,
		ulong vertexBufferOffsetBytes,
		uint vertexStrideBytes,
		uint vertexCount,
		IGfxBuffer indexBuffer,
		ulong indexBufferOffsetBytes,
		uint indexCount,
		bool allowCompaction = false,
		bool allowUpdate = false)
	{
		if (allowCompaction && allowUpdate)
		{
			throw new ArgumentException("A structure is either compacted or refitted, not both: a compacted one is too small to refit in place.");
		}

		VertexBuffer = vertexBuffer ?? throw new ArgumentNullException(nameof(vertexBuffer));
		VertexBufferOffsetBytes = vertexBufferOffsetBytes;
		VertexStrideBytes = vertexStrideBytes;
		VertexCount = vertexCount;
		IndexBuffer = indexBuffer ?? throw new ArgumentNullException(nameof(indexBuffer));
		IndexBufferOffsetBytes = indexBufferOffsetBytes;
		IndexCount = indexCount;
		AllowCompaction = allowCompaction;
		AllowUpdate = allowUpdate;
	}

	public IGfxBuffer VertexBuffer { get; }
	public ulong VertexBufferOffsetBytes { get; }
	public uint VertexStrideBytes { get; }
	public uint VertexCount { get; }
	public IGfxBuffer IndexBuffer { get; }
	public ulong IndexBufferOffsetBytes { get; }
	public uint IndexCount { get; }
	public uint TriangleCount => IndexCount / 3;

	/// <summary>
	/// Whether the structure may be compacted after it is built. Only for geometry that is built rarely: a compacted
	/// structure is built again at its full size, so compacting one rebuilt every frame, such as a skinned mesh's,
	/// only costs copies.
	/// </summary>
	public bool AllowCompaction { get; }

	/// <summary>
	/// Whether the structure may be refitted to moved vertices after it is built, through
	/// IGfxCommandList.RefitBottomLevelAccelerationStructure. For geometry whose vertices move every frame while its
	/// triangles stay the same, such as a skinned mesh's: a refit only updates the bounds of the tree the build made,
	/// which costs a fraction of building it again.
	/// </summary>
	public bool AllowUpdate { get; }
}

internal readonly struct TopLevelAccelerationStructureDescriptor
{
	public TopLevelAccelerationStructureDescriptor(uint maxInstanceCount)
	{
		if (maxInstanceCount == 0)
		{
			throw new ArgumentOutOfRangeException(nameof(maxInstanceCount), "TLAS instance capacity must be greater than zero.");
		}

		MaxInstanceCount = maxInstanceCount;
	}

	public uint MaxInstanceCount { get; }
}

internal readonly struct RayTracingInstanceDescription
{
	public RayTracingInstanceDescription(
		uint instanceIndex,
		IGfxBottomLevelAccelerationStructure accelerationStructure,
		Matrix4x4 transform,
		uint mask = 0xFF,
		bool active = true,
		bool opaque = true)
	{
		InstanceIndex = instanceIndex;
		AccelerationStructure = accelerationStructure ?? throw new ArgumentNullException(nameof(accelerationStructure));
		Transform = transform;
		Mask = mask;
		Active = active;
		Opaque = opaque;
	}

	public uint InstanceIndex { get; }
	public IGfxBottomLevelAccelerationStructure AccelerationStructure { get; }
	public Matrix4x4 Transform { get; }
	public uint Mask { get; }
	public bool Active { get; }

	/// <summary>
	/// False forces the instance's triangles to be non-opaque, so a ray query reports each hit on them as a
	/// candidate for the shader to accept or reject, such as by alpha testing. Traversal that forces opacity
	/// treats them as opaque regardless.
	/// </summary>
	public bool Opaque { get; }
}
