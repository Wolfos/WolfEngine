using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Editor.UnityImport;

/// <summary>A water body rebuilt from an exported water surface, in world space.</summary>
/// <param name="Points">
/// A river's centreline downstream, or a lake's outline at height zero, with the water channels; they become the
/// body's <see cref="Spline"/>.
/// </param>
/// <param name="Origin">Where the body's entity goes: the origin for a river, the surface height for a lake.</param>
internal sealed record UnityWaterBodyPlan(
	string Name,
	WaterBodyKind Kind,
	WaterBodyPoint[] Points,
	Vector3 Origin,
	string? Material);

/// <summary>How a Unity water material becomes a WolfEngine Water material.</summary>
public sealed record UnityWaterMaterialPlan(
	string Name,
	Vector3 ScatterColor,
	WaterMaterialSettings Water,
	float NormalScale,
	float Roughness,
	string? NormalPath,
	string? FoamPath,
	IReadOnlyList<string> Approximations);

/// <summary>
/// Rebuilds water bodies from the surfaces a Unity water tool generated. R.A.M. builds a river as a strip of rows across
/// its spline, so each row gives a centreline point, its width and its height; a lake is a flat triangulated polygon,
/// whose boundary is the outline. The tool's own spline points are not in a package without its scripts, so the rows
/// stand in for them, one point each.
/// </summary>
internal static class UnityWaterConversion
{
	/// <summary>Flow on level water, in metres per second; steeper stretches run faster.</summary>
	private const float LevelFlowSpeed = 0.6f;
	private const float SlopeFlowSpeed = 4.0f;
	private const float MaxFlowSpeed = 6.0f;

	/// <summary>
	/// How far along the river, either way, a point's slope is measured over, in metres. A strip's rows are under a metre
	/// apart and their heights carry the tool's ripples, so the slope from one row to the next is mostly noise.
	/// </summary>
	private const float SlopeWindowMeters = 3.0f;

	/// <summary>
	/// Rapids foam from this slope and fully from the next; R.A.M. marks them with cascade textures instead. Steeper
	/// stretches foam anyway, from the water shader's own steepness foam.
	/// </summary>
	private const float RapidsFoamStartDegrees = 6.0f;
	private const float RapidsFoamFullDegrees = 20.0f;

	/// <summary>
	/// Gives <paramref name="entity"/> the water body <paramref name="plan"/> describes: a <see cref="WaterBody"/> with
	/// the Water material, and a <see cref="Spline"/> through its points with the water channels. A lake's spline is
	/// closed and straight from point to point, since its points are the surface's own outline.
	/// </summary>
	public static void AddBody(World world, Entity entity, UnityWaterBodyPlan plan, Guid materialId)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(plan);

