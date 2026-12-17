using System.Numerics;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Rendering;

internal static class GpuDrawClassification
{
	/// <summary>Reflection parity of the full world transform, including inherited scales.</summary>
	public static bool ReversesWinding(in Matrix4x4 world) => world.GetDeterminant() < 0.0f;

	/// <summary>
	/// The lane key a draw executes in. Material state is shared by rigid and skinned meshes, so a draw is only
	/// specialised by its mesh and transform after its material has been resolved to a bucket and sidedness.
	/// </summary>
	public static GpuDrawExecutionKey ResolveExecutionKey(
		GpuDrawKind drawKind,
		GpuDrawBucketId bucketId,
		GpuDrawSidedness sidedness,
		Mesh? mesh,
		in Matrix4x4 world)
	{
		var isSkinned = drawKind == GpuDrawKind.Mesh &&
		                bucketId != GpuDrawBucketId.AlphaBlend &&
		                bucketId != GpuDrawBucketId.Water &&
		                bucketId != GpuDrawBucketId.Impostor &&
		                mesh?.IsSkinned == true;

		var key = new GpuDrawExecutionKey(drawKind, bucketId, sidedness, isSkinned, ReversesWinding(world));
		if (key.ReverseWinding &&
		    GpuDrawExecutionLanes.TryGetDefinition(key, out _) == false)
		{
			// Lanes without a mirrored counterpart draw mirrored instances as they are; see GpuDrawExecutionLanes.
			return key with { ReverseWinding = false };
		}

		return key;
	}

	/// <summary>
	/// The bucket a terrain chunk draws in: the alpha-test bucket when holes cut through it, so only those chunks pay for
	/// discarding pixels, and its material's bucket otherwise.
	/// </summary>
	public static GpuDrawBucketId ResolveTerrainChunkBucketId(GpuDrawBucketId materialBucketId, in TerrainChunkInstanceData instanceData)
	{
		if (instanceData.HasHoles &&
		    materialBucketId == GpuDrawBucketId.Opaque)
		{
			return GpuDrawBucketId.AlphaTest;
		}

		return materialBucketId;
	}

	public static bool TryResolveBucketId(GpuDrawKind drawKind, Material material, out GpuDrawBucketId bucketId)
	{
		ArgumentNullException.ThrowIfNull(material);

		switch (drawKind)
		{
			case GpuDrawKind.Mesh:
				bucketId = ResolveMeshBucketId(material);
				return true;
			case GpuDrawKind.DebugPrimitive:
				bucketId = material.AlphaMode == AlphaMode.AlphaBlend
					? GpuDrawBucketId.AlphaBlend
					: GpuDrawBucketId.Opaque;
				return true;
			case GpuDrawKind.Terrain:
				bucketId = GpuDrawBucketId.Opaque;
				return true;
			default:
				bucketId = GpuDrawBucketId.Opaque;
				return false;
		}
	}

	private static GpuDrawBucketId ResolveMeshBucketId(Material material)
	{
		if (material.Water is not null)
		{
			return GpuDrawBucketId.Water;
		}

		if (material.Impostor is not null)
		{
			return GpuDrawBucketId.Impostor;
		}

		return GBufferDrawBuckets.ResolveBucketId(material.AlphaMode);
	}

	public static GpuDrawBucketId ResolveBucketId(GpuDrawKind drawKind, Material material)
	{
		if (TryResolveBucketId(drawKind, material, out var bucketId))
		{
			return bucketId;
		}

		throw new NotSupportedException($"Shared draw kind '{drawKind}' does not define bucket participation yet.");
	}

	/// <summary>
	/// Only mesh lanes have double-sided variants: terrain is a heightfield and debug primitives are
	/// closed hulls, so neither has a back face worth rasterising. Impostors only have a double-sided lane, since
	/// their card faces the view however its mesh is wound.
	/// </summary>
	public static GpuDrawSidedness ResolveSidedness(GpuDrawKind drawKind, Material material)
	{
		ArgumentNullException.ThrowIfNull(material);

		var doubleSided = material.DoubleSided || material.Impostor is not null;

		return drawKind == GpuDrawKind.Mesh && doubleSided
			? GpuDrawSidedness.DoubleSided
			: GpuDrawSidedness.SingleSided;
	}

	public static bool TryResolveExecutionLane(GpuDrawKind drawKind, Material material,
		out GpuDrawExecutionLaneDefinition laneDefinition)
	{
		ArgumentNullException.ThrowIfNull(material);

		if (TryResolveBucketId(drawKind, material, out var bucketId) == false)
		{
			laneDefinition = default;
			return false;
		}

		return GpuDrawExecutionLanes.TryGetDefinition(
			drawKind,
			bucketId,
			ResolveSidedness(drawKind, material),
			out laneDefinition);
	}

	public static GpuDrawExecutionLaneDefinition ResolveExecutionLane(GpuDrawKind drawKind, Material material)
	{
		if (TryResolveExecutionLane(drawKind, material, out var laneDefinition))
		{
			return laneDefinition;
		}

		throw new NotSupportedException(
			$"Shared draw kind '{drawKind}' does not define an execution lane for material '{material.ShaderPath}'.");
	}

	public static bool SupportsMeshBackedGeometry(GpuDrawKind drawKind) =>
		drawKind is GpuDrawKind.Mesh or GpuDrawKind.DebugPrimitive or GpuDrawKind.Terrain;

	public static bool SupportsTexturedPbrMaterialInterpretation(GpuDrawKind drawKind) => drawKind == GpuDrawKind.Mesh;

	public static bool SupportsUnlitTintMaterialInterpretation(GpuDrawKind drawKind) =>
		drawKind == GpuDrawKind.DebugPrimitive;

	public static bool SupportsTerrainMaterialInterpretation(GpuDrawKind drawKind) =>
		drawKind == GpuDrawKind.Terrain;
}
