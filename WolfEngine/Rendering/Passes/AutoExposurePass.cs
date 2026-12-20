using System.Numerics;
using System.Runtime.InteropServices;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>A view's exposure as the GPU last computed it. See docs/auto-exposure.md.</summary>
/// <param name="Exposure">The linear multiplier tonemapping, bloom and FSR3 applied.</param>
/// <param name="AdaptedEv100">The EV100 the view had adapted to, before compensation.</param>
/// <param name="TargetEv100">The EV100 metered that frame, clamped to the configured range.</param>
/// <param name="Metered">Whether auto exposure metered the frame; false in manual mode.</param>
internal sealed record ExposureReadback(float Exposure, float AdaptedEv100, float TargetEv100, bool Metered);

/// <summary>
/// Writes each view's exposure into a 1x1 texture that tonemapping, the bloom threshold and FSR3 all read, so the
/// engine has one exposure. With <see cref="ExposureConfig.Automatic"/> on it builds a histogram of the lighting
/// buffer's log luminance just before temporal resolve, meters it and eases the previous frame's exposure toward
/// the result; otherwise it writes the fixed <see cref="ExposureConfig.Compensation"/>. See docs/auto-exposure.md.
/// </summary>
internal sealed class AutoExposurePass
{
	/// <summary>Bins of the luminance histogram. Bin 0 counts black pixels; the rest span the log2 range below.</summary>
	public const int HistogramBinCount = 256;

	/// <summary>Bottom of the histogram's log2 luminance range: EV100 -9.</summary>
	public const float HistogramMinLog2Luminance = -12.0f;

	/// <summary>Top of the histogram's log2 luminance range: EV100 21, above full sunlight on snow.</summary>
	public const float HistogramMaxLog2Luminance = 18.0f;

	private const int ReadbackSizeInBytes = 16;

	/// <summary>The shader's u2. Metal shares buffer slots between constant buffers and UAVs, and b0 and b1 are taken.</summary>
	private const uint ReadbackBufferSlot = 2;

	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly ComputeKernel _clear;
	private readonly ComputeKernel _histogram;
	private readonly ComputeKernel _adapt;
	private readonly Action<RenderGraphContext> _clearExecute;
	private readonly Action<RenderGraphContext> _histogramExecute;
	private readonly Action<RenderGraphContext> _adaptExecute;
	private IGfxDevice? _readbackDevice;
	private IGfxBuffer? _readbackSource;
	private IGfxBuffer? _readbackStaging;
	private bool _readbackPending;
	private int _readbackRequested;
	private ExposureReadback? _latestReadback;

	public AutoExposurePass(ShaderSource shaderSource, BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_clear = new ComputeKernel(shaderSource, EngineShaderPrograms.AutoExposure, "AutoExposureClearCS");
		_histogram = new ComputeKernel(shaderSource, EngineShaderPrograms.AutoExposure, "AutoExposureHistogramCS");
		_adapt = new ComputeKernel(shaderSource, EngineShaderPrograms.AutoExposure, "AutoExposureAdaptCS");
		_clearExecute = ExecuteClear;
		_histogramExecute = ExecuteHistogram;
		_adaptExecute = ExecuteAdapt;
	}

	/// <summary>The primary view's exposure from the last readback, or null before one completed.</summary>
	public ExposureReadback? LatestReadback => Volatile.Read(ref _latestReadback);

	/// <summary>
	/// Asks the next primary-view frame to copy its exposure back to the CPU, for diagnostics. The frame after waits
	/// for the GPU once to read it, so do not call this every frame.
	/// </summary>
	public void RequestReadback()
	{
		Interlocked.Exchange(ref _readbackRequested, 1);
	}

	/// <summary>The size of a view's exposure history texture. It has one shape; the record keeps the history API.</summary>
	internal readonly record struct HistoryShape(int Size);

	/// <summary>Describes the view's 1x1 exposure texture: linear exposure in x, adapted EV100 in y.</summary>
	internal static TextureDescriptor DescribeHistory(HistoryShape shape, int slot)
	{
		return new TextureDescriptor(
			1,
			1,
			TextureFormat.Rg32Float,
			TextureUsage.ShaderResource | TextureUsage.UnorderedAccess,
			new ColorRGBA(1.0f, 0.0f, 0.0f, 0.0f));
	}

	/// <summary>The histogram this view builds this frame, created when its nodes are added.</summary>
	private sealed class ViewHandles
	{
		public RenderGraphResourceHandle Histogram;
	}

