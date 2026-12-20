using System.Numerics;
using System.Runtime.InteropServices;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering;

/// <summary>
/// One view's window of the water map: two textures covering <see cref="WindowTexels"/> texels on a side around the
/// camera, the surface height and the flow, foam and look, which the water lane and under-water fog read. The window
/// moves in steps of <see cref="RecentreStepTexels"/> as the camera does, and is uploaded again only when it moves or the
/// maps change. The textures are stored toroidally (<see cref="GetStorageTexel"/>), so a move fills only the texels that
/// came into view. Render thread only. See docs/water.md.
/// </summary>
internal sealed class WaterViewState
{
	/// <summary>Texels along each side of the window: 256 metres at the map's half-metre texels.</summary>
	public const int WindowTexels = 512;

	/// <summary>How far the camera may move from the window's centre, in texels, before it is moved.</summary>
	public const int RecentreStepTexels = 64;

	private const string OceanHeaderField = "waterOcean.seaLevelEnabledMaxHeightLook";

	private static readonly string[] OceanWaveFields = Enumerable.Range(0, WaterOceanWaves.WaveCount)
		.Select(i => $"waterOcean.waveDirectionNumberAmplitude[{i}]")
		.ToArray();

	private static readonly string[] OceanChopFields = Enumerable.Range(0, WaterOceanWaves.WaveCount)
		.Select(i => $"waterOcean.waveChopPhase[{i}]")
		.ToArray();

	private IReadOnlyList<WaterMap>? _uploadedMaps;
	private float[] _merged = [];
	private byte[] _heightTexels = [];
	private byte[] _surfaceTexels = [];

	public IGfxTexture? HeightTexture { get; private set; }
	public IGfxTexture? SurfaceTexture { get; private set; }
	public ResourceState HeightState { get; set; } = ResourceState.Common;
	public ResourceState SurfaceState { get; set; } = ResourceState.Common;

	/// <summary>The global texel coordinate of the window's first texel.</summary>
	public Int2 OriginTexel { get; private set; }

	/// <summary>True when the window holds water this frame; the water passes run only then.</summary>
	public bool Active { get; private set; }

	/// <summary>True when the window's textures have to be uploaded before anything reads them this frame.</summary>
	public bool UploadPending { get; private set; }

	public ReadOnlyMemory<byte> HeightTexels => _heightTexels;
	public ReadOnlyMemory<byte> SurfaceTexels => _surfaceTexels;

	/// <summary>This frame's graph handles; valid only while <see cref="Active"/>.</summary>
	public RenderGraphResourceHandle HeightHandle { get; set; }
	public RenderGraphResourceHandle SurfaceHandle { get; set; }
	public RenderGraphResourceHandle RefractionColor { get; set; }
	public RenderGraphResourceHandle RefractionDepth { get; set; }

	/// <summary>The looks the window's texels index, from this frame's water.</summary>
	public IReadOnlyList<WaterLook> Looks { get; private set; } = [];

	/// <summary>This frame's ocean, or null; see water_common.slang's WaterOceanParams.</summary>
	public WaterFrameOcean? Ocean { get; private set; }

	/// <summary>Origin X and Z in metres, texel size in metres, and texels per side, as water_common.slang reads it.</summary>
	public Vector4 WindowParams => new(
		OriginTexel.X * WaterMap.TexelSizeMeters,
		OriginTexel.Y * WaterMap.TexelSizeMeters,
		WaterMap.TexelSizeMeters,
		WindowTexels);

