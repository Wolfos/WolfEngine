using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UI;

internal sealed record PenSettings
{
	public bool Paint = true;
	public bool Sculpt;
	public bool Foliage;
	public bool Yaw = true;
	public float Width = 3.5f;
	public float Feather = 0.6f;
	public float Irregularity = 0.1f;
	public float Shoulder = 2;
	public float Strength = 1;
	public float Spacing = 7;
	public float Offset = 3.5f;
	public float Jitter = 0.15f;
	public float ScaleVariation = 0.2f;
	public int Side;
	public int Seed = 17;
	public int Layer = 1;
	public Guid Type;

	// Slider text input and hand-edited preset files can bypass slider bounds.
	public void Clamp()
	{
		Width = Math.Clamp(Width, 0.25f, 20);
		Feather = Math.Clamp(Feather, 0, 5);
		Shoulder = Math.Clamp(Shoulder, 0, 10);
		Strength = Math.Clamp(Strength, 0, 1);
		Irregularity = Math.Clamp(Irregularity, 0, 0.4f);
		Spacing = Math.Clamp(Spacing, 0.5f, 40);
		Offset = Math.Clamp(Offset, 0, 25);
		Jitter = Math.Clamp(Jitter, 0, 0.75f);
		ScaleVariation = Math.Clamp(ScaleVariation, 0, 0.75f);
		Side = Math.Clamp(Side, 0, 2);
	}
}

internal readonly record struct PenPlant(Vector2 Position, float Scale, float Yaw);

internal readonly record struct PenPixel(float Distance, float Weight, float Height)
{
	public ushort BlendHeight(int currentHeight, float heightScale, float strength)
	{
		float target = Math.Clamp(Height / heightScale, 0, 1) * ushort.MaxValue;

		return (ushort)MathF.Round(float.Lerp(currentHeight, target, Weight * strength));
	}

	public void PaintLayer(TerrainTile tile, int localX, int localZ, int layer)
	{
		var indices = tile.LayerIndexMap.MipLevels[0].Data;
		var weights = tile.LayerWeightMap.MipLevels[0].Data;
		int pixelIndex = localZ * tile.LayerMapWidth + localX;
		int delta = (int)MathF.Round(Weight * byte.MaxValue);
		TerrainAuthoringService.ApplyLayerDelta(indices, weights, pixelIndex, (byte)layer, delta);
	}
}

internal static class TerrainPenPath
{
	public static Vector2 XZ(Vector3 v) => new(v.X, v.Z);

	public static float HalfWidth(PenSettings settings, float distance)
	{
		float broadVariation = 0.65f * MathF.Sin(distance * 0.83f + settings.Seed);
		float fineVariation = 0.35f * MathF.Sin(distance * 2.43f);
		float variation = settings.Irregularity * (broadVariation + fineVariation);

		return settings.Width * 0.5f * (1 + variation);
	}
	public static List<PenPlant> Plants(SplineSamples curve, PenSettings settings)
	{
		var plants = new List<PenPlant>();

		if (settings.Foliage == false || curve.Count < 2)
		{
			return plants;
		}

		var random = new Random(settings.Seed);
		float RandomSigned() => 2 * random.NextSingle() - 1;
		float NextSpacing() => MathF.Max(0.25f, settings.Spacing * (1 + RandomSigned() * settings.Jitter));

		foreach (var side in new[] { -1, 1 })
		{
			if ((settings.Side == 1 && side > 0) || (settings.Side == 2 && side < 0))
			{
				continue;
			}

			for (float distance = 0; distance <= curve.Length; distance += NextSpacing())
			{
				var ahead = curve.GetPosition(Math.Min(curve.Length, distance + 0.25f));
				var behind = curve.GetPosition(Math.Max(0, distance - 0.25f));
				var tangent = XZ(ahead - behind);

				if (tangent.LengthSquared() < 1e-8f)
				{
					continue;
				}

				var right = Vector2.Normalize(new Vector2(tangent.Y, -tangent.X));
				var position = XZ(curve.GetPosition(distance)) + right * (settings.Offset * side);
				float scale = 1 + RandomSigned() * settings.ScaleVariation;
				float yaw = settings.Yaw ? random.NextSingle() * MathF.Tau : 0;
				plants.Add(new PenPlant(position, scale, yaw));
			}

			if (settings.Offset == 0)
			{
				break;
			}
		}

		return plants;
	}

	public static Dictionary<(
		int X,
		int Z),
		PenPixel> HeightSamples(SplineSamples curve,
		PenSettings settings,
		TerrainTileLayout layout)
	{
		var origin = layout.GetTileMinCorner(TerrainTileCoordinate.Origin);

		return Rasterize(curve, settings, origin, layout.SampleSpacing, settings.Shoulder);
	}