	/// <summary>
	/// Adds the exposure nodes. Run before temporal resolve: FSR3 reads this frame's exposure, and the lighting
	/// buffer already holds everything the image will show apart from bloom.
	/// </summary>
	internal void AddNodes(RenderGraph graph, RenderViewState view)
	{
		var resources = view.FrameResources;
		var handles = view.GetPassState<ViewHandles>();
		handles.Histogram = default;

		if (resources.Config.Exposure.Automatic)
		{
			handles.Histogram = graph.Resources.CreateTransientTexture(new TextureDescriptor(
				HistogramBinCount,
				1,
				TextureFormat.R32Uint,
				TextureUsage.ShaderResource | TextureUsage.UnorderedAccess));

			graph.AddPass("Auto Exposure Clear", PassKind.Compute)
				.WriteTexture(handles.Histogram, ResourceState.UnorderedAccess)
				.SetExecute(_clearExecute);

			graph.AddPass("Auto Exposure Histogram", PassKind.Compute)
				.ReadTexture(resources.LightingBuffer, ResourceState.ShaderResource)
				.WriteTexture(handles.Histogram, ResourceState.UnorderedAccess)
				.SetExecute(_histogramExecute);
		}

		var adapt = graph.AddPass("Auto Exposure", PassKind.Compute)
			.WriteTexture(resources.Exposure, ResourceState.UnorderedAccess);
		if (handles.Histogram.IsValid)
		{
			adapt.ReadTexture(handles.Histogram, ResourceState.UnorderedAccess);
		}

		if (resources.ExposureHistoryValid)
		{
			adapt.ReadTexture(resources.PreviousExposure, ResourceState.ShaderResource);
		}

		adapt.SetExecute(_adaptExecute);
	}

	private void ExecuteClear(RenderGraphContext context)
	{
		var handles = context.ViewState.GetPassState<ViewHandles>();
		var device = context.Device;
		_bindlessRegistry.EnsureInitialized(device);
		var commandList = context.CommandList;
		_clear.Bind(commandList, device);

		var bindless = _clear.Writer("BindlessHandles");
		bindless.Clear();
		bindless.SetUInt("histogramHandle", _bindlessRegistry.RegisterRwTexture(context.GetTexture(handles.Histogram)).Value);
		commandList.SetComputeConstants(bindless.RegisterIndex, bindless.AsBytes());

		_clear.Dispatch(commandList, HistogramBinCount, 1);
	}

	private void ExecuteHistogram(RenderGraphContext context)
	{
		var resources = context.ViewState.FrameResources;
		var handles = context.ViewState.GetPassState<ViewHandles>();
		var device = context.Device;
		_bindlessRegistry.EnsureInitialized(device);
		var commandList = context.CommandList;
		_histogram.Bind(commandList, device);

		var input = context.GetTexture(resources.LightingBuffer);
		var bindless = _histogram.Writer("BindlessHandles");
		bindless.Clear();
		bindless.SetUInt("inputHandle", _bindlessRegistry.GetTextureHandle(input).Value);
		bindless.SetUInt("histogramHandle", _bindlessRegistry.RegisterRwTexture(context.GetTexture(handles.Histogram)).Value);
		commandList.SetComputeConstants(bindless.RegisterIndex, bindless.AsBytes());

		var inputSize = resources.SceneFramebufferSize;
		var settings = _histogram.Writer("AutoExposureSettings");
		settings.Clear();
		WriteSettings(settings, resources.Config, inputSize, historyValid: false, deltaSeconds: 0.0f, writeReadback: false);
		commandList.SetComputeConstants(settings.RegisterIndex, settings.AsBytes());

		_histogram.Dispatch(commandList, inputSize.X, inputSize.Y);
	}

	private void ExecuteAdapt(RenderGraphContext context)
	{
		var view = context.ViewState;
		var resources = view.FrameResources;
		var handles = view.GetPassState<ViewHandles>();
		var device = context.Device;
		ReadPendingReadback(device);
		EnsureReadbackResources(device);

		_bindlessRegistry.EnsureInitialized(device);
		var commandList = context.CommandList;
		_adapt.Bind(commandList, device);

		var bindless = _adapt.Writer("BindlessHandles");
		bindless.Clear();
		if (handles.Histogram.IsValid)
		{
			bindless.SetUInt("histogramHandle", _bindlessRegistry.RegisterRwTexture(context.GetTexture(handles.Histogram)).Value);
		}

		if (resources.ExposureHistoryValid)
		{
			bindless.SetUInt(
				"previousExposureHandle",
				_bindlessRegistry.GetTextureHandle(context.GetTexture(resources.PreviousExposure)).Value);
		}

		bindless.SetUInt("exposureHandle", _bindlessRegistry.RegisterRwTexture(context.GetTexture(resources.Exposure)).Value);
		commandList.SetComputeConstants(bindless.RegisterIndex, bindless.AsBytes());

		var writeReadback = view.View == RenderViewId.Primary &&
		                    Interlocked.Exchange(ref _readbackRequested, 0) == 1;
		var settings = _adapt.Writer("AutoExposureSettings");
		settings.Clear();
		WriteSettings(
			settings,
			resources.Config,
			resources.SceneFramebufferSize,
			resources.ExposureHistoryValid,
			view.SceneFrameDeltaSeconds,
			writeReadback);
		commandList.SetComputeConstants(settings.RegisterIndex, settings.AsBytes());
		commandList.SetComputeBuffer(ReadbackBufferSlot, _readbackSource!);

		commandList.Dispatch(1, 1, 1);

		if (writeReadback)
		{
			commandList.CopyBuffer(_readbackSource!, 0, _readbackStaging!, 0, ReadbackSizeInBytes);
			_readbackPending = true;
		}
	}