	/// <summary>
	/// Prepares the window for a frame: deactivates it without water, otherwise moves it to the camera if needed and
	/// fills its texels from the maps when it moved or they changed.
	/// </summary>
	public void BeginFrame(IGfxDevice device, WaterFrame? water, Vector3 cameraPosition)
	{
		ArgumentNullException.ThrowIfNull(device);

		HeightHandle = default;
		SurfaceHandle = default;
		RefractionColor = default;
		RefractionDepth = default;
		UploadPending = false;
		if (water is null || (water.Maps.Count == 0 && water.Ocean is null))
		{
			Active = false;
			Ocean = null;
			return;
		}

		Active = true;
		Looks = water.Looks;
		Ocean = water.Ocean;
		EnsureTextures(device);

		var desired = GetWindowOrigin(cameraPosition);
		var moved = Math.Abs(desired.X - OriginTexel.X) >= RecentreStepTexels ||
		            Math.Abs(desired.Y - OriginTexel.Y) >= RecentreStepTexels;
		if (_uploadedMaps is not null && moved == false && water.HasSameMaps(_uploadedMaps))
		{
			return;
		}

		var origin = moved || _uploadedMaps is null ? desired : OriginTexel;
		if (_uploadedMaps is not null && water.HasSameMaps(_uploadedMaps))
		{
			FillExposedTexels(water.Maps, OriginTexel, origin);
		}
		else
		{
			LastFilledTexelCount = 0;
			FillRegion(water.Maps, origin.X, origin.Y, WindowTexels, WindowTexels);
		}

		OriginTexel = origin;
		_uploadedMaps = water.Maps;
		UploadPending = true;
	}

	/// <summary>
	/// The window origin that centres it on the camera, on a grid of <see cref="RecentreStepTexels"/>, so small camera
	/// moves leave the window where it is.
	/// </summary>
	public static Int2 GetWindowOrigin(Vector3 cameraPosition)
	{
		var cameraX = (int)MathF.Floor(cameraPosition.X / WaterMap.TexelSizeMeters);
		var cameraZ = (int)MathF.Floor(cameraPosition.Z / WaterMap.TexelSizeMeters);
		var snappedX = (int)MathF.Round(cameraX / (float)RecentreStepTexels) * RecentreStepTexels;
		var snappedZ = (int)MathF.Round(cameraZ / (float)RecentreStepTexels) * RecentreStepTexels;

		return new Int2(snappedX - (WindowTexels / 2), snappedZ - (WindowTexels / 2));
	}

	/// <summary>Texels the last fill wrote, for tests.</summary>
	internal int LastFilledTexelCount { get; private set; }

	/// <summary>Where the window's textures hold a global texel. Mirrors WaterWindowStorageTexel in water_common.slang.</summary>
	public static Int2 GetStorageTexel(int globalX, int globalZ) =>
		new(PositiveModulo(globalX, WindowTexels), PositiveModulo(globalZ, WindowTexels));

	private static int PositiveModulo(int value, int modulus)
	{
		var remainder = value % modulus;
		return remainder < 0 ? remainder + modulus : remainder;
	}

	/// <summary>
	/// Writes the frame's ocean as the <c>waterOcean</c> field, water_common.slang's WaterOceanParams, of any pass that
	/// reads the water: disabled when there is none.
	/// </summary>
	public void WriteOcean(ShaderPropertyWriter writer)
	{
		ArgumentNullException.ThrowIfNull(writer);

		var ocean = Active ? Ocean : null;
		if (ocean is null)
		{
			writer.SetVector4(OceanHeaderField, Vector4.Zero);
			return;
		}

		var waves = ocean.Waves.Waves;
		writer.SetVector4(
			OceanHeaderField,
			new Vector4(
				ocean.SeaLevel,
				1.0f,
				ocean.Waves.MaxHeight,
				ocean.Look));
		for (var i = 0; i < WaterOceanWaves.WaveCount; i++)
		{
			var wave = i < waves.Count ? waves[i] : default;
			var phase = i < ocean.Phases.Length ? ocean.Phases[i] : 0.0f;
			writer.SetVector4(
				OceanWaveFields[i],
				new Vector4(wave.Direction.X, wave.Direction.Y, wave.Wavenumber, wave.Amplitude));
			writer.SetVector4(
				OceanChopFields[i],
				new Vector4(wave.HorizontalAmplitude, phase, wave.Wavenumber > 0.0f ? wave.Wavelength : 0.0f, 0.0f));
		}
	}

	public void Release(IGfxDevice? device)
	{
		if (HeightTexture is not null)
		{
			TemporalResourceRetirement.RetireTexture(device, HeightTexture, HeightState);
		}

		if (SurfaceTexture is not null)
		{
			TemporalResourceRetirement.RetireTexture(device, SurfaceTexture, SurfaceState);
		}

		HeightTexture = null;
		SurfaceTexture = null;
		HeightState = ResourceState.Common;
		SurfaceState = ResourceState.Common;
		_uploadedMaps = null;
		Active = false;
		UploadPending = false;
	}

