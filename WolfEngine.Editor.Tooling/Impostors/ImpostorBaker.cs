using System.Numerics;
using WolfEngine.Editor.Tooling.Imaging;

namespace WolfEngine.Editor.Tooling.Impostors;

/// <summary>
/// Bakes an octahedral impostor on the CPU: each frame rasterises the object orthographically from its direction, with
/// alpha testing, and evaluates its materials the way gbuffer.slang does, so the impostor carries the albedo, normal,
/// occlusion, roughness and foliage translucency the deferred lighting reads from the meshes it replaces. Runs without
/// a GPU, so imports and tests can bake, and gives the same bytes for the same input. See docs/impostors.md.
/// </summary>
internal static class ImpostorBaker
{
	/// <summary>Grows the bounding sphere so silhouettes stay clear of a frame's edge texels.</summary>
	public const float RadiusPadding = 1.03f;

	public static ImpostorBakeResult Bake(IReadOnlyList<ImpostorBakeRenderer> renderers, ImpostorBakeSettings settings)
	{
		ArgumentNullException.ThrowIfNull(renderers);
		ArgumentNullException.ThrowIfNull(settings);
		if (settings.FramesPerSide < ImpostorShading.MinFramesPerSide || settings.FramesPerSide > ImpostorShading.MaxFramesPerSide)
		{
			throw new ArgumentOutOfRangeException(nameof(settings), $"Frames per side must be {ImpostorShading.MinFramesPerSide} to {ImpostorShading.MaxFramesPerSide}.");
		}

		var prepared = Prepare(renderers);
		if (prepared.Count == 0)
		{
			throw new InvalidOperationException("Nothing to bake: no renderer has triangles.");
		}

		var (center, radius) = ComputeBounds(prepared);
		for (var i = 0; i < prepared.Count; i++)
		{
			prepared[i].MoveToImpostorSpace(center, radius);
		}

		var downscale = Math.Max(1, settings.OrmDownscale);
		var frameResolution = Math.Max(2 * downscale, settings.FrameResolution / (2 * downscale) * 2 * downscale);
		var ormFrameResolution = frameResolution / downscale;
		var atlasResolution = Math.Max(settings.AtlasResolution, frameResolution * settings.FramesPerSide);
		var ormAtlasResolution = atlasResolution / downscale;
		var albedoAtlas = new RgbaImage(atlasResolution, atlasResolution);
		var normalAtlas = new RgbaImage(atlasResolution, atlasResolution);
		var ormAtlas = new RgbaImage(ormAtlasResolution, ormAtlasResolution);
		var coveredTexels = new long[settings.FramesPerSide * settings.FramesPerSide];
		var supersampling = Math.Max(1, settings.Supersampling);

		Parallel.For(0, settings.FramesPerSide * settings.FramesPerSide, frameIndex =>
		{
			var frameX = frameIndex % settings.FramesPerSide;
			var frameY = frameIndex / settings.FramesPerSide;
			var forward = ImpostorOctahedron.GetFrameDirection(frameX, frameY, settings.FramesPerSide, settings.Projection);
			var frame = RenderFrame(prepared, forward, frameResolution, supersampling);
			coveredTexels[frameIndex] = frame.CoveredCount;
			frame.Dilate();
			frame.WriteTo(albedoAtlas, normalAtlas, frameX * frameResolution, frameY * frameResolution);
			frame.WriteOrmTo(ormAtlas, frameX * ormFrameResolution, frameY * ormFrameResolution, downscale);
		});

		var totalTexels = (float)frameResolution * frameResolution * settings.FramesPerSide * settings.FramesPerSide;

		return new ImpostorBakeResult
		{
			AlbedoAlpha = albedoAtlas,
			NormalDepth = normalAtlas,
			Orm = ormAtlas,
			Center = center,
			Radius = radius,
			FramesPerSide = settings.FramesPerSide,
			Projection = settings.Projection,
			Coverage = coveredTexels.Sum() / totalTexels,
			AtlasCoverage = frameResolution * settings.FramesPerSide / (float)atlasResolution
		};
	}