	private static void WriteSettings(
		ShaderPropertyWriter settings,
		RenderConfig config,
		Int2 inputSize,
		bool historyValid,
		float deltaSeconds,
		bool writeReadback)
	{
		var exposure = config.Exposure;
		var minEv100 = ExposureMath.StopsToEv100(MathF.Max(exposure.MinExposure, exposure.MaxExposure));
		var maxEv100 = ExposureMath.StopsToEv100(MathF.Min(exposure.MinExposure, exposure.MaxExposure));
		settings.SetUInt("inputSizeX", (uint)Math.Max(inputSize.X, 1));
		settings.SetUInt("inputSizeY", (uint)Math.Max(inputSize.Y, 1));
		settings.SetUInt("autoExposureEnabled", exposure.Automatic ? 1u : 0u);
		settings.SetUInt("historyValid", historyValid ? 1u : 0u);
		settings.SetFloat("manualExposure", MathF.Pow(2.0f, exposure.Compensation));
		settings.SetFloat("histogramMinLog2", HistogramMinLog2Luminance);
		settings.SetFloat("histogramLog2Range", HistogramMaxLog2Luminance - HistogramMinLog2Luminance);
		settings.SetFloat("deltaSeconds", float.IsFinite(deltaSeconds) ? Math.Clamp(deltaSeconds, 0.0f, 1.0f) : 0.0f);
		settings.SetFloat("minEv100", minEv100);
		settings.SetFloat("maxEv100", maxEv100);
		settings.SetFloat("compensation", exposure.Compensation);
		settings.SetFloat("lowPercentile", exposure.IgnoreDarkest);
		settings.SetFloat("highPercentile", 1.0f - exposure.IgnoreBrightest);
		settings.SetFloat("adaptationSpeedUp", ExposureMath.AdaptationTimeToRate(exposure.AdaptToBrightTime));
		settings.SetFloat("adaptationSpeedDown", ExposureMath.AdaptationTimeToRate(exposure.AdaptToDarkTime));
		settings.SetUInt("writeReadback", writeReadback ? 1u : 0u);
	}

	private void EnsureReadbackResources(IGfxDevice device)
	{
		if (_readbackSource is not null &&
		    _readbackStaging is not null &&
		    ReferenceEquals(_readbackDevice, device))
		{
			return;
		}

		(_readbackSource as IDisposable)?.Dispose();
		(_readbackStaging as IDisposable)?.Dispose();
		_readbackSource = device.CreateBuffer(new BufferDescriptor(
			ReadbackSizeInBytes,
			BufferUsage.Structured,
			BufferFlags.AllowUnorderedAccess,
			"Auto Exposure Readback Source"));
		_readbackStaging = device.CreateBuffer(new BufferDescriptor(
			ReadbackSizeInBytes,
			BufferUsage.Staging,
			name: "Auto Exposure Readback"));
		_readbackDevice = device;
		_readbackPending = false;
	}

	private void ReadPendingReadback(IGfxDevice device)
	{
		if (_readbackPending == false ||
		    ReferenceEquals(_readbackDevice, device) == false ||
		    _readbackStaging is not IReadableGpuBuffer readable)
		{
			return;
		}

		// Diagnostics only: the copy was recorded last frame, so waiting once here costs one frame's latency.
		device.WaitForIdle();
		Span<byte> bytes = stackalloc byte[ReadbackSizeInBytes];
		readable.Read(bytes);
		var values = MemoryMarshal.Cast<byte, float>(bytes);
		Volatile.Write(ref _latestReadback, new ExposureReadback(values[0], values[1], values[2], values[3] > 0.5f));
		_readbackPending = false;
	}
}