	private void EnsureTextures(IGfxDevice device)
	{
		if (HeightTexture is not null && SurfaceTexture is not null)
		{
			return;
		}

		HeightTexture = device.CreateTexture(new TextureDescriptor(
			WindowTexels,
			WindowTexels,
			TextureFormat.R32Float,
			TextureUsage.ShaderResource));
		SurfaceTexture = device.CreateTexture(new TextureDescriptor(
			WindowTexels,
			WindowTexels,
			TextureFormat.Rgba16Float,
			TextureUsage.ShaderResource));
		HeightState = ResourceState.Common;
		SurfaceState = ResourceState.Common;
		_uploadedMaps = null;
	}

	/// <summary>
	/// Fills the texels a move from <paramref name="from"/> to <paramref name="to"/> brought into the window: a band of
	/// columns along its full height and a band of rows across the columns the two windows share. The texels both
	/// windows cover keep their place, since the textures are stored toroidally.
	/// </summary>
	private void FillExposedTexels(IReadOnlyList<WaterMap> maps, Int2 from, Int2 to)
	{
		LastFilledTexelCount = 0;
		var dx = to.X - from.X;
		var dz = to.Y - from.Y;
		if (Math.Abs(dx) >= WindowTexels || Math.Abs(dz) >= WindowTexels)
		{
			FillRegion(maps, to.X, to.Y, WindowTexels, WindowTexels);
			return;
		}

		if (dx != 0)
		{
			var columnsX = dx > 0 ? from.X + WindowTexels : to.X;
			FillRegion(maps, columnsX, to.Y, Math.Abs(dx), WindowTexels);
		}

		if (dz != 0)
		{
			var rowsZ = dz > 0 ? from.Y + WindowTexels : to.Y;
			FillRegion(maps, Math.Max(from.X, to.X), rowsZ, WindowTexels - Math.Abs(dx), Math.Abs(dz));
		}
	}

	/// <summary>Fills a rectangle of global texels from the maps, each at its toroidal place in the textures.</summary>
	private void FillRegion(IReadOnlyList<WaterMap> maps, int originX, int originZ, int width, int height)
	{
		EnsureTexelArrays();
		var regionTexels = width * height;
		LastFilledTexelCount += regionTexels;
		var merged = _merged.AsSpan(0, regionTexels * WaterMap.TexelStride);
		for (var i = 0; i < merged.Length; i += WaterMap.TexelStride)
		{
			merged[i] = WaterMap.NoWaterHeight;
			merged[i + 1] = 0.0f;
			merged[i + 2] = 0.0f;
			merged[i + 3] = 0.0f;
			merged[i + 4] = 0.0f;
		}

		for (var i = 0; i < maps.Count; i++)
		{
			maps[i].MergeRegion(originX, originZ, width, height, merged);
		}

		var heights = MemoryMarshal.Cast<byte, float>(_heightTexels.AsSpan());
		var surface = MemoryMarshal.Cast<byte, Half>(_surfaceTexels.AsSpan());
		for (var z = 0; z < height; z++)
		{
			var storageRow = PositiveModulo(originZ + z, WindowTexels) * WindowTexels;
			for (var x = 0; x < width; x++)
			{
				var source = ((z * width) + x) * WaterMap.TexelStride;
				var texel = storageRow + PositiveModulo(originX + x, WindowTexels);
				heights[texel] = merged[source];
				surface[(texel * 4) + 0] = (Half)merged[source + 1];
				surface[(texel * 4) + 1] = (Half)merged[source + 2];
				surface[(texel * 4) + 2] = (Half)merged[source + 3];
				surface[(texel * 4) + 3] = (Half)merged[source + 4];
			}
		}
	}

	private void EnsureTexelArrays()
	{
		var texelCount = WindowTexels * WindowTexels;
		if (_merged.Length == texelCount * WaterMap.TexelStride)
		{
			return;
		}

		_merged = new float[texelCount * WaterMap.TexelStride];
		_heightTexels = new byte[texelCount * sizeof(float)];
		_surfaceTexels = new byte[texelCount * 4 * 2];
	}
}