	private static List<PreparedRenderer> Prepare(IReadOnlyList<ImpostorBakeRenderer> renderers)
	{
		var prepared = new List<PreparedRenderer>(renderers.Count);
		for (var i = 0; i < renderers.Count; i++)
		{
			var renderer = renderers[i];
			if (renderer.Mesh.Indices.Length < 3 || renderer.Mesh.Positions.Length == 0)
			{
				continue;
			}

			prepared.Add(new PreparedRenderer(renderer));
		}

		return prepared;
	}

	private static (Vector3 Center, float Radius) ComputeBounds(List<PreparedRenderer> renderers)
	{
		var min = new Vector3(float.MaxValue);
		var max = new Vector3(float.MinValue);
		foreach (var renderer in renderers)
		{
			foreach (var position in renderer.Positions)
			{
				min = Vector3.Min(min, position);
				max = Vector3.Max(max, position);
			}
		}

		var center = (min + max) * 0.5f;
		var radiusSquared = 0.0f;
		foreach (var renderer in renderers)
		{
			foreach (var position in renderer.Positions)
			{
				radiusSquared = MathF.Max(radiusSquared, Vector3.DistanceSquared(position, center));
			}
		}

		return (center, MathF.Max(MathF.Sqrt(radiusSquared), 1e-4f) * RadiusPadding);
	}

	private static BakedFrame RenderFrame(List<PreparedRenderer> renderers, Vector3 forward, int resolution, int supersampling)
	{
		var (right, up) = ImpostorOctahedron.GetFrameBasis(forward);
		var sampleResolution = resolution * supersampling;
		var samples = new FrameSamples(sampleResolution);
		for (var rendererIndex = 0; rendererIndex < renderers.Count; rendererIndex++)
		{
			RasteriseRenderer(renderers[rendererIndex], rendererIndex, right, up, forward, samples);
		}

		var frame = new BakedFrame(resolution);
		var weight = 1.0f / (supersampling * supersampling);
		for (var y = 0; y < resolution; y++)
		{
			for (var x = 0; x < resolution; x++)
			{
				var accumulator = new TexelAccumulator();
				for (var sy = 0; sy < supersampling; sy++)
				{
					for (var sx = 0; sx < supersampling; sx++)
					{
						var sampleIndex = (y * supersampling + sy) * sampleResolution + x * supersampling + sx;
						if (samples.Renderer[sampleIndex] < 0)
						{
							continue;
						}

						var renderer = renderers[samples.Renderer[sampleIndex]];
						var surface = renderer.Shade(
							samples.Triangle[sampleIndex],
							samples.Barycentric[sampleIndex],
							samples.Lod[sampleIndex],
							forward);
						accumulator.Add(surface, samples.Depth[sampleIndex]);
					}
				}

				frame.Set(x, y, accumulator, weight);
			}
		}

		return frame;
	}

