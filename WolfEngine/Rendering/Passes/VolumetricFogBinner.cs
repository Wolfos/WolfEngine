using System.Numerics;
using WolfEngine.Mathematics;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// What <see cref="VolumetricFogBinner.Build"/> produced. The segments are the binner's own buffers, so they hold
/// this answer only until its next build.
/// </summary>
internal readonly record struct VolumetricFogBinningResult(
	ArraySegment<GpuFogVolumeData> Volumes,
	ArraySegment<GpuFogCellHeader> CellHeaders,
	ArraySegment<uint> VolumeIndices,
	Int3 CellGrid);

/// <summary>
/// Sorts fog volumes into macro cells of the froxel grid. It keeps its buffers from frame to frame, so binning
/// allocates nothing once they are big enough.
/// </summary>
internal sealed class VolumetricFogBinner
{
	public const int MacroCellSize = 4;

	private readonly record struct VolumeCells(uint VolumeIndex, Int3 Min, Int3 Max);

	private GpuFogVolumeData[] _volumes = Array.Empty<GpuFogVolumeData>();
	private VolumeCells[] _volumeCells = Array.Empty<VolumeCells>();
	private GpuFogCellHeader[] _headers = Array.Empty<GpuFogCellHeader>();
	private uint[] _cellCursors = Array.Empty<uint>();
	private uint[] _indices = Array.Empty<uint>();

	/// <param name="localVolumeDensityScale">
	/// Multiplies every volume's extinction; see <see cref="VolumetricFogConfig.LocalVolumeDensityScale"/>.
	/// </param>
	public VolumetricFogBinningResult Build(
		SceneDrawData sceneData,
		Int3 froxelGrid,
		float maxDistance,
		float localVolumeDensityScale = 1.0f)
	{
		var densityScale = float.IsFinite(localVolumeDensityScale) ? MathF.Max(localVolumeDensityScale, 0.0f) : 1.0f;
		var cellGrid = new Int3(
			DivideRoundUp(froxelGrid.X, MacroCellSize),
			DivideRoundUp(froxelGrid.Y, MacroCellSize),
			DivideRoundUp(froxelGrid.Z, MacroCellSize));
		var cellCount = cellGrid.X * cellGrid.Y * cellGrid.Z;
		EnsureLength(ref _volumes, sceneData.FogVolumes.Count);
		EnsureLength(ref _volumeCells, sceneData.FogVolumes.Count);
		EnsureLength(ref _headers, cellCount);
		EnsureLength(ref _cellCursors, cellCount);
		Array.Clear(_cellCursors, 0, cellCount);
		var near = MathF.Max(sceneData.NearPlane, 0.001f);
		var far = MathF.Max(maxDistance, near + 0.001f);

		// First count the volumes in each cell, then place each cell's indices after the cells before it.
		var volumeCount = 0;
		foreach (var packet in sceneData.FogVolumes)
		{
			var volume = packet.Volume;
			var localToWorld = Matrix4x4.CreateScale(volume.Size) * packet.Transform;
			if (Matrix4x4.Invert(localToWorld, out var worldToLocal) == false)
			{
				continue;
			}

			if (TryProjectBounds(sceneData, localToWorld, froxelGrid, near, far, out var min, out var max) == false)
			{
				continue;
			}

			var axisX = Vector3.TransformNormal(Vector3.UnitX, localToWorld).Length();
			var axisY = Vector3.TransformNormal(Vector3.UnitY, localToWorld).Length();
			var axisZ = Vector3.TransformNormal(Vector3.UnitZ, localToWorld).Length();
			var minimumSize = MathF.Max(MathF.Min(axisX, MathF.Min(axisY, axisZ)), 1e-4f);
			var normalizedBlend = Math.Clamp(volume.BlendDistance / minimumSize, 0.0f, 0.5f);
			var volumeIndex = (uint)volumeCount;
			_volumes[volumeCount] = new GpuFogVolumeData(
				worldToLocal,
				new Vector4(Vector3.Max(volume.Albedo, Vector3.Zero), MathF.Max(volume.Extinction, 0.0f) * densityScale),
				new Vector4(Math.Clamp(volume.Anisotropy, -0.95f, 0.95f), normalizedBlend, (float)volume.Shape, 0.0f));

			var minCell = new Int3(min.X / MacroCellSize, min.Y / MacroCellSize, min.Z / MacroCellSize);
			var maxCell = new Int3(max.X / MacroCellSize, max.Y / MacroCellSize, max.Z / MacroCellSize);
			_volumeCells[volumeCount] = new VolumeCells(volumeIndex, minCell, maxCell);
			volumeCount++;
			for (var z = minCell.Z; z <= maxCell.Z; z++)
			{
				for (var y = minCell.Y; y <= maxCell.Y; y++)
				{
					for (var x = minCell.X; x <= maxCell.X; x++)
					{
						_cellCursors[x + cellGrid.X * (y + cellGrid.Y * z)]++;
					}
				}
			}
		}

		var indexCount = 0u;
		for (var i = 0; i < cellCount; i++)
		{
			var count = _cellCursors[i];
			_headers[i] = new GpuFogCellHeader(indexCount, count);
			_cellCursors[i] = indexCount;
			indexCount += count;
		}

		EnsureLength(ref _indices, (int)indexCount);
		for (var v = 0; v < volumeCount; v++)
		{
			var cells = _volumeCells[v];
			for (var z = cells.Min.Z; z <= cells.Max.Z; z++)
			{
				for (var y = cells.Min.Y; y <= cells.Max.Y; y++)
				{
					for (var x = cells.Min.X; x <= cells.Max.X; x++)
					{
						var cellIndex = x + cellGrid.X * (y + cellGrid.Y * z);
						_indices[_cellCursors[cellIndex]++] = cells.VolumeIndex;
					}
				}
			}
		}

		return new VolumetricFogBinningResult(
			new ArraySegment<GpuFogVolumeData>(_volumes, 0, volumeCount),
			new ArraySegment<GpuFogCellHeader>(_headers, 0, cellCount),
			new ArraySegment<uint>(_indices, 0, (int)indexCount),
			cellGrid);
	}

