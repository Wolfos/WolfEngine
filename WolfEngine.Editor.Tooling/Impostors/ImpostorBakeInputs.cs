using System.Numerics;
using WolfEngine.Editor.Tooling.Imaging;

namespace WolfEngine.Editor.Tooling.Impostors;

/// <summary>
/// A source texture the baker samples, with a box-filtered mip chain so a frame's texels average the texels they cover
/// instead of aliasing. Decode it the way the engine samples it: from sRGB when its import is sRGB, as stored otherwise,
/// so the bake sees the values the meshes' G-buffer does.
/// </summary>
internal sealed class ImpostorBakeTexture
{
	private static readonly float[] SrgbToLinear = BuildSrgbTable();
	private readonly List<RgbaImage> _mips = [];
	private readonly bool _srgb;

	public ImpostorBakeTexture(RgbaImage image, bool srgb)
	{
		ArgumentNullException.ThrowIfNull(image);

		_srgb = srgb;
		_mips.Add(image);
		var current = image;
		while (current.Width > 1 || current.Height > 1)
		{
			current = Downsample(current);
			_mips.Add(current);
		}
	}

	public int Width => _mips[0].Width;
	public int Height => _mips[0].Height;
	public int MipCount => _mips.Count;

	/// <summary>Bilinear sample with wrapping, at the nearest mip to <paramref name="lod"/>.</summary>
	public Vector4 Sample(Vector2 uv, float lod)
	{
		var level = Math.Clamp((int)MathF.Round(lod), 0, _mips.Count - 1);
		var image = _mips[level];
		var x = uv.X * image.Width - 0.5f;
		var y = uv.Y * image.Height - 0.5f;
		var x0 = (int)MathF.Floor(x);
		var y0 = (int)MathF.Floor(y);
		var tx = x - x0;
		var ty = y - y0;
		var top = Vector4.Lerp(Fetch(image, x0, y0), Fetch(image, x0 + 1, y0), tx);
		var bottom = Vector4.Lerp(Fetch(image, x0, y0 + 1), Fetch(image, x0 + 1, y0 + 1), tx);

		return Vector4.Lerp(top, bottom, ty);
	}

	private Vector4 Fetch(RgbaImage image, int x, int y)
	{
		x = Wrap(x, image.Width);
		y = Wrap(y, image.Height);
		var offset = (y * image.Width + x) * 4;
		var pixels = image.Pixels;
		if (_srgb)
		{
			return new Vector4(
				SrgbToLinear[pixels[offset]],
				SrgbToLinear[pixels[offset + 1]],
				SrgbToLinear[pixels[offset + 2]],
				pixels[offset + 3] / 255.0f);
		}

		return new Vector4(
			pixels[offset] / 255.0f,
			pixels[offset + 1] / 255.0f,
			pixels[offset + 2] / 255.0f,
			pixels[offset + 3] / 255.0f);
	}

	private static int Wrap(int value, int size)
	{
		var wrapped = value % size;

		return wrapped < 0 ? wrapped + size : wrapped;
	}

	private static RgbaImage Downsample(RgbaImage source)
	{
		var width = Math.Max(1, source.Width / 2);
		var height = Math.Max(1, source.Height / 2);
		var output = new RgbaImage(width, height);
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var sourceX = Math.Min(x * 2, source.Width - 1);
				var sourceY = Math.Min(y * 2, source.Height - 1);
				var nextX = Math.Min(sourceX + 1, source.Width - 1);
				var nextY = Math.Min(sourceY + 1, source.Height - 1);
				var destination = (y * width + x) * 4;
				for (var channel = 0; channel < 4; channel++)
				{
					var sum = source.Pixels[(sourceY * source.Width + sourceX) * 4 + channel] +
					          source.Pixels[(sourceY * source.Width + nextX) * 4 + channel] +
					          source.Pixels[(nextY * source.Width + sourceX) * 4 + channel] +
					          source.Pixels[(nextY * source.Width + nextX) * 4 + channel];
					output.Pixels[destination + channel] = (byte)((sum + 2) / 4);
				}
			}
		}

		return output;
	}

	private static float[] BuildSrgbTable()
	{
		var table = new float[256];
		for (var i = 0; i < table.Length; i++)
		{
			table[i] = ImpostorColor.SrgbToLinear(i / 255.0f);
		}

		return table;
	}
}

internal static class ImpostorColor
{
	public static float SrgbToLinear(float value)
	{
		return value <= 0.04045f
			? value / 12.92f
			: MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
	}