		world.AddComponent(entity, WaterBody.CreateSpline(plan.Kind, plan.Points));
		world.AddComponent(entity, new WaterBody
		{
			Kind = plan.Kind,
			Material = new AssetRef<Material> { NodeId = materialId }
		});
	}

	public static bool IsWaterShader(string? shader)
	{
		return shader is not null && shader.Contains("/Water/", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// A river from a strip of rows, or a lake from a flat mesh, or null with <paramref name="reason"/> when the surface
	/// is neither.
	/// </summary>
	public static UnityWaterBodyPlan? Describe(UnityWaterSurfaceExport surface, out string reason)
	{
		ArgumentNullException.ThrowIfNull(surface);

		var positions = ReadPositions(surface.Positions);
		if (positions.Length < 3 || surface.Indices.Length < 3)
		{
			reason = "it has no triangles";
			return null;
		}

		var minY = positions.Min(position => position.Y);
		var maxY = positions.Max(position => position.Y);
		if (maxY - minY < 0.01f)
		{
			return DescribeLake(surface, positions, out reason);
		}

		return DescribeRiver(surface, positions, out reason);
	}

	/// <summary>
	/// The Water material for a Unity water material. R.A.M.'s shallow colour is the light the water scatters, and its
	/// deep colour what is left at depth, so the channels the deep colour has least of are the ones absorbed most.
	/// </summary>
	public static UnityWaterMaterialPlan DescribeMaterial(string name, string? shader, IReadOnlyDictionary<string, JsonElement> properties)
	{
		ArgumentNullException.ThrowIfNull(properties);

		var approximations = new List<string>();
		var shallow = ReadColor(properties, "_ShalowColor") ?? new Vector3(0.02f, 0.03f, 0.03f);
		var deep = ReadColor(properties, "_DeepColor") ?? new Vector3(0.002f, 0.003f, 0.009f);
		var swamp = shader?.Contains("Swamp", StringComparison.OrdinalIgnoreCase) == true;

		// Murky swamp water absorbs within a metre or two; river and lake water over several.
		var clarity = swamp ? 1.5f : 0.5f;
		var deepMax = Math.Max(Math.Max(deep.X, deep.Y), Math.Max(deep.Z, 1e-6f));
		var deepShape = deep / deepMax;
		var absorption = clarity * (Vector3.One - deepShape + new Vector3(0.15f));
		approximations.Add("absorption estimated from the deep colour; R.A.M. fades to it by depth instead");

		var water = new WaterMaterialSettings
		{
			AbsorptionPerMeter = absorption,
			FoamAmount = swamp ? 0.2f : 1.0f,
			NormalTilingMeters = 4.0f,
			RefractionStrength = 0.03f,
			ShoreFadeMeters = 0.3f,
			FlowNormalStrength = 0.5f
		};

		var normalPath = ReadPath(properties, "_WaterNormal") ?? ReadPath(properties, "_SlowWaterNormal");
		var foamPath = ReadPath(properties, "_Foam");
		if (ReadPath(properties, "_DetailAlbedo") is not null)
		{
			approximations.Add("floating detail (duckweed, algae) is not drawn");
		}

		approximations.Add("R.A.M.'s cascade, tessellation and wind ripple settings have no counterpart");

		return new UnityWaterMaterialPlan(
			name,
			shallow,
			water,
			swamp ? 0.3f : 0.6f,
			0.05f,
			normalPath,
			foamPath,
			approximations);
	}

	private static UnityWaterBodyPlan? DescribeRiver(UnityWaterSurfaceExport surface, Vector3[] positions, out string reason)
	{
		// A strip's first triangle joins the first vertex to the first of the next row.
		var rowWidth = surface.Indices[1];
		if (rowWidth < 2 || positions.Length % rowWidth != 0 || positions.Length / rowWidth < 2)
		{
			reason = $"it is not a strip of rows ({positions.Length} vertices, first triangle reaches vertex {rowWidth})";
			return null;
		}

		var rowCount = positions.Length / rowWidth;
		var points = new WaterBodyPoint[rowCount];
		for (var row = 0; row < rowCount; row++)
		{
			var first = positions[row * rowWidth];
			var last = positions[(row * rowWidth) + rowWidth - 1];
			var height = 0.0f;
			for (var column = 0; column < rowWidth; column++)
			{
				height += positions[(row * rowWidth) + column].Y;
			}

			var centre = (first + last) * 0.5f;
			points[row] = new WaterBodyPoint
			{
				Position = new Vector3(centre.X, height / rowWidth, centre.Z),
				Width = Vector2.Distance(new Vector2(first.X, first.Z), new Vector2(last.X, last.Z)),
				Foam = 0.0f
			};
		}

		// Rivers run downhill; a level one keeps the tool's order.
		if (points[0].Position.Y < points[^1].Position.Y)
		{
			Array.Reverse(points);
		}

		var distances = new float[points.Length];
		for (var i = 1; i < points.Length; i++)
		{
			distances[i] = distances[i - 1] + Vector3.Distance(points[i - 1].Position, points[i].Position);
		}

		for (var i = 0; i < points.Length; i++)
		{
			// At least the neighbours, however far apart the points are.
			var first = Math.Max(0, i - 1);
			while (first > 0 && distances[i] - distances[first - 1] <= SlopeWindowMeters)
			{
				first--;
			}

			var last = Math.Min(points.Length - 1, i + 1);
			while (last < points.Length - 1 && distances[last + 1] - distances[i] <= SlopeWindowMeters)
			{
				last++;
			}

			var run = points[last].Position - points[first].Position;
			var length = run.Length();
			var sine = length > 1e-4f ? Math.Clamp(-run.Y / length, 0.0f, 1.0f) : 0.0f;
			var degrees = MathF.Asin(sine) * 180.0f / MathF.PI;
			points[i].FlowSpeed = Math.Min(MaxFlowSpeed, LevelFlowSpeed + (SlopeFlowSpeed * sine));
			points[i].Foam = SmoothStep(RapidsFoamStartDegrees, RapidsFoamFullDegrees, degrees);
		}

		reason = string.Empty;
		return new UnityWaterBodyPlan(surface.Name, WaterBodyKind.River, points, Vector3.Zero, surface.Material);
	}

	private static UnityWaterBodyPlan? DescribeLake(UnityWaterSurfaceExport surface, Vector3[] positions, out string reason)
	{
		var outline = FindOutline(positions, surface.Indices);
		if (outline.Count < 3)
		{
			reason = "its boundary is not a closed loop";
			return null;
		}

		var height = positions.Average(position => position.Y);
		var points = outline
			.Select(point => new WaterBodyPoint { Position = new Vector3(point.X, 0.0f, point.Y) })
			.ToArray();

		reason = string.Empty;
		return new UnityWaterBodyPlan(surface.Name, WaterBodyKind.Lake, points, new Vector3(0.0f, height, 0.0f), surface.Material);
	}

	/// <summary>
	/// The longest boundary loop of a triangle mesh in XZ: vertices are welded by position, since a polygon's triangles
	/// may not share them, and an edge only one triangle uses is on the boundary.
	/// </summary>
	public static List<Vector2> FindOutline(IReadOnlyList<Vector3> positions, IReadOnlyList<int> indices)
	{
		var welded = new Dictionary<(long X, long Z), int>();
		var weldedPoints = new List<Vector2>();
		var remap = new int[positions.Count];
		for (var i = 0; i < positions.Count; i++)
		{
			var key = ((long)MathF.Round(positions[i].X * 1000.0f), (long)MathF.Round(positions[i].Z * 1000.0f));
			if (welded.TryGetValue(key, out var index) == false)
			{
				index = weldedPoints.Count;
				welded.Add(key, index);
				weldedPoints.Add(new Vector2(positions[i].X, positions[i].Z));
			}

			remap[i] = index;
		}

		var edgeUses = new Dictionary<(int, int), int>();
		var directed = new List<(int From, int To)>();
		for (var i = 0; i + 2 < indices.Count; i += 3)
		{
			for (var corner = 0; corner < 3; corner++)
			{
				var from = remap[indices[i + corner]];
				var to = remap[indices[i + ((corner + 1) % 3)]];
				if (from == to)
				{
					continue;
				}

				var key = from < to ? (from, to) : (to, from);
				edgeUses[key] = edgeUses.GetValueOrDefault(key) + 1;
				directed.Add((from, to));
			}
		}

		var next = new Dictionary<int, int>();
		foreach (var (from, to) in directed)
		{
			var key = from < to ? (from, to) : (to, from);
			if (edgeUses[key] == 1)
			{
				next.TryAdd(from, to);
			}
		}

		var best = new List<Vector2>();
		var visited = new HashSet<int>();
		foreach (var start in next.Keys)
		{
			if (visited.Contains(start))
			{
				continue;
			}

			var loop = new List<Vector2>();
			var current = start;
			while (visited.Add(current) && next.TryGetValue(current, out var following))
			{
				loop.Add(weldedPoints[current]);
				current = following;
			}

			if (current == start && loop.Count > best.Count)
			{
				best = loop;
			}
		}

		return best;
	}

	private static float SmoothStep(float edge0, float edge1, float value)
	{
		var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0.0f, 1.0f);

		return t * t * (3.0f - (2.0f * t));
	}

	private static Vector3[] ReadPositions(float[] values)
	{
		var positions = new Vector3[values.Length / 3];
		for (var i = 0; i < positions.Length; i++)
		{
			positions[i] = new Vector3(values[i * 3], values[(i * 3) + 1], values[(i * 3) + 2]);
		}

		return positions;
	}

	private static Vector3? ReadColor(IReadOnlyDictionary<string, JsonElement> properties, string name)
	{
		if (properties.TryGetValue(name, out var value) == false ||
		    value.ValueKind != JsonValueKind.Array ||
		    value.GetArrayLength() < 3)
		{
			return null;
		}

		return new Vector3(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle());
	}

	private static string? ReadPath(IReadOnlyDictionary<string, JsonElement> properties, string name)
	{
		if (properties.TryGetValue(name, out var value) == false || value.ValueKind != JsonValueKind.String)
		{
			return null;
		}

		return value.GetString();
	}
}