	private static void EnsureLength<T>(ref T[] buffer, int length)
	{
		if (buffer.Length < length)
		{
			buffer = new T[Math.Max(length, buffer.Length * 2)];
		}
	}

	private static bool TryProjectBounds(
		SceneDrawData sceneData,
		Matrix4x4 localToWorld,
		Int3 grid,
		float near,
		float far,
		out Int3 min,
		out Int3 max)
	{
		var minNdc = new Vector2(float.PositiveInfinity);
		var maxNdc = new Vector2(float.NegativeInfinity);
		var minDepth = float.PositiveInfinity;
		var maxDepth = float.NegativeInfinity;
		var crossesNear = false;
		for (var z = 0; z < 2; z++)
		for (var y = 0; y < 2; y++)
		for (var x = 0; x < 2; x++)
		{
			var local = new Vector3(x - 0.5f, y - 0.5f, z - 0.5f);
			var absolute = Vector3.Transform(local, localToWorld);
			var relative = absolute - sceneData.CameraOrigin;
			var view = Vector3.Transform(relative, sceneData.ViewMatrix);
			minDepth = MathF.Min(minDepth, view.Z);
			maxDepth = MathF.Max(maxDepth, view.Z);
			if (view.Z <= near)
			{
				crossesNear = true;
				continue;
			}
			var clip = Vector4.Transform(new Vector4(relative, 1.0f), sceneData.UnjitteredViewProjection);
			if (MathF.Abs(clip.W) <= 1e-6f) continue;
			var ndc = new Vector2(clip.X, clip.Y) / clip.W;
			minNdc = Vector2.Min(minNdc, ndc);
			maxNdc = Vector2.Max(maxNdc, ndc);
		}

		if (maxDepth < near || minDepth > far)
		{
			min = max = default;
			return false;
		}

		if (crossesNear || !float.IsFinite(minNdc.X))
		{
			minNdc = new Vector2(-1.0f);
			maxNdc = new Vector2(1.0f);
		}
		if (maxNdc.X < -1.0f || minNdc.X > 1.0f || maxNdc.Y < -1.0f || minNdc.Y > 1.0f)
		{
			min = max = default;
			return false;
		}

		var minX = Math.Clamp((int)MathF.Floor((minNdc.X * 0.5f + 0.5f) * grid.X), 0, grid.X - 1);
		var maxX = Math.Clamp((int)MathF.Floor((maxNdc.X * 0.5f + 0.5f) * grid.X), 0, grid.X - 1);
		// Froxel Y follows screen UV (origin top-left), so the top NDC edge maps to the lowest row.
		var minY = Math.Clamp((int)MathF.Floor((0.5f - maxNdc.Y * 0.5f) * grid.Y), 0, grid.Y - 1);
		var maxY = Math.Clamp((int)MathF.Floor((0.5f - minNdc.Y * 0.5f) * grid.Y), 0, grid.Y - 1);
		var minZ = DepthToSlice(MathF.Max(minDepth, near), near, far, grid.Z);
		var maxZ = DepthToSlice(MathF.Min(maxDepth, far), near, far, grid.Z);
		min = new Int3(Math.Min(minX, maxX), Math.Min(minY, maxY), Math.Min(minZ, maxZ));
		max = new Int3(Math.Max(minX, maxX), Math.Max(minY, maxY), Math.Max(minZ, maxZ));
		return true;
	}

	public static int DepthToSlice(float depth, float near, float far, int sliceCount)
	{
		var normalized = MathF.Log(Math.Clamp(depth, near, far) / near) / MathF.Log(far / near);
		return Math.Clamp((int)MathF.Floor(normalized * sliceCount), 0, sliceCount - 1);
	}

	private static int DivideRoundUp(int value, int divisor) => (value + divisor - 1) / divisor;
}