	public static Dictionary<(
		int X,
		int Z),
		PenPixel> LayerTexels(SplineSamples curve,
		PenSettings settings,
		TerrainTileLayout layout)
	{
		// Layer coverage is sampled at texel centres, heights at grid vertices.
		var origin = layout.GetTileMinCorner(TerrainTileCoordinate.Origin);
		var step = layout.TileSizeMeters / new Vector2(layout.LayerMapWidth, layout.LayerMapHeight);

		return Rasterize(curve, settings, origin + step * 0.5f, step, settings.Feather);
	}

	// Rasterize in the virtual grid so shared height samples are written once. Nearest
	// segment wins, avoiding additive brush buildup on tight bends and at slow drags.
	public static Dictionary<(
		int X,
		int Z),
		PenPixel> Rasterize(SplineSamples curve,
		PenSettings settings,
		Vector2 origin,
		Vector2 step,
		float feather)
	{
		var pixels = new Dictionary<(int, int), PenPixel>();
		var extent = new Vector2(settings.Width * 0.5f * (1 + settings.Irregularity) + feather);

		for (int i = 1; i < curve.Count; i++)
		{
			var segmentStart = curve.Positions[i - 1];
			var segmentEnd = curve.Positions[i];
			var start = XZ(segmentStart);
			var end = XZ(segmentEnd);
			var delta = end - start;
			float lengthSquared = delta.LengthSquared();

			if (lengthSquared < 1e-10f)
			{
				continue;
			}

			var min = (Vector2.Min(start, end) - extent - origin) / step;
			var max = (Vector2.Max(start, end) + extent - origin) / step;

			for (int z = (int)MathF.Ceiling(min.Y); z <= max.Y; z++)
			{
				for (int x = (int)MathF.Ceiling(min.X); x <= max.X; x++)
				{
					var point = origin + new Vector2(x, z) * step;
					float t = Math.Clamp(Vector2.Dot(point - start, delta) / lengthSquared, 0, 1);
					float distance = Vector2.Distance(point, start + t * delta);

					if (pixels.TryGetValue((x, z), out var nearest) && nearest.Distance <= distance)
					{
						continue;
					}

					float distanceAlongCurve = float.Lerp(curve.Distances[i - 1], curve.Distances[i], t);
					float edgeDistance = distance - HalfWidth(settings, distanceAlongCurve);

					if (edgeDistance > feather)
					{
						continue;
					}

					float falloff = Math.Clamp(edgeDistance / Math.Max(0.0001f, feather), 0, 1);
					float weight = 1 - falloff * falloff * (3 - 2 * falloff);
					float height = float.Lerp(segmentStart.Y, segmentEnd.Y, t);
					pixels[(x, z)] = new PenPixel(distance, weight, height);
				}
			}
		}

		return pixels;
	}
}

internal sealed partial class TerrainAuthoringService
{
	internal void ApplyPath(
		EditorScene scene,
		Entity entity,
		SplineSamples path,
		PenSettings settings,
		bool sculpt)
	{
		var request = new TerrainBrushStrokeRequest(
			sculpt ? TerrainAuthoringSurfaceTarget.Heightmap : TerrainAuthoringSurfaceTarget.LayerMaps,
			sculpt ? TerrainBrushOperation.Flatten : TerrainBrushOperation.PaintLayer,
			new TerrainBrushSettings(settings.Width / 2, 1, 1, settings.Layer, null));

		if (BeginStroke(scene, entity, request) == false)
		{
			throw new InvalidOperationException("The terrain is not editable.");
		}

		try
		{
			var stroke = _activeStroke!;

			if (sculpt)
			{
				float heightScale = scene.World.GetComponent<TerrainComponent>(entity).GetResolvedHeightScale();
				SculptPath(stroke, path, settings, heightScale);
			}
			else
			{
				PaintPath(stroke, path, settings);
			}

			EndStroke();
		}
		catch
		{
			CancelStroke();
			throw;
		}
	}

	private static void SculptPath(
		StrokeState stroke,
		SplineSamples path,
		PenSettings settings,
		float heightScale)
	{
		var heights = stroke.Heights!;
		Span<int> sample = stackalloc int[1];

		foreach (var ((x, z), pixel) in TerrainPenPath.HeightSamples(path, settings, stroke.Layout))
		{
			heights.Read(x, z, 1, 1, sample);

			if (sample[0] == TerrainStrokeHeightfield.Missing)
			{
				continue;
			}

			sample[0] = pixel.BlendHeight(sample[0], heightScale, settings.Strength);
			heights.Write(x, z, 1, 1, sample);
		}
	}

	private static void PaintPath(StrokeState stroke, SplineSamples path, PenSettings settings)
	{
		foreach (var ((x, z), pixel) in TerrainPenPath.LayerTexels(path, settings, stroke.Layout))
		{
			var (coordinate, localX, localZ) = stroke.Layout.GetTileStoringGlobalLayerTexel(x, z);

			if (stroke.TerrainAsset.TryGetTile(coordinate, out var tile) == false)
			{
				continue;
			}

			stroke.CaptureLayerBefore(tile);
			pixel.PaintLayer(tile, localX, localZ, stroke.Request.Settings.LayerIndex);
		}
	}
}
