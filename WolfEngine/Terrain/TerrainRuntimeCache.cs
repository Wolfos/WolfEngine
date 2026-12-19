using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Profiling;
using WolfEngine.Rendering;

namespace WolfEngine;

internal sealed class TerrainRuntimeCache
{
	// Reused every frame: a terrain has thousands of chunks, so a new list each time is large-object-heap garbage.
	private readonly List<TerrainChunkDrawRecord> _records = new();

	public void CollectSharedTerrain(
		RenderGraph renderGraph,
		World world,
		Entity entity,
		ref TerrainComponent component,
		in WorldTransform transform,
		Vector3 cameraOrigin,
		GpuDrawDatabase gpuDrawDatabase)
	{
		ArgumentNullException.ThrowIfNull(renderGraph);
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(gpuDrawDatabase);
		var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(world, entity);
		bool built;
		using (FrameProfiler.Instance.Measure("Build terrain runtime"))
		{
			built = runtime.EnsureBuilt(component);
		}

		runtime.ReleasePendingMeshResources(renderGraph);
		if (built == false)
		{
			return;
		}

		var material = ResolveTerrainMaterial(ref component, renderGraph);
		var records = _records;
		records.Clear();
		using (FrameProfiler.Instance.Measure("Collect terrain chunks"))
		{
			runtime.CollectChunkDrawRecords(renderGraph, material, cameraOrigin, transform.LocalToWorld, records);
		}

		using var touch = FrameProfiler.Instance.Measure("Touch terrain chunks");
		for (var i = 0; i < records.Count; i++)
		{
			var record = records[i];
			gpuDrawDatabase.TouchTerrainChunk(
				entity,
				record.ChunkIndex,
				record.Mesh,
				record.Material,
				record.LocalBounds,
				record.InstanceData,
				record.Surface,
				record.RayTracingChunk,
				record.WorldTransform);
		}

		records.Clear();
	}

	private static Material ResolveTerrainMaterial(ref TerrainComponent component, RenderGraph renderGraph)
	{
		ArgumentNullException.ThrowIfNull(renderGraph);

		component.Material ??= CreateTerrainMaterial();
		renderGraph.EnsureMaterialResources(component.Material);
		return component.Material;
	}

	private static Material CreateTerrainMaterial()
	{
		return new Material("__terrain__")
		{
			Color = ColorRGBA.White,
			AlphaMode = AlphaMode.Opaque,
			AlphaCutoff = 0.0f,
			MetallicFactor = 0.0f,
			RoughnessFactor = 1.0f,
			EmissiveFactor = Vector3.Zero,
			EmissiveIntensity = 0.0f
		};
	}
}