	private static void RasteriseRenderer(
		PreparedRenderer renderer,
		int rendererIndex,
		Vector3 right,
		Vector3 up,
		Vector3 forward,
		FrameSamples samples)
	{
		var resolution = samples.Resolution;
		var halfResolution = resolution * 0.5f;
		var positions = renderer.LocalPositions;
		var indices = renderer.Mesh.Indices;
		var cutoff = renderer.Material.AlphaCutoff;
		var albedo = renderer.Material.Albedo;
		for (var triangle = 0; triangle + 2 < indices.Length; triangle += 3)
		{
			var triangleIndex = triangle / 3;
			var facing = Vector3.Dot(renderer.FrontNormals[triangleIndex], forward);
			if (renderer.Material.DoubleSided == false && facing <= 0.0f)
			{
				continue;
			}

			var p0 = positions[indices[triangle]];
			var p1 = positions[indices[triangle + 1]];
			var p2 = positions[indices[triangle + 2]];
			var s0 = ToSample(p0, right, up, halfResolution);
			var s1 = ToSample(p1, right, up, halfResolution);
			var s2 = ToSample(p2, right, up, halfResolution);
			var z0 = Vector3.Dot(p0, forward);
			var z1 = Vector3.Dot(p1, forward);
			var z2 = Vector3.Dot(p2, forward);
			var area = Edge(s0, s1, s2);
			if (MathF.Abs(area) < 1e-8f)
			{
				continue;
			}

			var lod = renderer.ComputeTextureLod(triangleIndex, MathF.Abs(area) * 0.5f);
			var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(s0.X, MathF.Min(s1.X, s2.X))));
			var maxX = Math.Min(resolution - 1, (int)MathF.Ceiling(MathF.Max(s0.X, MathF.Max(s1.X, s2.X))));
			var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(s0.Y, MathF.Min(s1.Y, s2.Y))));
			var maxY = Math.Min(resolution - 1, (int)MathF.Ceiling(MathF.Max(s0.Y, MathF.Max(s1.Y, s2.Y))));
			var inverseArea = 1.0f / area;
			for (var y = minY; y <= maxY; y++)
			{
				for (var x = minX; x <= maxX; x++)
				{
					var point = new Vector2(x + 0.5f, y + 0.5f);
					var w0 = Edge(s1, s2, point) * inverseArea;
					var w1 = Edge(s2, s0, point) * inverseArea;
					var w2 = 1.0f - w0 - w1;
					if (w0 < 0.0f || w1 < 0.0f || w2 < 0.0f)
					{
						continue;
					}

					var index = y * resolution + x;
					var depth = w0 * z0 + w1 * z1 + w2 * z2;
					if (depth <= samples.Depth[index])
					{
						continue;
					}

					var barycentric = new Vector2(w1, w2);
					if (cutoff > 0.0f && albedo is not null)
					{
						var alpha = albedo.Sample(renderer.InterpolateUv(triangleIndex, barycentric), lod).W;
						if (alpha < cutoff)
						{
							continue;
						}
					}

					samples.Depth[index] = depth;
					samples.Renderer[index] = rendererIndex;
					samples.Triangle[index] = triangleIndex;
					samples.Barycentric[index] = barycentric;
					samples.Lod[index] = lod;
				}
			}
		}
	}

	/// <summary>Plane coordinates to sample coordinates: x right, y down the image.</summary>
	private static Vector2 ToSample(Vector3 position, Vector3 right, Vector3 up, float halfResolution)
	{
		return new Vector2(
			(Vector3.Dot(position, right) + 1.0f) * halfResolution,
			(1.0f - Vector3.Dot(position, up)) * halfResolution);
	}

	private static float Edge(Vector2 a, Vector2 b, Vector2 point)
	{
		return (b.X - a.X) * (point.Y - a.Y) - (b.Y - a.Y) * (point.X - a.X);
	}

	private sealed class FrameSamples
	{
		public FrameSamples(int resolution)
		{
			Resolution = resolution;
			var count = resolution * resolution;
			Depth = new float[count];
			Renderer = new int[count];
			Triangle = new int[count];
			Barycentric = new Vector2[count];
			Lod = new float[count];
			Array.Fill(Depth, float.NegativeInfinity);
			Array.Fill(Renderer, -1);
		}

		public int Resolution { get; }
		public float[] Depth { get; }
		public int[] Renderer { get; }
		public int[] Triangle { get; }
		public Vector2[] Barycentric { get; }
		public float[] Lod { get; }
	}

	/// <summary>A shaded sample: what gbuffer.slang writes, in impostor space.</summary>
	private readonly record struct SurfaceSample(
		Vector3 Albedo,
		Vector3 Normal,
		float Occlusion,
		float Roughness,
		float Metallic,
		float FoliageTranslucency,
		bool IsFoliage);

	private struct TexelAccumulator
	{
		public int Count;
		public Vector3 Albedo;
		public Vector3 Normal;
		public float Depth;
		public float Occlusion;
		public float Roughness;
		public float Metallic;
		public int FoliageCount;
		public float Translucency;

		public void Add(in SurfaceSample surface, float depth)
		{
			Count++;
			Albedo += surface.Albedo;
			Normal += surface.Normal;
			Depth += depth;
			Occlusion += surface.Occlusion;
			Roughness += surface.Roughness;
			Metallic += surface.Metallic;
			if (surface.IsFoliage)
			{
				FoliageCount++;
				Translucency += surface.FoliageTranslucency;
			}
		}
	}

	private sealed class BakedFrame
	{
		private readonly int _resolution;
		private readonly float[] _coverage;
		private readonly Vector3[] _albedo;
		private readonly Vector3[] _normal;
		private readonly float[] _depth;
		private readonly Vector4[] _orm;
		private readonly bool[] _filled;

		public BakedFrame(int resolution)
		{
			_resolution = resolution;
			var count = resolution * resolution;
			_coverage = new float[count];
			_albedo = new Vector3[count];
			_normal = new Vector3[count];
			_depth = new float[count];
			_orm = new Vector4[count];
			_filled = new bool[count];
		}

		public long CoveredCount { get; private set; }

		public void Set(int x, int y, in TexelAccumulator accumulator, float sampleWeight)
		{
			if (accumulator.Count == 0)
			{
				return;
			}

			var index = y * _resolution + x;
			var inverseCount = 1.0f / accumulator.Count;
			_coverage[index] = accumulator.Count * sampleWeight;
			_albedo[index] = accumulator.Albedo * inverseCount;
			var normal = accumulator.Normal;
			_normal[index] = normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitY;
			_depth[index] = accumulator.Depth * inverseCount;
			var foliageCode = 0.0f;
			if (accumulator.FoliageCount * 2 >= accumulator.Count)
			{
				var translucency = accumulator.Translucency / accumulator.FoliageCount;
				foliageCode = (1.0f + 254.0f * Math.Clamp(translucency, 0.0f, 1.0f)) / 255.0f;
			}

			_orm[index] = new Vector4(
				accumulator.Occlusion * inverseCount,
				accumulator.Roughness * inverseCount,
				accumulator.Metallic * inverseCount,
				foliageCode);
			_filled[index] = true;
			CoveredCount++;
		}

		/// <summary>
		/// Gives every uncovered texel the values of its nearest covered one, coverage aside, so filtering and mips near
		/// the silhouette blend toward the object rather than toward black, and parallax lands on plausible depth.
		/// </summary>
		public void Dilate()
		{
			if (CoveredCount == 0)
			{
				for (var i = 0; i < _filled.Length; i++)
				{
					_normal[i] = Vector3.UnitY;
					_orm[i] = new Vector4(1.0f, 1.0f, 0.0f, 0.0f);
				}

				return;
			}

			var queue = new Queue<int>();
			for (var i = 0; i < _filled.Length; i++)
			{
				if (_filled[i])
				{
					queue.Enqueue(i);
				}
			}

			while (queue.Count > 0)
			{
				var index = queue.Dequeue();
				var x = index % _resolution;
				var y = index / _resolution;
				Spread(index, x - 1, y, queue);
				Spread(index, x + 1, y, queue);
				Spread(index, x, y - 1, queue);
				Spread(index, x, y + 1, queue);
			}
		}

		private void Spread(int source, int x, int y, Queue<int> queue)
		{
			if (x < 0 || y < 0 || x >= _resolution || y >= _resolution)
			{
				return;
			}

			var target = y * _resolution + x;
			if (_filled[target])
			{
				return;
			}

			_albedo[target] = _albedo[source];
			_normal[target] = _normal[source];
			_depth[target] = _depth[source];
			_orm[target] = _orm[source];
			_filled[target] = true;
			queue.Enqueue(target);
		}

		public void WriteTo(RgbaImage albedoAtlas, RgbaImage normalAtlas, int originX, int originY)
		{
			for (var y = 0; y < _resolution; y++)
			{
				for (var x = 0; x < _resolution; x++)
				{
					var index = y * _resolution + x;
					var albedo = _albedo[index];
					albedoAtlas[originX + x, originY + y] = new RgbaPixel(
						ToByte(ImpostorColor.LinearToSrgb(albedo.X)),
						ToByte(ImpostorColor.LinearToSrgb(albedo.Y)),
						ToByte(ImpostorColor.LinearToSrgb(albedo.Z)),
						ToByte(_coverage[index]));
					var normal = _normal[index] * 0.5f + new Vector3(0.5f);
					normalAtlas[originX + x, originY + y] = new RgbaPixel(
						ToByte(normal.X),
						ToByte(normal.Y),
						ToByte(normal.Z),
						ToByte(_depth[index] * 0.5f + 0.5f));
				}
			}
		}

		public void WriteOrmTo(RgbaImage ormAtlas, int originX, int originY, int downscale)
		{
			var size = _resolution / downscale;
			for (var y = 0; y < size; y++)
			{
				for (var x = 0; x < size; x++)
				{
					var sum = Vector4.Zero;
					var foliageCode = 0.0f;
					for (var sy = 0; sy < downscale; sy++)
					{
						for (var sx = 0; sx < downscale; sx++)
						{
							var orm = _orm[(y * downscale + sy) * _resolution + x * downscale + sx];
							sum += orm;
							foliageCode = MathF.Max(foliageCode, orm.W);
						}
					}

					var average = sum / (downscale * downscale);
					ormAtlas[originX + x, originY + y] = new RgbaPixel(
						ToByte(average.X),
						ToByte(average.Y),
						ToByte(average.Z),
						ToByte(foliageCode));
				}
			}
		}

		private static byte ToByte(float value)
		{
			return (byte)Math.Clamp((int)MathF.Round(value * 255.0f), 0, 255);
		}
	}

	/// <summary>A renderer moved into the object root's space, then into impostor space, with per-triangle data.</summary>
	private sealed class PreparedRenderer
	{
		private readonly Vector3[] _normals;
		private readonly Vector4[] _tangents;
		private readonly float[] _uvArea;
		private Vector3 _boundsCentre;

		public PreparedRenderer(ImpostorBakeRenderer renderer)
		{
			Mesh = renderer.Mesh;
			Material = renderer.Material;
			var transform = renderer.ToRoot;
			Positions = new Vector3[Mesh.Positions.Length];
			for (var i = 0; i < Positions.Length; i++)
			{
				Positions[i] = Vector3.Transform(Mesh.Positions[i], transform);
			}

			Matrix4x4.Invert(transform, out var inverse);
			var normalTransform = Matrix4x4.Transpose(inverse);
			var mirrored = transform.GetDeterminant() < 0.0f;
			_normals = new Vector3[Mesh.Positions.Length];
			_tangents = new Vector4[Mesh.Positions.Length];
			for (var i = 0; i < _normals.Length; i++)
			{
				var normal = i < Mesh.Normals.Length ? Mesh.Normals[i] : Vector3.UnitY;
				_normals[i] = SafeNormalize(Vector3.TransformNormal(normal, normalTransform), Vector3.UnitY);
				var tangent = i < Mesh.Tangents.Length ? Mesh.Tangents[i] : new Vector4(1.0f, 0.0f, 0.0f, 1.0f);
				var direction = SafeNormalize(Vector3.TransformNormal(new Vector3(tangent.X, tangent.Y, tangent.Z), transform), Vector3.UnitX);
				_tangents[i] = new Vector4(direction, (tangent.W < 0.0f ? -1.0f : 1.0f) * (mirrored ? -1.0f : 1.0f));
			}

			var triangleCount = Mesh.Indices.Length / 3;
			FrontNormals = new Vector3[triangleCount];
			_uvArea = new float[triangleCount];
			for (var triangle = 0; triangle < triangleCount; triangle++)
			{
				var i0 = Mesh.Indices[triangle * 3];
				var i1 = Mesh.Indices[triangle * 3 + 1];
				var i2 = Mesh.Indices[triangle * 3 + 2];
				// The rasteriser tells a triangle's front from its back by winding, whatever its vertex normals say: a
				// triangle is front-facing where it winds clockwise on screen, which in this left-handed space is where
				// this cross product faces the viewer, and a mirrored transform reverses that, as its draw lane does.
				// Foliage cards often carry normals that disagree with their winding, and the mesh's G-buffer then
				// holds the flipped normal, so the bake must flip the same triangles to light like the mesh.
				var geometric = Vector3.Cross(Positions[i1] - Positions[i0], Positions[i2] - Positions[i0]);
				FrontNormals[triangle] = mirrored ? -geometric : geometric;
				if (Mesh.Uvs.Length > 0)
				{
					var uv0 = TransformUv(Mesh.Uvs[i0]);
					var uv1 = TransformUv(Mesh.Uvs[i1]);
					var uv2 = TransformUv(Mesh.Uvs[i2]);
					_uvArea[triangle] = MathF.Abs((uv1.X - uv0.X) * (uv2.Y - uv0.Y) - (uv1.Y - uv0.Y) * (uv2.X - uv0.X)) * 0.5f;
				}
			}
		}

		public ImpostorBakeMesh Mesh { get; }
		public ImpostorBakeMaterial Material { get; }

		/// <summary>Positions in the object root's space.</summary>
		public Vector3[] Positions { get; }

		/// <summary>Positions in impostor space, where the object's bounding sphere is the unit sphere.</summary>
		public Vector3[] LocalPositions { get; private set; } = [];

		/// <summary>Unnormalised triangle normals on the side the rasteriser treats as the front.</summary>
		public Vector3[] FrontNormals { get; }

		public void MoveToImpostorSpace(Vector3 center, float radius)
		{
			var inverseRadius = 1.0f / radius;
			LocalPositions = new Vector3[Positions.Length];
			var min = new Vector3(float.MaxValue);
			var max = new Vector3(float.MinValue);
			for (var i = 0; i < Positions.Length; i++)
			{
				LocalPositions[i] = (Positions[i] - center) * inverseRadius;
				min = Vector3.Min(min, LocalPositions[i]);
				max = Vector3.Max(max, LocalPositions[i]);
			}

			_boundsCentre = (min + max) * 0.5f;
		}

		/// <summary>The mip whose texels match the samples a triangle covers, one level sharper for crisp cutouts.</summary>
		public float ComputeTextureLod(int triangle, float sampleArea)
		{
			var texture = Material.Albedo ?? Material.Normal ?? Material.Orm;
			if (texture is null || _uvArea[triangle] <= 0.0f || sampleArea <= 0.0f)
			{
				return 0.0f;
			}

			var texelArea = _uvArea[triangle] * texture.Width * texture.Height;

			return MathF.Max(0.0f, 0.5f * MathF.Log2(texelArea / sampleArea) - 1.0f);
		}

		public Vector2 InterpolateUv(int triangle, Vector2 barycentric)
		{
			if (Mesh.Uvs.Length == 0)
			{
				return Vector2.Zero;
			}

			var (i0, i1, i2) = GetIndices(triangle);
			var uv = Mesh.Uvs[i0] * (1.0f - barycentric.X - barycentric.Y) +
			         Mesh.Uvs[i1] * barycentric.X +
			         Mesh.Uvs[i2] * barycentric.Y;

			return TransformUv(uv);
		}

		/// <summary>Evaluates the material at a point of a triangle, as gbuffer.slang's fragment shader does.</summary>
		public SurfaceSample Shade(int triangle, Vector2 barycentric, float lod, Vector3 toViewer)
		{
			var (i0, i1, i2) = GetIndices(triangle);
			var w0 = 1.0f - barycentric.X - barycentric.Y;
			var w1 = barycentric.X;
			var w2 = barycentric.Y;
			var uv = InterpolateUv(triangle, barycentric);
			var normal = SafeNormalize(_normals[i0] * w0 + _normals[i1] * w1 + _normals[i2] * w2, Vector3.UnitY);
			// The G-buffer pass negates a back face's normal, whichever way that normal pointed, and so does the bake.
			if (Vector3.Dot(FrontNormals[triangle], toViewer) < 0.0f)
			{
				normal = -normal;
			}

			var tangent4 = _tangents[i0] * w0 + _tangents[i1] * w1 + _tangents[i2] * w2;
			var tangent = SafeNormalize(new Vector3(tangent4.X, tangent4.Y, tangent4.Z), Vector3.UnitX);
			var handedness = _tangents[i0].W;
			var material = Material;
			var albedo = material.Albedo?.Sample(uv, lod) ?? Vector4.One;
			var orm = material.Orm?.Sample(uv, lod) ?? Vector4.One;
			if (material.Normal is not null)
			{
				var normalSample = material.Normal.Sample(uv, lod);
				var tangentNormal = DecodeNormal(normalSample, material.NormalScale);
				var bitangent = SafeNormalize(Vector3.Cross(normal, tangent) * handedness, Vector3.UnitZ);
				normal = SafeNormalize(
					tangent * tangentNormal.X + bitangent * tangentNormal.Y + normal * tangentNormal.Z,
					normal);
			}

			var isFoliage = material.Foliage is not null;
			if (material.Foliage is { } foliage)
			{
				normal = ApplyFoliageNormalMode(foliage, normal, LocalPositionAt(triangle, barycentric) - _boundsCentre);
			}

			return new SurfaceSample(
				new Vector3(albedo.X * material.BaseColor.X, albedo.Y * material.BaseColor.Y, albedo.Z * material.BaseColor.Z),
				normal,
				Math.Clamp(orm.X, 0.0f, 1.0f),
				Math.Clamp(orm.Y * material.RoughnessFactor, 0.0f, 1.0f),
				Math.Clamp(orm.Z * material.MetallicFactor, 0.0f, 1.0f),
				isFoliage ? material.Foliage!.Value.Translucency : 0.0f,
				isFoliage);
		}

		private Vector3 LocalPositionAt(int triangle, Vector2 barycentric)
		{
			var (i0, i1, i2) = GetIndices(triangle);

			return LocalPositions[i0] * (1.0f - barycentric.X - barycentric.Y) +
			       LocalPositions[i1] * barycentric.X +
			       LocalPositions[i2] * barycentric.Y;
		}

		private (uint I0, uint I1, uint I2) GetIndices(int triangle)
		{
			return (Mesh.Indices[triangle * 3], Mesh.Indices[triangle * 3 + 1], Mesh.Indices[triangle * 3 + 2]);
		}

		private Vector2 TransformUv(Vector2 uv)
		{
			var offsetScale = Material.UvOffsetScale;

			return new Vector2(uv.X * offsetScale.Z + offsetScale.X, uv.Y * offsetScale.W + offsetScale.Y);
		}

		/// <summary>Mirrors normal_decode.slang: the BC5 decode the engine uses, then the normal scale.</summary>
		private static Vector3 DecodeNormal(Vector4 sample, float scale)
		{
			var x = sample.X * 2.0f - 1.0f;
			var y = sample.Y * 2.0f - 1.0f;
			var z = MathF.Sqrt(MathF.Max(1.0f - x * x - y * y, 0.0f));
			var decoded = SafeNormalize(new Vector3(x, y, z), Vector3.UnitZ);

			return SafeNormalize(new Vector3(decoded.X * scale, decoded.Y * scale, decoded.Z), Vector3.UnitZ);
		}

		/// <summary>Mirrors ApplyFoliageNormalMode in foliage_shading.slang.</summary>
		private static Vector3 ApplyFoliageNormalMode(FoliageShading foliage, Vector3 normal, Vector3 offsetFromBoundsCentre)
		{
			var blend = Math.Clamp(foliage.NormalBlend, 0.0f, 1.0f);
			var target = normal;
			if (foliage.NormalMode == FoliageNormalMode.Spherical && offsetFromBoundsCentre.LengthSquared() > 1e-8f)
			{
				target = Vector3.Normalize(offsetFromBoundsCentre);
			}
			else if (foliage.NormalMode == FoliageNormalMode.Up)
			{
				target = Vector3.UnitY;
			}

			return SafeNormalize(Vector3.Lerp(normal, target, blend), target);
		}

		private static Vector3 SafeNormalize(Vector3 value, Vector3 fallback)
		{
			var lengthSquared = value.LengthSquared();

			return lengthSquared > 1e-12f ? value / MathF.Sqrt(lengthSquared) : fallback;
		}
	}
}