	public static float LinearToSrgb(float value)
	{
		value = Math.Clamp(value, 0.0f, 1.0f);

		return value <= 0.0031308f
			? value * 12.92f
			: 1.055f * MathF.Pow(value, 1.0f / 2.4f) - 0.055f;
	}
}

/// <summary>How a material's surface is evaluated while baking; mirrors what gbuffer.slang does with it.</summary>
internal sealed class ImpostorBakeMaterial
{
	/// <summary>Linear base colour, multiplied into the albedo texture.</summary>
	public Vector4 BaseColor { get; init; } = Vector4.One;
	public float MetallicFactor { get; init; } = 1.0f;
	public float RoughnessFactor { get; init; } = 1.0f;
	public float NormalScale { get; init; } = 1.0f;

	/// <summary>XY is the UV offset, ZW the scale.</summary>
	public Vector4 UvOffsetScale { get; init; } = new(0.0f, 0.0f, 1.0f, 1.0f);

	/// <summary>Texels whose albedo alpha is below this are cut out. Zero for a material that is not alpha tested.</summary>
	public float AlphaCutoff { get; init; }
	public bool DoubleSided { get; init; }
	public ImpostorBakeTexture? Albedo { get; init; }
	public ImpostorBakeTexture? Orm { get; init; }
	public ImpostorBakeTexture? Normal { get; init; }

	/// <summary>The foliage shading model's settings, or null for a standard surface.</summary>
	public FoliageShading? Foliage { get; init; }
}

/// <summary>A mesh's vertices and triangles, as imported.</summary>
internal sealed class ImpostorBakeMesh
{
	public required Vector3[] Positions { get; init; }
	public required Vector3[] Normals { get; init; }

	/// <summary>Tangent direction and handedness; empty when the mesh has none.</summary>
	public Vector4[] Tangents { get; init; } = [];
	public Vector2[] Uvs { get; init; } = [];
	public required uint[] Indices { get; init; }
}

/// <summary>A renderer to bake: its mesh and material, and its transform into the space of the object's root.</summary>
internal sealed record ImpostorBakeRenderer(ImpostorBakeMesh Mesh, ImpostorBakeMaterial Material, Matrix4x4 ToRoot);

internal sealed class ImpostorBakeSettings
{
	public int FramesPerSide { get; init; } = 12;

	/// <summary>Width and height of the albedo and normal-and-depth atlases, in texels.</summary>
	public int AtlasResolution { get; init; } = 1024;
	public ImpostorProjection Projection { get; init; } = ImpostorProjection.Hemisphere;

	/// <summary>Samples per texel along each axis.</summary>
	public int Supersampling { get; init; } = 2;

	/// <summary>The ORM atlas is this many times smaller than the others: roughness and occlusion vary slowly.</summary>
	public int OrmDownscale { get; init; } = 2;

	public int FrameResolution => Math.Max(1, AtlasResolution / FramesPerSide);
}

/// <summary>
/// The baked atlases, and the bounding sphere they were baked in, in the object root's space. The impostor's card
/// entity maps that sphere to the unit sphere: translate by <see cref="Center"/>, scale by <see cref="Radius"/>.
/// </summary>
internal sealed class ImpostorBakeResult
{
	/// <summary>
	/// Albedo, sRGB-encoded, which keeps dark foliage greens from banding in eight bits, and coverage. It imports as
	/// <see cref="WolfEngine.Importing.TextureSemantic.BaseColorTransparent"/>, which samples as sRGB.
	/// </summary>
	public required RgbaImage AlbedoAlpha { get; init; }

	/// <summary>The object-space normal as n * 0.5 + 0.5, and depth toward the viewer as h * 0.5 + 0.5.</summary>
	public required RgbaImage NormalDepth { get; init; }

	/// <summary>Occlusion, roughness, metallic, and the foliage code: 0, or (1 + 254 * translucency) / 255.</summary>
	public required RgbaImage Orm { get; init; }
	public required Vector3 Center { get; init; }
	public required float Radius { get; init; }
	public required int FramesPerSide { get; init; }
	public required ImpostorProjection Projection { get; init; }

	/// <summary>See <see cref="ImpostorShading.AtlasCoverage"/>.</summary>
	public required float AtlasCoverage { get; init; }

	/// <summary>Fraction of all frame texels the object covers, for diagnostics.</summary>
	public required float Coverage { get; init; }
}
