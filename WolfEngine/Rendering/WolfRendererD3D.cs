using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using ImGuiNET;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D12;
using Silk.NET.DXGI;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.Windowing;
using WolfEngine.Mathematics;
using WolfEngine.Input;
using WolfEngine.Platform;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Backend.D3D12;
using WolfEngine.Rendering.UI;
using WolfEngine.Rendering.Shaders;
using BackendD3D12Texture = WolfEngine.Backend.D3D12.D3D12Texture;
using AbstractionFillMode = WolfEngine.Rendering.Abstraction.FillMode;
using AbstractionCullMode = WolfEngine.Rendering.Abstraction.CullMode;
using AbstractionDepthStencilFormat = WolfEngine.Rendering.Abstraction.DepthStencilFormat;
using Box = Silk.NET.Direct3D12.Box;
using Range = Silk.NET.Direct3D12.Range;

namespace WolfEngine;

internal unsafe class WolfRendererD3D : IRenderer
{
// Triple buffering gives the CPU enough slack to record frame N while the GPU drains N-1.
private const int FrameCount = 3;
private const ulong DefaultPackedVertexBufferBytes = 256UL * 1024UL * 1024UL;
private const ulong DefaultPackedIndexBufferBytes = 128UL * 1024UL * 1024UL;
private static readonly ulong MaxPackedVertexBufferBytes = ParsePositiveUlongEnvironmentVariable(
	"WOLF_MAX_PACKED_VERTEX_BYTES",
	2UL * 1024UL * 1024UL * 1024UL);
private static readonly ulong MaxPackedIndexBufferBytes = ParsePositiveUlongEnvironmentVariable(
	"WOLF_MAX_PACKED_INDEX_BYTES",
	1UL * 1024UL * 1024UL * 1024UL);

	[StructLayout(LayoutKind.Sequential, Pack = 1)]
	private struct VertexData
	{
		public Vector3 Position;
		public Vector3 Normal;
		public Vector2 TexCoord;
		public Vector4 Tangent;
	}

	private readonly struct DrawInstruction
	{
		public DrawInstruction(Mesh mesh, Material material, Matrix4x4 transform)
		{
			Mesh = mesh;
			Material = material;
			Transform = transform;
		}

		public Mesh Mesh { get; }

		public Material Material { get; }

		public Matrix4x4 Transform { get; }
	}

	private int _width;
	private int _height;
	private string _windowTitle = "WolfEngine";
	private readonly GraphicsShader _materialShader;
	private readonly IArenaAllocator _arenaAllocator;
	private readonly IInputFeed _inputFeed;
	private readonly WindowChromeController _windowChromeController;
	private IWindow _window = null!;
	private IInputContext _inputContext = null!;
	private Action _startupCallback = static () => { };
	private Action<float> _updateCallback = static deltaTime => { };
	private Action<float> _renderCallback = static deltaTime => { };
	private volatile bool _isInitialized;

	// The window's messages are handled on the thread that runs Run, and everything else on this render thread, so a
	// long frame never stops the window from responding. See Run.
	private Thread? _renderThread;
	private volatile bool _stopRendering;
	private ExceptionDispatchInfo? _renderThreadFailure;
	private readonly object _resizeSync = new();
	private Int2? _pendingWindowFramebufferSize;

	/// <summary>
	/// Set for the whole of <see cref="Dispose"/>. Tearing the window down synchronously reenters the window
	/// callbacks (SetWindowPos raises a framebuffer resize before DetachWindow returns), and by that point the
	/// D3D objects those callbacks use have already been released.
	/// </summary>
	private volatile bool _isDisposing;

	private DXGI _dxgi = null!;
	private D3D12 _d3d12 = null!;
	private ComPtr<IDXGIFactory2> _factory;
	private ComPtr<IDXGISwapChain3> _swapchain;
	private ComPtr<ID3D12Device> _device;
	private ComPtr<IDXGIAdapter> _adapter = default;
	private ComPtr<ID3D12CommandQueue> _commandQueue;
	private D3D12Device _gfxDevice = null!;

	private ComPtr<ID3D12DescriptorHeap> _rtvHeap;
	private uint _rtvDescriptorSize;
	private readonly CpuDescriptorHandle[] _rtvCpuHandles = new CpuDescriptorHandle[FrameCount];
	private readonly ulong[] _frameFenceValues = new ulong[FrameCount];
	private readonly ComPtr<ID3D12Resource>[] _renderTargets = new ComPtr<ID3D12Resource>[FrameCount];
	private readonly ComPtr<ID3D12CommandAllocator>[] _commandAllocators =
		new ComPtr<ID3D12CommandAllocator>[FrameCount];

	private ComPtr<ID3D12Fence> _fence;
	private ulong _fenceValue;
	private nint _fenceEvent = nint.Zero;
	private readonly WeaklyOwnedResources<Mesh, PackedMeshRanges> _meshResources = new();
	private bool _isGpuCaptureActive;
	private string _lastGpuCapturePath = string.Empty;
	private IGfxBuffer? _packedVertexBuffer;
	private IGfxBuffer? _packedIndexBuffer;
	private ulong _packedGeometryGeneration;
	private readonly PackedRangeAllocator _packedVertexRanges = new();
	private readonly PackedRangeAllocator _packedIndexRanges = new();
	private bool _loggedPackedCapacityLimit;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly GpuDrawHardeningStats _hardeningStats;

	private uint _backbufferIndex;
	private uint _swapchainFlags;
	private bool _allowTearing;
	private nint _windowHandle;
	/// <summary>The swapchain's size, which in fullscreen below native resolution is smaller than the window.</summary>
	private Int2 _framebufferSize = Int2.Zero;

	/// <summary>The window's client area in pixels.</summary>
	private Int2 _windowFramebufferSize = Int2.Zero;
	private volatile bool _vsyncRequested = true;
	private readonly object _windowConfigurationSync = new();
	private bool _windowOpened;
	private WindowConfiguration? _initialWindowConfiguration;
	private WindowConfiguration? _pendingWindowConfiguration;
	private bool _fullscreen;
	private Int2 _fullscreenResolution;
	private volatile DisplayInfo _displayInfo = DisplayInfo.Unknown;
	private readonly List<IKeyboard> _keyboards = new();
	private readonly List<IMouse> _mice = new();
	private Vector2 _lastMousePosition;
	private bool _hasMouseInput;
	private readonly CursorLockState? _cursorLock;
	private bool _cursorLocked;
	private readonly IImGuiInputSink _imguiInputSink;
	private readonly bool[] _imguiMouseButtons = new bool[5];
	private Vector2 _imguiMousePosition;
	private Vector2 _imguiMouseWheel;
	private readonly object _frameCaptureSync = new();
	private TaskCompletionSource<FrameCapture>? _pendingFrameCapture;
	private FrameCaptureTarget _pendingFrameCaptureTarget;
	private DescriptorHandle _defaultMaterialSamplerHandle = DescriptorHandle.Invalid;
	private static readonly Guid DxgiDebugAll = new("e48ae283-da80-490b-87e6-43e9a9cfda08");

	public WolfRendererD3D(
		ShaderSource shaderSource,
		IArenaAllocator arenaAllocator,
		IInputFeed inputFeed,
		IImGuiInputSink imguiSystem,
		WindowChromeController windowChromeController,
		BindlessResourceRegistry bindlessRegistry,
		GpuDrawHardeningStats hardeningStats,
		CursorLockState? cursorLock = null)
	{
		_cursorLock = cursorLock;
		_width = 1600;
		_height = 900;
		ArgumentNullException.ThrowIfNull(shaderSource);

		_materialShader = new GraphicsShader(shaderSource, EngineShaderPrograms.GBuffer, "vertexShader", "fragmentShader");
		_arenaAllocator = arenaAllocator ?? throw new ArgumentNullException(nameof(arenaAllocator));
		_inputFeed = inputFeed ?? throw new ArgumentNullException(nameof(inputFeed));
		_imguiInputSink = imguiSystem ?? throw new ArgumentNullException(nameof(imguiSystem));
		_windowChromeController = windowChromeController ?? throw new ArgumentNullException(nameof(windowChromeController));
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_hardeningStats = hardeningStats ?? throw new ArgumentNullException(nameof(hardeningStats));
	}

	/// <summary>
	/// Opens the window and runs until it closes. The calling thread owns the window and only handles its messages and
	/// input; a render thread creates the device and renders. A frame that takes seconds, such as the first frame of a
	/// large scene, then leaves the window responding: Windows marks a window as not responding when its thread stops
	/// handling messages, and with both on one thread the messages waited for every frame.
	/// </summary>
	public void Run(Action startup, Action<float> update, Action<float> render)
	{
		_startupCallback = startup;
		_updateCallback = update;
		_renderCallback = render;

		InitializeWindow();

		var window = _window ?? throw new InvalidOperationException("Window was not initialised.");

		window.Load += OnWindowLoad;
		window.FocusChanged += OnWindowFocusChanged;
		window.Update += OnWindowUpdate;
		window.FramebufferResize += OnWindowFramebufferResize;
		window.Closing += OnWindowClosing;

		try
		{
			window.Initialize();
			var glfw = Silk.NET.GLFW.GlfwProvider.GLFW.Value;
			while (window.IsClosing == false && _renderThreadFailure is null)
			{
				// Wakes at once for input, and at least every few milliseconds for the per-tick work in OnWindowUpdate.
				glfw.WaitEventsTimeout(0.004);
				window.DoEvents();
				if (window.IsClosing)
				{
					break;
				}

				window.DoUpdate();
			}

			StopRenderThread(glfw);
			window.DoEvents();
			window.Reset();
		}
		finally
		{
			StopRenderThread(null);
			Dispose();
		}

		_renderThreadFailure?.Throw();
	}

	private void StartRenderThread()
	{
		_renderThread = new Thread(RenderThreadMain) { IsBackground = true, Name = "RenderThread" };
		_renderThread.Start();
	}

	private void RenderThreadMain()
	{
		try
		{
			OnLoad();
			_startupCallback();
			_isInitialized = true;

			var clock = Stopwatch.StartNew();
			var last = clock.Elapsed;
			while (_stopRendering == false)
			{
				ApplyPendingFramebufferResize();
				var now = clock.Elapsed;
				var deltaTime = (now - last).TotalSeconds;
				last = now;
				if (OnWindowRender(deltaTime) == false)
				{
					// Minimised or closing: nothing to draw, so do not spin.
					Thread.Sleep(5);
				}
			}
		}
		catch (Exception exception)
		{
			_renderThreadFailure = ExceptionDispatchInfo.Capture(exception);
			Silk.NET.GLFW.GlfwProvider.GLFW.Value.PostEmptyEvent();
		}
	}

	/// <summary>
	/// Stops the render thread and waits for it. Presenting and resizing the swapchain can send messages to the window
	/// and wait for them, so the window's messages keep being handled meanwhile when <paramref name="glfw"/> is given.
	/// </summary>
	private void StopRenderThread(Silk.NET.GLFW.Glfw? glfw)
	{
		_stopRendering = true;
		var thread = _renderThread;
		if (thread is null)
		{
			return;
		}

		while (thread.Join(5) == false)
		{
			glfw?.PollEvents();
		}

		_renderThread = null;
	}

	/// <summary>Records the window's new client size; the render thread resizes the swapchain before its next frame.</summary>
	private void RequestFramebufferResize(Int2 windowFramebufferSize)
	{
		lock (_resizeSync)
		{
			_pendingWindowFramebufferSize = windowFramebufferSize;
		}
	}

	private void ApplyPendingFramebufferResize()
	{
		Int2? pending;
		lock (_resizeSync)
		{
			pending = _pendingWindowFramebufferSize;
			_pendingWindowFramebufferSize = null;
		}

		if (pending is { } size)
		{
			// A frame of its own for the profiler: resizing waits for the GPU to finish every frame in flight.
			Profiling.FrameProfiler.Instance.BeginFrame("Resize Swapchain");
			try
			{
				using (Profiling.FrameProfiler.Instance.Measure("Wait for GPU and resize"))
				{
					OnFramebufferResize(size);
				}
			}
			finally
			{
				Profiling.FrameProfiler.Instance.EndFrame();
			}
		}
	}

	public void SetWindowSize(Int2 size)
	{
		if (size.X <= 0 || size.Y <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(size), "Window size must be positive.");
		}

		if (_isInitialized)
		{
			throw new InvalidOperationException("Window size must be configured before the renderer starts.");
		}

		_width = size.X;
		_height = size.Y;
	}

	public void SetWindowTitle(string title)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(title);
		if (_isInitialized)
		{
			throw new InvalidOperationException("Window title must be configured before the renderer starts.");
		}

		_windowTitle = title;
	}

	public bool VSyncEnabled
	{
		get => _vsyncRequested;
		set => _vsyncRequested = value;
	}

	public bool CanConfigureWindow => true;

	public void RequestWindowConfiguration(WindowConfiguration configuration)
	{
		lock (_windowConfigurationSync)
		{
			if (_windowOpened)
			{
				_pendingWindowConfiguration = configuration;
				return;
			}

			_initialWindowConfiguration = configuration;
			var size = configuration.Resolution;
			if (configuration.Mode == WindowMode.Windowed && size.X > 0 && size.Y > 0)
			{
				_width = size.X;
				_height = size.Y;
			}
		}
	}

	public DisplayInfo GetDisplayInfo()
	{
		return _displayInfo;
	}

	public Task<FrameCapture> CaptureNextFrameAsync(FrameCaptureTarget target, CancellationToken cancellationToken = default)
	{
		var completion = new TaskCompletionSource<FrameCapture>(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (_frameCaptureSync)
		{
			if (_pendingFrameCapture is not null)
			{
				throw new InvalidOperationException("A frame capture is already pending.");
			}

			_pendingFrameCapture = completion;
			_pendingFrameCaptureTarget = target;
		}

		if (cancellationToken.CanBeCanceled)
		{
			cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
		}

		return completion.Task;
	}

	public void CompletePendingFrameCapture(
		RenderGraphResourceRegistry resourceRegistry,
		RenderGraphResourceHandle sceneColor,
		RenderGraphResourceHandle windowColor)
	{
		TaskCompletionSource<FrameCapture>? completion;
		FrameCaptureTarget target;
		lock (_frameCaptureSync)
		{
			completion = _pendingFrameCapture;
			if (completion is null || completion.Task.IsCompleted)
			{
				return;
			}

			target = _pendingFrameCaptureTarget;
			_pendingFrameCapture = null;
		}

		var captureColor = target == FrameCaptureTarget.Window ? windowColor : sceneColor;
		try
		{
			var texture = resourceRegistry.GetTexture(captureColor);
			if (texture is not ID3D12BackendTexture d3dTexture)
			{
				throw new InvalidOperationException("The automation capture color target was not created by the Direct3D12 backend.");
			}

			var width = texture.Descriptor.Width;
			var height = texture.Descriptor.Height;
			if (width <= 0 || height <= 0)
			{
				throw new InvalidOperationException("The automation capture color target had an invalid size.");
			}

			if (texture.Descriptor.Format is not (TextureFormat.Rgba8Unorm or TextureFormat.Bgra8Unorm))
			{
				throw new InvalidOperationException($"Frame capture only supports RGBA8 or BGRA8 color targets, but got '{texture.Descriptor.Format}'.");
			}

			var rowPitch = BufferAlignment.AlignUp((ulong)width * 4, D3D12.TextureDataPitchAlignment);
			using var readbackBuffer = _gfxDevice.CreateBuffer(new BufferDescriptor(rowPitch * (ulong)height, BufferUsage.Staging)) as D3D12Buffer
				?? throw new InvalidOperationException("Direct3D12 did not create a readable frame-capture buffer.");
			var priorState = resourceRegistry.GetResourceState(captureColor);
			var commandList = _gfxDevice.BeginGraphics();
			try
			{
				commandList.Barrier(new ResourceBarrierDescription(texture, priorState, ResourceState.CopySource));
				if (commandList is not D3D12CommandList d3dCommandList)
				{
					throw new InvalidOperationException("Frame capture expected a Direct3D12 command list.");
				}

				var destination = new TextureCopyLocation
				{
					PResource = readbackBuffer.Resource.Handle,
					Type = TextureCopyType.PlacedFootprint
				};
				destination.Anonymous.PlacedFootprint = new PlacedSubresourceFootprint
				{
					Offset = 0,
					Footprint = new SubresourceFootprint
					{
						Format = texture.Descriptor.Format == TextureFormat.Bgra8Unorm ? Format.FormatB8G8R8A8Unorm : Format.FormatR8G8B8A8Unorm,
						Width = (uint)width,
						Height = (uint)height,
						Depth = 1,
						RowPitch = (uint)rowPitch
					}
				};
				var source = new TextureCopyLocation
				{
					PResource = d3dTexture.Resource,
					Type = TextureCopyType.SubresourceIndex
				};
				source.Anonymous.SubresourceIndex = 0;
				d3dCommandList.NativeCommandList->CopyTextureRegion(&destination, 0, 0, 0, &source, (Box*)null);
				commandList.Barrier(new ResourceBarrierDescription(texture, ResourceState.CopySource, priorState));
			}
			finally
			{
				_gfxDevice.Submit(commandList);
				_gfxDevice.WaitForIdle();
			}

			var raw = new byte[checked((int)(rowPitch * (ulong)height))];
			readbackBuffer.Read(raw);
			var rgba8 = new byte[checked(width * height * 4)];
			for (var y = 0; y < height; y++)
			{
				Buffer.BlockCopy(raw, checked((int)((ulong)y * rowPitch)), rgba8, y * width * 4, width * 4);
			}

			if (texture.Descriptor.Format == TextureFormat.Bgra8Unorm)
			{
				for (var index = 0; index < rgba8.Length; index += 4)
				{
					(rgba8[index], rgba8[index + 2]) = (rgba8[index + 2], rgba8[index]);
				}
			}

			completion.TrySetResult(new FrameCapture(width, height, rgba8));
		}
		catch (Exception exception)
		{
			completion.TrySetException(exception);
		}
	}

	public void RequestShutdown()
	{
		_window?.Close();
	}


	private void OnWindowLoad()
	{
		RetrieveNativeHandle();

		WindowConfiguration? initialConfiguration;
		lock (_windowConfigurationSync)
		{
			initialConfiguration = _initialWindowConfiguration;
			_windowOpened = true;
		}

		// Before the swapchain exists, so it is created at the fullscreen size.
		if (initialConfiguration is { Mode: WindowMode.Fullscreen } fullscreen)
		{
			ApplyWindowConfiguration(fullscreen);
		}

		UpdateFramebufferSize();

		if (_window is null)
		{
			throw new InvalidOperationException("Window was not initialised.");
		}

		_inputContext = _window.CreateInput();
		HookKeyboards();
		HookMice();

		// The device, the swapchain and the startup callback are made on the render thread, which then renders.
		StartRenderThread();
	}

	private void OnWindowUpdate(double deltaTime)
	{
		if (_hasMouseInput == false)
		{
			_inputFeed.SetAxis2D(InputActionBinding.MouseDelta, Vector2.Zero);
		}

		_hasMouseInput = false;

		ApplyCursorLock();
		ApplyPendingWindowConfiguration();
		PublishDisplayInfo();
		PollGamepads();

		_updateCallback((float) deltaTime);
		OnUpdate((float) deltaTime);
	}

	/// <summary>Renders a frame on the render thread. Returns false when there was nothing to render.</summary>
	private bool OnWindowRender(double deltaTime)
	{
		if (_isDisposing || _isInitialized == false)
		{
			return false;
		}

		if (_framebufferSize.X <= 0 || _framebufferSize.Y <= 0)
		{
			return false;
		}

		try
		{
			_renderCallback((float) deltaTime);
			return true;
		}
		catch
		{
			DumpDxgiDebugMessages("OnWindowRender failure");
			DumpDredData("OnWindowRender failure");
			throw;
		}
	}

	private void OnWindowFramebufferResize(Vector2D<int> newSize)
	{
		if (_isDisposing)
		{
			return;
		}

		RequestFramebufferResize(new(newSize.X, newSize.Y));
	}

	private void OnWindowClosing()
	{
		_isInitialized = false;
	}

	private void OnWindowFocusChanged(bool focused) => _inputFeed.SetPointerFocus(focused);

	private void HookKeyboards()
	{
		_keyboards.Clear();
		if (_inputContext is null)
		{
			return;
		}

		foreach (var keyboard in _inputContext.Keyboards)
		{
			_keyboards.Add(keyboard);
			keyboard.KeyDown += HandleKeyDown;
			keyboard.KeyUp += HandleKeyUp;
			keyboard.KeyChar += HandleKeyChar;
		}
	}

	/// <summary>
	/// Hides and locks the cursor while gameplay holds a <see cref="CursorLockState"/> lock. Raw mode reports unaccelerated
	/// motion where the platform has it; disabled mode still moves the reported position, so the deltas keep coming.
	/// </summary>
	private void ApplyCursorLock()
	{
		var locked = _cursorLock?.IsLocked ?? false;
		if (locked == _cursorLocked)
		{
			return;
		}

		_cursorLocked = locked;
		foreach (var mouse in _mice)
		{
			if (locked == false)
			{
				mouse.Cursor.CursorMode = CursorMode.Normal;
				continue;
			}

			mouse.Cursor.CursorMode = mouse.Cursor.IsSupported(CursorMode.Raw)
				? CursorMode.Raw
				: CursorMode.Disabled;
		}

		_lastMousePosition = _mice.Count > 0 ? _mice[0].Position : _lastMousePosition;
	}

	private void HookMice()
	{
		_mice.Clear();
		if (_inputContext is null)
		{
			return;
		}

		foreach (var mouse in _inputContext.Mice)
		{
			_mice.Add(mouse);
			mouse.MouseMove += HandleMouseMove;
			mouse.Scroll += HandleMouseScroll;
			mouse.MouseDown += HandleMouseDown;
			mouse.MouseUp += HandleMouseUp;
		}
	}

	private void HandleKeyDown(IKeyboard keyboard, Key key, int keycode)
	{
		if (TryMapKey(key, out var binding))
		{
			_inputFeed.SetButton(binding, true);
		}
		if (TryConvertKey(key, out var imguiKey))
		{
			_imguiInputSink.SetKey(imguiKey, true);
		}
	}

	private void HandleKeyUp(IKeyboard keyboard, Key key, int keycode)
	{
		if (TryMapKey(key, out var binding))
		{
			_inputFeed.SetButton(binding, false);
		}
		if (TryConvertKey(key, out var imguiKey))
		{
			_imguiInputSink.SetKey(imguiKey, false);
		}
	}

	private void HandleKeyChar(IKeyboard keyboard, char keyChar)
	{
		_inputFeed.AddTextInput(keyChar.ToString());
		_imguiInputSink.AddChar(keyChar);
	}

	private void HandleMouseMove(IMouse mouse, Vector2 position)
	{
		var current = position;
		_inputFeed.SetAxis2D(InputActionBinding.MousePosition, current);
		_imguiMousePosition = current;
		_imguiInputSink.SetMousePosition(current);
		
		var delta = current - _lastMousePosition;
		_inputFeed.SetAxis2D(InputActionBinding.MouseDelta, delta);
		_hasMouseInput = true;

		_lastMousePosition = current;
	}

	private void HandleMouseScroll(IMouse mouse, ScrollWheel scrollWheel)
	{
		var scroll = new Vector2((float) scrollWheel.X, (float) scrollWheel.Y);
		_inputFeed.SetAxis2D(InputActionBinding.MouseScroll, scroll);
		_imguiMouseWheel += scroll;
		_imguiInputSink.AddMouseScroll(scroll);
	}

	private void HandleMouseDown(IMouse mouse, MouseButton button)
	{
		_inputFeed.SetAxis2D(InputActionBinding.MousePosition, new(mouse.Position.X, mouse.Position.Y));
		_imguiInputSink.SetMousePosition(new(mouse.Position.X, mouse.Position.Y));
		if (TryMapMouseButton(button, out var binding))
		{
			_inputFeed.SetButton(binding, true);
		}

		if (button == MouseButton.Left) _imguiMouseButtons[0] = true;
		if (button == MouseButton.Right) _imguiMouseButtons[1] = true;
		if (button == MouseButton.Middle) _imguiMouseButtons[2] = true;
		NotifyImGuiMouseButton(button, true);
	}

	private void HandleMouseUp(IMouse mouse, MouseButton button)
	{
		_inputFeed.SetAxis2D(InputActionBinding.MousePosition, new(mouse.Position.X, mouse.Position.Y));
		_imguiInputSink.SetMousePosition(new(mouse.Position.X, mouse.Position.Y));
		if (TryMapMouseButton(button, out var binding))
		{
			_inputFeed.SetButton(binding, false);
		}

		if (button == MouseButton.Left) _imguiMouseButtons[0] = false;
		if (button == MouseButton.Right) _imguiMouseButtons[1] = false;
		if (button == MouseButton.Middle) _imguiMouseButtons[2] = false;
		NotifyImGuiMouseButton(button, false);
	}

	private void NotifyImGuiMouseButton(MouseButton button, bool down)
	{
		var index = button switch
		{
			MouseButton.Left => 0,
			MouseButton.Right => 1,
			MouseButton.Middle => 2,
			MouseButton.Button4 => 3,
			MouseButton.Button5 => 4,
			_ => -1
		};

		if (index >= 0)
		{
			_imguiInputSink.SetMouseButton(index, down);
		}
	}

	private static bool TryConvertKey(Key key, out ImGuiKey imguiKey)
	{
		imguiKey = key switch
		{
			Key.Tab => ImGuiKey.Tab,
			Key.ShiftLeft => ImGuiKey.LeftShift,
			Key.ShiftRight => ImGuiKey.RightShift,
			Key.ControlLeft => ImGuiKey.LeftCtrl,
			Key.ControlRight => ImGuiKey.RightCtrl,
			Key.AltLeft => ImGuiKey.LeftAlt,
			Key.AltRight => ImGuiKey.RightAlt,
			Key.SuperLeft => ImGuiKey.LeftSuper,
			Key.SuperRight => ImGuiKey.RightSuper,
			Key.Menu => ImGuiKey.Menu,
			Key.Up => ImGuiKey.UpArrow,
			Key.Down => ImGuiKey.DownArrow,
			Key.Left => ImGuiKey.LeftArrow,
			Key.Right => ImGuiKey.RightArrow,
			Key.Escape => ImGuiKey.Escape,
			Key.Enter => ImGuiKey.Enter,
			Key.Space => ImGuiKey.Space,
			Key.Backspace => ImGuiKey.Backspace,
			Key.Insert => ImGuiKey.Insert,
			Key.Delete => ImGuiKey.Delete,
			Key.Home => ImGuiKey.Home,
			Key.End => ImGuiKey.End,
			Key.PageUp => ImGuiKey.PageUp,
			Key.PageDown => ImGuiKey.PageDown,
			Key.A => ImGuiKey.A,
			Key.B => ImGuiKey.B,
			Key.C => ImGuiKey.C,
			Key.D => ImGuiKey.D,
			Key.E => ImGuiKey.E,
			Key.F => ImGuiKey.F,
			Key.G => ImGuiKey.G,
			Key.H => ImGuiKey.H,
			Key.I => ImGuiKey.I,
			Key.J => ImGuiKey.J,
			Key.K => ImGuiKey.K,
			Key.L => ImGuiKey.L,
			Key.M => ImGuiKey.M,
			Key.N => ImGuiKey.N,
			Key.O => ImGuiKey.O,
			Key.P => ImGuiKey.P,
			Key.Q => ImGuiKey.Q,
			Key.R => ImGuiKey.R,
			Key.S => ImGuiKey.S,
			Key.T => ImGuiKey.T,
			Key.U => ImGuiKey.U,
			Key.V => ImGuiKey.V,
			Key.W => ImGuiKey.W,
			Key.X => ImGuiKey.X,
			Key.Y => ImGuiKey.Y,
			Key.Z => ImGuiKey.Z,
			Key.Number0 => ImGuiKey._0,
			Key.Number1 => ImGuiKey._1,
			Key.Number2 => ImGuiKey._2,
			Key.Number3 => ImGuiKey._3,
			Key.Number4 => ImGuiKey._4,
			Key.Number5 => ImGuiKey._5,
			Key.Number6 => ImGuiKey._6,
			Key.Number7 => ImGuiKey._7,
			Key.Number8 => ImGuiKey._8,
			Key.Number9 => ImGuiKey._9,
			Key.F1 => ImGuiKey.F1,
			Key.F2 => ImGuiKey.F2,
			Key.F3 => ImGuiKey.F3,
			Key.F4 => ImGuiKey.F4,
			Key.F5 => ImGuiKey.F5,
			Key.F6 => ImGuiKey.F6,
			Key.F7 => ImGuiKey.F7,
			Key.F8 => ImGuiKey.F8,
			Key.F9 => ImGuiKey.F9,
			Key.F10 => ImGuiKey.F10,
			Key.F11 => ImGuiKey.F11,
			Key.F12 => ImGuiKey.F12,
			Key.GraveAccent => ImGuiKey.GraveAccent,
			Key.Minus => ImGuiKey.Minus,
			Key.Equal => ImGuiKey.Equal,
			Key.LeftBracket => ImGuiKey.LeftBracket,
			Key.RightBracket => ImGuiKey.RightBracket,
			Key.Semicolon => ImGuiKey.Semicolon,
			Key.Apostrophe => ImGuiKey.Apostrophe,
			Key.BackSlash => ImGuiKey.Backslash,
			Key.Comma => ImGuiKey.Comma,
			Key.Period => ImGuiKey.Period,
			Key.Slash => ImGuiKey.Slash,
			Key.Keypad0 => ImGuiKey.Keypad0,
			Key.Keypad1 => ImGuiKey.Keypad1,
			Key.Keypad2 => ImGuiKey.Keypad2,
			Key.Keypad3 => ImGuiKey.Keypad3,
			Key.Keypad4 => ImGuiKey.Keypad4,
			Key.Keypad5 => ImGuiKey.Keypad5,
			Key.Keypad6 => ImGuiKey.Keypad6,
			Key.Keypad7 => ImGuiKey.Keypad7,
			Key.Keypad8 => ImGuiKey.Keypad8,
			Key.Keypad9 => ImGuiKey.Keypad9,
			Key.KeypadDecimal => ImGuiKey.KeypadDecimal,
			Key.KeypadDivide => ImGuiKey.KeypadDivide,
			Key.KeypadMultiply => ImGuiKey.KeypadMultiply,
			Key.KeypadSubtract => ImGuiKey.KeypadSubtract,
			Key.KeypadAdd => ImGuiKey.KeypadAdd,
			Key.KeypadEnter => ImGuiKey.KeypadEnter,
			_ => ImGuiKey.None
		};

		return imguiKey != ImGuiKey.None;
	}

	private void InitializeWindow()
	{
		var options = WindowOptions.Default;
		options.Title = _windowTitle;
		options.Size = new(_width, _height);
		options.API = GraphicsAPI.None;
		options.WindowBorder = WindowBorder.Hidden;

		_window = Window.Create(options);
	}

	private void RetrieveNativeHandle()
	{
		if (_window is null)
		{
			throw new InvalidOperationException("Window was not initialised.");
		}

		var win32 = _window.Native?.Win32;
		if (win32 is null)
		{
			throw new InvalidOperationException("Direct3D renderer requires a Win32 window handle.");
		}

		_windowHandle = win32.Value.Hwnd;
		if (_windowHandle == nint.Zero)
		{
			throw new InvalidOperationException("Windowing subsystem reported a null window handle.");
		}

		_windowChromeController.AttachToWindow(_windowHandle);
	}

	private void UpdateFramebufferSize()
	{
		if (_window is null)
		{
			return;
		}

		var size = _window.FramebufferSize;
		if (size.X > 0 && size.Y > 0)
		{
			_windowFramebufferSize = new(size.X, size.Y);
			_framebufferSize = ResolveBackbufferSize();
		}
	}

	private Int2 ResolveBackbufferSize()
	{
		if (_fullscreen == false)
		{
			return _windowFramebufferSize;
		}

		return DisplayResolutions.ResolveFullscreen(_fullscreenResolution, _windowFramebufferSize);
	}

	private void ApplyPendingWindowConfiguration()
	{
		WindowConfiguration? pending;
		lock (_windowConfigurationSync)
		{
			pending = _pendingWindowConfiguration;
			_pendingWindowConfiguration = null;
		}

		if (pending is not { } configuration)
		{
			return;
		}

		ApplyWindowConfiguration(configuration);

		// A resolution change within fullscreen leaves the window as it is, so no resize event resizes the swapchain.
		var size = _window?.FramebufferSize ?? default;
		if (size.X > 0 && size.Y > 0)
		{
			RequestFramebufferResize(new Int2(size.X, size.Y));
		}
	}

	/// <summary>
	/// Fullscreen is a borderless window over the monitor, with a swapchain at the chosen resolution that DXGI
	/// stretches to cover it. Moving and resizing the window raises framebuffer resizes, which resize the swapchain.
	/// </summary>
	private void ApplyWindowConfiguration(WindowConfiguration configuration)
	{
		if (configuration.Mode == WindowMode.Fullscreen)
		{
			_fullscreenResolution = configuration.Resolution;
			if (_fullscreen == false)
			{
				_fullscreen = true;
				_windowChromeController.EnterBorderlessFullscreen();
			}

			return;
		}

		if (_fullscreen)
		{
			_fullscreen = false;
			_windowChromeController.ExitBorderlessFullscreen();
		}

		var size = configuration.Resolution;
		if (size.X <= 0 || size.Y <= 0 || _window is null)
		{
			return;
		}

		_window.Size = new Vector2D<int>(size.X, size.Y);
		_window.Center();
	}

	/// <summary>Republishes what the window shows only when it changed, so a steady frame allocates nothing.</summary>
	private void PublishDisplayInfo()
	{
		if (_windowChromeController.TryGetMonitorResolution(out var nativeResolution) == false)
		{
			return;
		}

		var windowSize = GetWindowSize();
		var windowMode = _fullscreen ? WindowMode.Fullscreen : WindowMode.Windowed;
		var current = _displayInfo;
		if (current.WindowMode == windowMode &&
		    current.WindowSize == windowSize &&
		    current.OutputResolution == _framebufferSize &&
		    current.NativeResolution == nativeResolution)
		{
			return;
		}

		_displayInfo = DisplayInfo.Create(windowMode, windowSize, _framebufferSize, nativeResolution);
	}

	private void PollGamepads()
	{
		if (_inputContext is null)
		{
			return;
		}

		foreach (var gamepad in _inputContext.Gamepads)
		{
			foreach (var button in gamepad.Buttons)
			{
				if (TryMapGamepadButton(button.Name, out var binding))
				{
					_inputFeed.SetButton(binding, button.Pressed);
				}
			}

			if (gamepad.Thumbsticks.Count > 0)
			{
				var leftThumb = gamepad.Thumbsticks[0];
				var leftStick = new Vector2((float) leftThumb.X, (float) leftThumb.Y);
				_inputFeed.SetAxis2D(InputActionBinding.GamepadLeftStick, leftStick);
			}

			if (gamepad.Thumbsticks.Count > 1)
			{
				var rightThumb = gamepad.Thumbsticks[1];
				var rightStick = new Vector2((float) rightThumb.X, (float) rightThumb.Y);
				_inputFeed.SetAxis2D(InputActionBinding.GamepadRightStick, rightStick);
			}

			if (gamepad.Triggers.Count > 0)
			{
				_inputFeed.SetAxis1D(InputActionBinding.GamepadLeftTrigger, gamepad.Triggers[0].Position);
			}

			if (gamepad.Triggers.Count > 1)
			{
				_inputFeed.SetAxis1D(InputActionBinding.GamepadRightTrigger, gamepad.Triggers[1].Position);
			}
		}
	}

	private static bool TryMapMouseButton(MouseButton button, out InputActionBinding binding)
	{
		binding = button switch
		{
			MouseButton.Left => InputActionBinding.MouseButtonLeft,
			MouseButton.Right => InputActionBinding.MouseButtonRight,
			MouseButton.Middle => InputActionBinding.MouseButtonMiddle,
			MouseButton.Button4 => InputActionBinding.MouseButton4,
			MouseButton.Button5 => InputActionBinding.MouseButton5,
			_ => InputActionBinding.None
		};

		return binding != InputActionBinding.None;
	}

	private static bool TryMapGamepadButton(ButtonName name, out InputActionBinding binding)
	{
		binding = name switch
		{
			ButtonName.A => InputActionBinding.GamepadFaceSouth,
			ButtonName.B => InputActionBinding.GamepadFaceEast,
			ButtonName.X => InputActionBinding.GamepadFaceWest,
			ButtonName.Y => InputActionBinding.GamepadFaceNorth,
			ButtonName.LeftBumper => InputActionBinding.GamepadLeftBumper,
			ButtonName.RightBumper => InputActionBinding.GamepadRightBumper,
			ButtonName.LeftStick => InputActionBinding.GamepadLeftStickButton,
			ButtonName.RightStick => InputActionBinding.GamepadRightStickButton,
			ButtonName.DPadUp => InputActionBinding.GamepadDpadUp,
			ButtonName.DPadDown => InputActionBinding.GamepadDpadDown,
			ButtonName.DPadLeft => InputActionBinding.GamepadDpadLeft,
			ButtonName.DPadRight => InputActionBinding.GamepadDpadRight,
			ButtonName.Back => InputActionBinding.GamepadBack,
			ButtonName.Start => InputActionBinding.GamepadStart,
			ButtonName.Home => InputActionBinding.GamepadGuide,
			_ => InputActionBinding.None
		};

		return binding != InputActionBinding.None;
	}

	private static bool TryMapKey(Key key, out InputActionBinding binding)
	{
		binding = key switch
		{
			Key.A => InputActionBinding.KeyA,
			Key.B => InputActionBinding.KeyB,
			Key.C => InputActionBinding.KeyC,
			Key.D => InputActionBinding.KeyD,
			Key.E => InputActionBinding.KeyE,
			Key.F => InputActionBinding.KeyF,
			Key.G => InputActionBinding.KeyG,
			Key.H => InputActionBinding.KeyH,
			Key.I => InputActionBinding.KeyI,
			Key.J => InputActionBinding.KeyJ,
			Key.K => InputActionBinding.KeyK,
			Key.L => InputActionBinding.KeyL,
			Key.M => InputActionBinding.KeyM,
			Key.N => InputActionBinding.KeyN,
			Key.O => InputActionBinding.KeyO,
			Key.P => InputActionBinding.KeyP,
			Key.Q => InputActionBinding.KeyQ,
			Key.R => InputActionBinding.KeyR,
			Key.S => InputActionBinding.KeyS,
			Key.T => InputActionBinding.KeyT,
			Key.U => InputActionBinding.KeyU,
			Key.V => InputActionBinding.KeyV,
			Key.W => InputActionBinding.KeyW,
			Key.X => InputActionBinding.KeyX,
			Key.Y => InputActionBinding.KeyY,
			Key.Z => InputActionBinding.KeyZ,
			Key.Number0 => InputActionBinding.Key0,
			Key.Number1 => InputActionBinding.Key1,
			Key.Number2 => InputActionBinding.Key2,
			Key.Number3 => InputActionBinding.Key3,
			Key.Number4 => InputActionBinding.Key4,
			Key.Number5 => InputActionBinding.Key5,
			Key.Number6 => InputActionBinding.Key6,
			Key.Number7 => InputActionBinding.Key7,
			Key.Number8 => InputActionBinding.Key8,
			Key.Number9 => InputActionBinding.Key9,
			Key.F1 => InputActionBinding.KeyF1,
			Key.F2 => InputActionBinding.KeyF2,
			Key.F3 => InputActionBinding.KeyF3,
			Key.F4 => InputActionBinding.KeyF4,
			Key.F5 => InputActionBinding.KeyF5,
			Key.F6 => InputActionBinding.KeyF6,
			Key.F7 => InputActionBinding.KeyF7,
			Key.F8 => InputActionBinding.KeyF8,
			Key.F9 => InputActionBinding.KeyF9,
			Key.F10 => InputActionBinding.KeyF10,
			Key.F11 => InputActionBinding.KeyF11,
			Key.F12 => InputActionBinding.KeyF12,
			Key.Escape => InputActionBinding.KeyEscape,
			Key.Tab => InputActionBinding.KeyTab,
			Key.CapsLock => InputActionBinding.KeyCapsLock,
			Key.ShiftLeft => InputActionBinding.KeyLeftShift,
			Key.ShiftRight => InputActionBinding.KeyRightShift,
			Key.ControlLeft => InputActionBinding.KeyLeftControl,
			Key.ControlRight => InputActionBinding.KeyRightControl,
			Key.AltLeft => InputActionBinding.KeyLeftAlt,
			Key.AltRight => InputActionBinding.KeyRightAlt,
			Key.SuperLeft => InputActionBinding.KeyLeftSuper,
			Key.SuperRight => InputActionBinding.KeyRightSuper,
			Key.Menu => InputActionBinding.KeyMenu,
			Key.Space => InputActionBinding.KeySpace,
			Key.Enter => InputActionBinding.KeyEnter,
			Key.Backspace => InputActionBinding.KeyBackspace,
			Key.Insert => InputActionBinding.KeyInsert,
			Key.Delete => InputActionBinding.KeyDelete,
			Key.Home => InputActionBinding.KeyHome,
			Key.End => InputActionBinding.KeyEnd,
			Key.PageUp => InputActionBinding.KeyPageUp,
			Key.PageDown => InputActionBinding.KeyPageDown,
			Key.Up => InputActionBinding.KeyArrowUp,
			Key.Down => InputActionBinding.KeyArrowDown,
			Key.Left => InputActionBinding.KeyArrowLeft,
			Key.Right => InputActionBinding.KeyArrowRight,
			Key.Minus => InputActionBinding.KeyMinus,
			Key.Equal => InputActionBinding.KeyEquals,
			Key.LeftBracket => InputActionBinding.KeyLeftBracket,
			Key.RightBracket => InputActionBinding.KeyRightBracket,
			Key.BackSlash => InputActionBinding.KeyBackslash,
			Key.Semicolon => InputActionBinding.KeySemicolon,
			Key.Apostrophe => InputActionBinding.KeyApostrophe,
			Key.GraveAccent => InputActionBinding.KeyGrave,
			Key.Comma => InputActionBinding.KeyComma,
			Key.Period => InputActionBinding.KeyPeriod,
			Key.Slash => InputActionBinding.KeySlash,
			Key.PrintScreen => InputActionBinding.KeyPrintScreen,
			Key.ScrollLock => InputActionBinding.KeyScrollLock,
			Key.Pause => InputActionBinding.KeyPause,
			Key.NumLock => InputActionBinding.KeyNumLock,
			Key.Keypad0 => InputActionBinding.KeyNumpad0,
			Key.Keypad1 => InputActionBinding.KeyNumpad1,
			Key.Keypad2 => InputActionBinding.KeyNumpad2,
			Key.Keypad3 => InputActionBinding.KeyNumpad3,
			Key.Keypad4 => InputActionBinding.KeyNumpad4,
			Key.Keypad5 => InputActionBinding.KeyNumpad5,
			Key.Keypad6 => InputActionBinding.KeyNumpad6,
			Key.Keypad7 => InputActionBinding.KeyNumpad7,
			Key.Keypad8 => InputActionBinding.KeyNumpad8,
			Key.Keypad9 => InputActionBinding.KeyNumpad9,
			Key.KeypadDivide => InputActionBinding.KeyNumpadDivide,
			Key.KeypadMultiply => InputActionBinding.KeyNumpadMultiply,
			Key.KeypadSubtract => InputActionBinding.KeyNumpadSubtract,
			Key.KeypadAdd => InputActionBinding.KeyNumpadAdd,
			Key.KeypadDecimal => InputActionBinding.KeyNumpadDecimal,
			Key.KeypadEnter => InputActionBinding.KeyNumpadEnter,
			_ => InputActionBinding.None
		};

		return binding != InputActionBinding.None;
	}

	private void OnLoad()
	{
#pragma warning disable CS0618
		_dxgi = DXGI.GetApi();
#pragma warning restore CS0618
		_d3d12 = D3D12.GetApi();
		EnableDebugLayerIfRequested();
		ConfigureDredIfRequested();

		_factory = _dxgi.CreateDXGIFactory<IDXGIFactory2>();
		CreateDeviceAndQueue();
		ConfigureDxgiDebugQueueIfRequested();
		CreateSwapchain();
		CreateRtvHeapAndTargets();
		CreateCommandAllocatorsAndList();
		CreateSyncObjects();
	}

	private void CreateDeviceAndQueue()
	{
		if (GraphicsConfig.UseWarpAdapter)
		{
			CreateDeviceForWarpAdapter();
		}
		else
		{
			CreateDeviceForHardwareAdapter();
		}

		var commandQueueDescription = new CommandQueueDesc
		{
			Type = CommandListType.Direct,
			Priority = (int)CommandQueuePriority.Normal,
			Flags = CommandQueueFlags.None,
			NodeMask = 0
		};

		SilkMarshal.ThrowHResult(_device.CreateCommandQueue(in commandQueueDescription, out _commandQueue));

		_gfxDevice = new(_device, _commandQueue);
	}

	private void CreateDeviceForWarpAdapter()
	{
		using var factory = _factory.QueryInterface<IDXGIFactory4>();
		IDXGIAdapter* warpPointer = null;
		var adapterGuid = SilkMarshal.GuidOf<IDXGIAdapter>();
		SilkMarshal.ThrowHResult(factory.EnumWarpAdapter(&adapterGuid, (void**)&warpPointer));
		ComPtr<IDXGIAdapter> warp = new(warpPointer);

		var createDeviceResult = _d3d12.CreateDevice(warp, D3DFeatureLevel.Level122, out ComPtr<ID3D12Device> device);
		if (createDeviceResult < 0)
		{
			warp.Dispose();
			throw new InvalidOperationException(
				"WOLF_D3D_ADAPTER=warp: WARP could not create a feature level 12_2 device " +
				$"(D3D12CreateDevice returned 0x{createDeviceResult:X8}). The WARP that ships with Windows stops at " +
				"12_1; put d3d10warp.dll from the Microsoft.Direct3D.WARP NuGet package next to the executable.");
		}

		Console.WriteLine("Rendering on WARP, the Direct3D 12 software adapter.");
		_adapter = warp;
		_device = device;
	}

	private void CreateDeviceForHardwareAdapter()
	{
		var lastCreateDeviceResult = 0;
		var factory = (IDXGIFactory1*) _factory.Handle;
		for (uint adapterIndex = 0; ; adapterIndex++)
		{
			IDXGIAdapter* candidateAdapterPointer = null;
			var enumerateResult = factory->EnumAdapters(adapterIndex, &candidateAdapterPointer);
			if (enumerateResult < 0)
			{
				break;
			}

			ComPtr<IDXGIAdapter> candidateAdapter = new(candidateAdapterPointer);
			ComPtr<ID3D12Device> candidateDevice = default;
			var createDeviceResult = _d3d12.CreateDevice(
				candidateAdapter,
				D3DFeatureLevel.Level122,
				out candidateDevice);
			if (createDeviceResult >= 0)
			{
				_adapter = candidateAdapter;
				_device = candidateDevice;
				return;
			}

			lastCreateDeviceResult = createDeviceResult;
			candidateDevice.Dispose();
			candidateAdapter.Dispose();
		}

		throw new InvalidOperationException(
			$"Unable to create a Direct3D 12 device for any hardware adapter. " +
			$"The last D3D12CreateDevice result was 0x{lastCreateDeviceResult:X8}.");
	}

	private void EnableDebugLayerIfRequested()
	{
		if (GraphicsConfig.EnableD3DDebugLayer == false)
		{
			return;
		}

		if (OperatingSystem.IsWindows() == false)
		{
			return;
		}

		try
		{
			ComPtr<ID3D12Debug> debug = default;
			var hr = _d3d12.GetDebugInterface(out debug);
			if (hr >= 0 && debug.Handle is not null)
			{
				debug.EnableDebugLayer();
			}

			debug.Dispose();
		}
		catch
		{
			// Swallow exceptions; debug layer enable is best-effort.
		}
	}

	private void ConfigureDredIfRequested()
	{
		if (OperatingSystem.IsWindows() == false)
		{
			return;
		}

		ComPtr<ID3D12DeviceRemovedExtendedDataSettings1> settings = default;
		try
		{
			var hr = _d3d12.GetDebugInterface(out settings);
			if (hr < 0 || settings.Handle is null)
			{
				return;
			}

			settings.SetAutoBreadcrumbsEnablement(DredEnablement.ForcedOn);
			settings.SetPageFaultEnablement(DredEnablement.ForcedOn);
			settings.SetBreadcrumbContextEnablement(DredEnablement.ForcedOn);
		}
		catch
		{
			// Best-effort diagnostics only.
		}
		finally
		{
			if (settings.Handle is not null)
			{
				settings.Dispose();
			}
		}
	}

	public IMaterialResources CreateMaterialResources(Material material)
	{
		if (material is null)
		{
			throw new ArgumentNullException(nameof(material));
		}

		// Wrap in abstraction interfaces
		var renderState = new RenderStateDescriptor(
			AbstractionFillMode.Solid,
			AbstractionCullMode.Back,
			depthTestEnabled: true,
			depthWriteEnabled: true,
			BlendMode.Opaque,
			depthCompare: SceneDepth.Compare);

		var pipelineState = new GraphicsPipelineState(
			new(new[]
			{
				TextureFormat.Bgra8Unorm,     // Albedo
				TextureFormat.Rgba16Float,    // Normal
				TextureFormat.Rgba8Unorm,     // Material
				TextureFormat.Rgba16Float,    // Emissive
				TextureFormat.Rgba16Float     // Velocity
			}),
			new AbstractionDepthStencilFormat(TextureFormat.D32Float),
			renderState,
			GraphicsLayoutKind.Material,
			"GBuffer:Material");
		var pipeline = _materialShader.GetPipeline(_gfxDevice, pipelineState);

		var albedoResources = material.AlbedoTexture?.Resources
		                      ?? throw new InvalidOperationException("Material is missing albedo texture resources.");
		var ormResources = material.OrmTexture?.Resources
		                   ?? throw new InvalidOperationException("Material is missing ORM texture resources.");
		var normalResources = material.NormalTexture?.Resources;
		var emissiveResources = material.EmissiveTexture?.Resources;

		return new D3D12MaterialResources
		{
			Pipeline = pipeline,
			AlbedoTexture = albedoResources.ShaderResourceView,
			OrmTexture = ormResources.ShaderResourceView,
			NormalTexture = normalResources?.ShaderResourceView ?? DescriptorHandle.Invalid,
			EmissiveTexture = emissiveResources?.ShaderResourceView ?? DescriptorHandle.Invalid,
			Sampler = GetOrCreateDefaultMaterialSampler()
		};
	}

	public ITextureResources CreateTextureResources(Texture texture)
	{
		if (texture is null)
		{
			throw new ArgumentNullException(nameof(texture));
		}

		if (texture.MipLevels is null || texture.MipLevels.Length == 0)
		{
			throw new ArgumentException("Texture must contain mip data.", nameof(texture));
		}

		var supportsUnorderedAccess = SupportsUnorderedAccess(texture);
		var texDesc = CreateTextureResourceDescription(texture, supportsUnorderedAccess);

		var defaultHeap = new HeapProperties(HeapType.Default);
		ComPtr<ID3D12Resource> gpuTexture;
		SilkMarshal.ThrowHResult(
			_device.CreateCommittedResource(
				&defaultHeap,
				HeapFlags.None,
				in texDesc,
				ResourceStates.CopyDest,
				null,
				out gpuTexture));

		UploadTextureData(texture, in texDesc, gpuTexture, ResourceStates.CopyDest);

		var descriptor = new TextureDescriptor(
			texture.Width,
			texture.Height,
			texture.Format,
			supportsUnorderedAccess ? TextureUsage.ShaderResource | TextureUsage.UnorderedAccess : TextureUsage.ShaderResource,
			mipLevels: texture.MipCount,
			isSrgb: texture.IsSrgb,
			dimension: texture.Dimension,
			depth: texture.Depth);

		var backendTexture = new BackendD3D12Texture();
		backendTexture.Initialize(texture.Name, descriptor, gpuTexture);
		var srvHandle = _gfxDevice.GlobalTable.AllocateShaderResourceView(backendTexture);
		var uavHandle = supportsUnorderedAccess
			? _gfxDevice.GlobalTable.AllocateUnorderedAccessView(backendTexture)
			: DescriptorHandle.Invalid;
		backendTexture.SetHandles(
			srvHandle,
			DescriptorHandle.Invalid,
			uavHandle,
			_gfxDevice.GlobalTable as D3D12DescriptorTable);

		return new D3D12TextureResources
		{
			Texture = backendTexture,
			ShaderResourceView = srvHandle
		};
	}

	public bool TryUpdateTextureResources(Texture texture, ITextureResources resources)
	{
		ArgumentNullException.ThrowIfNull(texture);
		ArgumentNullException.ThrowIfNull(resources);
		if (resources is not D3D12TextureResources d3dResources ||
		    d3dResources.Texture is not BackendD3D12Texture backendTexture)
		{
			return false;
		}

		var supportsUnorderedAccess = SupportsUnorderedAccess(texture);
		var descriptor = backendTexture.Descriptor;
		if (CanUpdateTextureResources(texture, in descriptor) == false)
		{
			return false;
		}

		var texDesc = CreateTextureResourceDescription(texture, supportsUnorderedAccess);
		UploadTextureData(
			texture,
			in texDesc,
			backendTexture.Resource,
			ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
		return true;
	}

	internal static bool CanUpdateTextureResources(Texture texture, in TextureDescriptor descriptor)
	{
		ArgumentNullException.ThrowIfNull(texture);
		var expectedUsage = SupportsUnorderedAccess(texture)
			? TextureUsage.ShaderResource | TextureUsage.UnorderedAccess
			: TextureUsage.ShaderResource;
		return descriptor.Width == texture.Width &&
		       descriptor.Height == texture.Height &&
		       descriptor.Depth == texture.Depth &&
		       descriptor.Dimension == texture.Dimension &&
		       descriptor.Format == texture.Format &&
		       descriptor.MipLevels == texture.MipCount &&
		       descriptor.IsSrgb == texture.IsSrgb &&
		       descriptor.Usage == expectedUsage;
	}

	private ResourceDesc CreateTextureResourceDescription(Texture texture, bool supportsUnorderedAccess)
	{
		return new ResourceDesc
		{
			Dimension = texture.Dimension == TextureDimension.Texture3D
				? ResourceDimension.Texture3D
				: ResourceDimension.Texture2D,
			Alignment = 0,
			Width = (ulong)texture.Width,
			Height = (uint)texture.Height,
			DepthOrArraySize = (ushort)texture.Depth,
			MipLevels = (ushort)texture.MipCount,
			Format = D3D12Device.ToDxgiFormat(texture.Format, texture.IsSrgb),
			SampleDesc = new(1, 0),
			Layout = TextureLayout.LayoutUnknown,
			Flags = supportsUnorderedAccess ? ResourceFlags.AllowUnorderedAccess : ResourceFlags.None
		};
	}

	private void UploadTextureData(
		Texture texture,
		in ResourceDesc texDesc,
		ComPtr<ID3D12Resource> gpuTexture,
		ResourceStates initialState)
	{
		// Subresources are numbered mip-fastest within each array layer: layer * MipCount + mip. Only cubes
		// have more than one layer; a volume's slices live inside each mip's single subresource.
		var arrayLayerCount = TextureFormatUtilities.GetArrayLayerCount(texture.Dimension);
		var subresourceCount = texture.MipCount * arrayLayerCount;
		var layouts = new PlacedSubresourceFootprint[subresourceCount];
		var numRows = new uint[subresourceCount];
		var rowSizeInBytes = new ulong[subresourceCount];
		ulong totalSizeInBytes = 0;
		fixed (PlacedSubresourceFootprint* layoutPtr = layouts)
		fixed (uint* numRowsPtr = numRows)
		fixed (ulong* rowSizePtr = rowSizeInBytes)
		{
			_device.GetCopyableFootprints(
				in texDesc,
				0,
				(uint)subresourceCount,
				0,
				layoutPtr,
				numRowsPtr,
				rowSizePtr,
				&totalSizeInBytes);
		}

		var uploadDesc = new ResourceDesc
		{
			Dimension = ResourceDimension.Buffer,
			Alignment = 0,
			Width = totalSizeInBytes,
			Height = 1,
			DepthOrArraySize = 1,
			MipLevels = 1,
			Format = Format.FormatUnknown,
			SampleDesc = new(1, 0),
			Layout = TextureLayout.LayoutRowMajor,
			Flags = ResourceFlags.None
		};

		var uploadHeap = new HeapProperties(HeapType.Upload);
		ComPtr<ID3D12Resource> uploadBuffer;
		SilkMarshal.ThrowHResult(
			_device.CreateCommittedResource(
				&uploadHeap,
				HeapFlags.None,
				in uploadDesc,
				ResourceStates.GenericRead,
				null,
				out uploadBuffer));

		byte* mapped = null;
		SilkMarshal.ThrowHResult(uploadBuffer.Map(0, (Range*)null, (void**)&mapped));
		try
		{
			for (var subresource = 0; subresource < subresourceCount; subresource++)
			{
				var mipIndex = subresource % texture.MipCount;
				var arrayLayer = subresource / texture.MipCount;
				var mip = texture.MipLevels[mipIndex];
				var rowPitch = (ulong)layouts[subresource].Footprint.RowPitch;
				var rowsPerSlice = (ulong)numRows[subresource];
				// Volume footprints lay slices out back to back, each rowsPerSlice rows at rowPitch.
				// 2D textures and cube faces are the single-slice case.
				var sliceCount = Math.Max(1u, layouts[subresource].Footprint.Depth);
				var sourceRowSize = (ulong)TextureFormatUtilities.GetBytesPerRow(texture.Format, mip.Width);
				var sourceSubresourceSize = sliceCount * rowsPerSlice * sourceRowSize;
				// A cube mip holds its faces back to back, so each face starts one subresource further in.
				var sourceOffset = (ulong)arrayLayer * sourceSubresourceSize;
				if ((ulong)mip.Data.Length < sourceOffset + sourceSubresourceSize)
				{
					throw new ArgumentException(
						$"Texture '{texture.Name}' mip {mipIndex} data is smaller than its {texture.Format} footprint.",
						nameof(texture));
				}

				fixed (byte* src = mip.Data)
				{
					for (ulong slice = 0; slice < sliceCount; slice++)
					{
						var destSlice = mapped + layouts[subresource].Offset + slice * rowsPerSlice * rowPitch;
						var srcSlice = src + sourceOffset + slice * rowsPerSlice * sourceRowSize;
						for (ulong row = 0; row < rowsPerSlice; row++)
						{
							Buffer.MemoryCopy(srcSlice + row * sourceRowSize, destSlice + row * rowPitch,
								sourceRowSize, sourceRowSize);
						}
					}
				}
			}
		}
		finally
		{
			uploadBuffer.Unmap(0, (Range*)null);
		}

		// The copy goes on the graphics queue ahead of any frame submitted after it, so those frames see the data, but
		// the CPU does not wait for it. The staging buffer is released once the next frame, queued after the copy, has
		// finished on the GPU.
		var commandList = (D3D12CommandList)_gfxDevice.BeginGraphics();
		commandList.SetDebugName("Texture upload");
		var uploadCommandList = commandList.NativeCommandList;
		var shaderReadState = ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource;
		if (initialState != ResourceStates.CopyDest)
		{
			var copyBarrier = new ResourceBarrier { Type = ResourceBarrierType.Transition, Flags = ResourceBarrierFlags.None };
			copyBarrier.Anonymous.Transition = new()
			{
				PResource = gpuTexture.Handle,
				Subresource = D3D12.ResourceBarrierAllSubresources,
				StateBefore = initialState,
				StateAfter = ResourceStates.CopyDest
			};
			uploadCommandList->ResourceBarrier(1, &copyBarrier);
		}

		for (var subresource = 0; subresource < subresourceCount; subresource++)
		{
			var destLocation = new TextureCopyLocation
			{
				PResource = gpuTexture.Handle,
				Type = TextureCopyType.SubresourceIndex
			};
			destLocation.Anonymous.SubresourceIndex = (uint)subresource;

			var srcLocation = new TextureCopyLocation
			{
				PResource = uploadBuffer.Handle,
				Type = TextureCopyType.PlacedFootprint
			};
			srcLocation.Anonymous.PlacedFootprint = layouts[subresource];

			uploadCommandList->CopyTextureRegion(&destLocation, 0, 0, 0, &srcLocation, (Box*)null);
		}

		var textureBarrier = new ResourceBarrier { Type = ResourceBarrierType.Transition, Flags = ResourceBarrierFlags.None };
		textureBarrier.Anonymous.Transition = new()
		{
			PResource = gpuTexture.Handle,
			Subresource = D3D12.ResourceBarrierAllSubresources,
			StateBefore = ResourceStates.CopyDest,
			StateAfter = shaderReadState
		};
		uploadCommandList->ResourceBarrier(1, &textureBarrier);

		_gfxDevice.Submit(commandList);
		var retiredUploadBuffer = uploadBuffer;
		_gfxDevice.Retire(() => retiredUploadBuffer.Dispose(), "Texture upload buffer");
	}

	private static bool SupportsUnorderedAccess(Texture texture)
	{
		return texture is not null &&
		       texture.Dimension == TextureDimension.Texture2D &&
		       TextureFormatUtilities.SupportsUnorderedAccess(texture.Format, texture.IsSrgb);
	}


	public IGfxDevice GetGfxDevice()
	{
		return _gfxDevice;
	}

	public Int2 GetFrameBufferSize()
	{
		return _framebufferSize;
	}

	public Int2 GetWindowSize()
	{
		if (_window is null)
		{
			return _framebufferSize;
		}

		var size = _window.Size;
		if (size.X <= 0 || size.Y <= 0)
		{
			return _framebufferSize;
		}

		return new Int2(size.X, size.Y);
	}

	private const uint PresentAllowTearing = 0x00000200;

	private bool QueryAllowTearingSupport()
	{
		IDXGIFactory5* factory5 = null;
		var factory5Guid = IDXGIFactory5.Guid;
		if (_factory.Handle->QueryInterface(ref factory5Guid, (void**) &factory5) < 0 || factory5 is null)
		{
			return false;
		}

		var allowTearing = 0;
		var result = factory5->CheckFeatureSupport(
			Silk.NET.DXGI.Feature.PresentAllowTearing,
			&allowTearing,
			(uint) sizeof(int));
		factory5->Release();

		return result >= 0 && allowTearing != 0;
	}

	private void CreateSwapchain()
	{
		_allowTearing = QueryAllowTearingSupport();
		_swapchainFlags = _allowTearing ? (uint) SwapChainFlag.AllowTearing : 0u;

		var swapChainDesc = new SwapChainDesc1
		{
			BufferCount = FrameCount,
			Format = Format.FormatB8G8R8A8Unorm,
			BufferUsage = DXGI.UsageRenderTargetOutput,
			SwapEffect = SwapEffect.FlipDiscard,
			SampleDesc = new(1, 0),
			Flags = _swapchainFlags,
			Width = (uint) Math.Max(_framebufferSize.X, 1),
			Height = (uint) Math.Max(_framebufferSize.Y, 1)
		};

		var factoryPtr = _factory.Handle;
		var queuePtr = (IUnknown*) _commandQueue.Handle;
		IDXGISwapChain1* swapChain1 = null;
		var swapchainResult = factoryPtr->CreateSwapChainForHwnd(
			queuePtr,
			_windowHandle,
			&swapChainDesc,
			null,
			null,
			&swapChain1);
		SilkMarshal.ThrowHResult(swapchainResult);

		IDXGISwapChain3* swapChain3 = null;
		var swapChain3Guid = IDXGISwapChain3.Guid;
		SilkMarshal.ThrowHResult(swapChain1->QueryInterface(ref swapChain3Guid, (void**) &swapChain3));
		_swapchain = new(swapChain3);

		swapChain1->Release();

		_backbufferIndex = _swapchain.GetCurrentBackBufferIndex();
	}

	private void CreateRtvHeapAndTargets()
	{
		var rtvHeapDesc = new DescriptorHeapDesc
		{
			Type = DescriptorHeapType.Rtv,
			NumDescriptors = FrameCount,
			Flags = DescriptorHeapFlags.None,
			NodeMask = 0
		};

		SilkMarshal.ThrowHResult(_device.CreateDescriptorHeap(in rtvHeapDesc, out _rtvHeap));
		_rtvDescriptorSize = _device.GetDescriptorHandleIncrementSize(DescriptorHeapType.Rtv);

		var rtvHandle = _rtvHeap.GetCPUDescriptorHandleForHeapStart();
		for (var i = 0; i < FrameCount; i++)
		{
			_rtvCpuHandles[i] = rtvHandle;
			SilkMarshal.ThrowHResult(_swapchain.GetBuffer((uint) i, out _renderTargets[i]));
			_device.CreateRenderTargetView(_renderTargets[i], null, rtvHandle);
			rtvHandle.Ptr += _rtvDescriptorSize;
		}
	}

	private void CreateCommandAllocatorsAndList()
	{
		for (var i = 0; i < FrameCount; i++)
		{
			SilkMarshal.ThrowHResult(_device.CreateCommandAllocator(CommandListType.Direct, out _commandAllocators[i]));
		}
		// Command lists are now created per-pass by the render graph
	}

	private void CreateSyncObjects()
	{
		SilkMarshal.ThrowHResult(_device.CreateFence(0, FenceFlags.None, out _fence));
		_fenceValue = 0;
		_fenceEvent = CreateEventEx(nint.Zero, null, 0, 0x1F0003);
		if (_fenceEvent == nint.Zero)
		{
			throw new InvalidOperationException("Failed to create fence event.");
		}
	}


	private void EnsurePackedGeometryBuffers()
	{
		_packedVertexBuffer ??= CreatePackedVertexBuffer(DefaultPackedVertexBufferBytes);
		_packedIndexBuffer ??= CreatePackedIndexBuffer(DefaultPackedIndexBufferBytes);
	}

	private IGfxBuffer CreatePackedVertexBuffer(ulong sizeInBytes) => _gfxDevice.CreateBuffer(new BufferDescriptor(
		sizeInBytes,
		BufferUsage.Vertex | BufferUsage.Structured,
		BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource,
		name: "PackedMeshVertexBuffer"));

	private IGfxBuffer CreatePackedIndexBuffer(ulong sizeInBytes) => _gfxDevice.CreateBuffer(new BufferDescriptor(
		sizeInBytes,
		BufferUsage.Index | BufferUsage.Structured,
		BufferFlags.AllowShaderResource,
		name: "PackedMeshIndexBuffer"));

	private static ulong ParsePositiveUlongEnvironmentVariable(string name, ulong fallback)
	{
		var raw = Environment.GetEnvironmentVariable(name);
		if (ulong.TryParse(raw, out var parsed) && parsed > 0)
		{
			return parsed;
		}

		return fallback;
	}

	private static ulong GrowCapacity(ulong currentCapacity, ulong requiredCapacity, ulong minimumCapacity)
	{
		var capacity = currentCapacity > 0 ? currentCapacity : minimumCapacity;
		while (capacity < requiredCapacity)
		{
			capacity = checked(capacity * 2);
		}

		return capacity;
	}

	private void LogPackedCapacityLimitOnce(
		ulong requiredVertexBytes,
		ulong requiredIndexBytes,
		ulong targetVertexCapacity,
		ulong targetIndexCapacity)
	{
		if (_loggedPackedCapacityLimit)
		{
			return;
		}

		_loggedPackedCapacityLimit = true;
		Console.WriteLine(
			$"Packed geometry capacity cap reached. requiredVertexBytes={requiredVertexBytes}, requiredIndexBytes={requiredIndexBytes}, targetVertexCapacity={targetVertexCapacity}, targetIndexCapacity={targetIndexCapacity}, maxVertexBytes={MaxPackedVertexBufferBytes}, maxIndexBytes={MaxPackedIndexBufferBytes}.");
	}

	/// <summary>
	/// Grows the packed geometry buffers so the given byte counts fit, doubling until they do. Returns
	/// false once the growth ceiling is reached, leaving the existing buffers untouched so the caller can
	/// degrade rather than take the process down.
	/// </summary>
	private bool EnsurePackedGeometryCapacity(ulong requiredVertexBytes, ulong requiredIndexBytes)
	{
		EnsurePackedGeometryBuffers();
		if (_packedVertexBuffer is null || _packedIndexBuffer is null)
		{
			throw new InvalidOperationException("Packed geometry buffers are unavailable.");
		}

		var currentVertexCapacity = _packedVertexBuffer.Descriptor.SizeInBytes;
		var currentIndexCapacity = _packedIndexBuffer.Descriptor.SizeInBytes;
		var targetVertexCapacity = GrowCapacity(currentVertexCapacity, requiredVertexBytes, DefaultPackedVertexBufferBytes);
		var targetIndexCapacity = GrowCapacity(currentIndexCapacity, requiredIndexBytes, DefaultPackedIndexBufferBytes);
		if (targetVertexCapacity > MaxPackedVertexBufferBytes || targetIndexCapacity > MaxPackedIndexBufferBytes)
		{
			LogPackedCapacityLimitOnce(requiredVertexBytes, requiredIndexBytes, targetVertexCapacity, targetIndexCapacity);
			_hardeningStats.IncrementPackedCapacityFailures();
			return false;
		}

		var growVertex = targetVertexCapacity > currentVertexCapacity;
		var growIndex = targetIndexCapacity > currentIndexCapacity;
		if (growVertex == false && growIndex == false)
		{
			return true;
		}

		// The in-flight frame may still be reading the buffers about to be replaced, and the copy below
		// has to observe everything the skinning pass has written into them.
		_gfxDevice.WaitForIdle();
		if (growVertex)
		{
			_packedVertexBuffer = ReplacePackedBuffer(
				_packedVertexBuffer,
				CreatePackedVertexBuffer(targetVertexCapacity),
				Math.Min(_packedVertexRanges.EndBytes, currentVertexCapacity),
				isVertexBuffer: true);
		}

		if (growIndex)
		{
			_packedIndexBuffer = ReplacePackedBuffer(
				_packedIndexBuffer,
				CreatePackedIndexBuffer(targetIndexCapacity),
				Math.Min(_packedIndexRanges.EndBytes, currentIndexCapacity),
				isVertexBuffer: false);
		}

		_packedGeometryGeneration++;
		return true;
	}

	/// <summary>
	/// Publishes a grown packed buffer: copies the live bytes across, repoints every resident mesh at it,
	/// and retires the old one. Meshes keep their byte offsets, so only the buffer identity changes.
	/// </summary>
	private IGfxBuffer ReplacePackedBuffer(
		IGfxBuffer oldBuffer,
		IGfxBuffer newBuffer,
		ulong usedBytes,
		bool isVertexBuffer)
	{
		if (oldBuffer is D3D12Buffer source && newBuffer is D3D12Buffer destination)
		{
			_gfxDevice.CopyBufferContents(source, destination, usedBytes);
		}
		else
		{
			throw new InvalidOperationException("Direct3D12 packed geometry buffers must be backed by D3D12Buffer.");
		}

		foreach (var mesh in _meshResources.Owners)
		{
			if (isVertexBuffer)
			{
				mesh.VertexBuffer = newBuffer;
			}
			else
			{
				mesh.IndexBuffer = newBuffer;
			}
		}

		// The old descriptor slot would otherwise leak, and the draw stream picks the new buffer up when
		// GpuDrawPass re-registers each mesh's buffers on its next update.
		_bindlessRegistry.RegisterBuffer(newBuffer);
		_bindlessRegistry.UnregisterBuffer(oldBuffer);

		// Frames in flight still draw from the old buffer.
		_gfxDevice.Retire(() => (oldBuffer as IDisposable)?.Dispose(), isVertexBuffer ? "Packed vertex buffer" : "Packed index buffer");

		return newBuffer;
	}

	private PackedMeshRanges CreateMeshResources(Mesh mesh)
	{
		ArgumentNullException.ThrowIfNull(mesh);
		if (mesh.Vertices.Length == 0 || mesh.Indices.Length == 0)
		{
			throw new InvalidOperationException("Mesh must contain vertex and index data.");
		}

		EnsurePackedGeometryBuffers();
		var vertices = PackVertices(mesh);
		var vertexCount = vertices.Length;

		var vertexStride = (uint)Unsafe.SizeOf<VertexData>();
		var vertexDataSize = (ulong)vertexStride * (uint)vertexCount;
		var indexDataSize = ShadowIndexBuffers.GetSizeInBytes(mesh);
		var vertexOffsetBytes = _packedVertexRanges.Allocate(vertexDataSize);
		var indexOffsetBytes = _packedIndexRanges.Allocate(indexDataSize);
		var shadowIndices = new ShadowIndexBuffers(mesh, indexOffsetBytes);
		if (EnsurePackedGeometryCapacity(_packedVertexRanges.EndBytes, _packedIndexRanges.EndBytes) == false)
		{
			_packedVertexRanges.Release(vertexOffsetBytes, vertexDataSize);
			_packedIndexRanges.Release(indexOffsetBytes, indexDataSize);

			// Past the growth ceiling the mesh gets a zero-index proxy instead of an exception: one scene
			// too large for the cap should cost its geometry, not the whole frame. The cap breach is
			// already logged by EnsurePackedGeometryCapacity.
			_hardeningStats.IncrementFallbackProxySubstitutions();
			mesh.VertexBuffer = _packedVertexBuffer;
			mesh.IndexBuffer = _packedIndexBuffer;
			mesh.StrideInBytes = vertexStride;
			mesh.IndexCount = 0;
			mesh.PackedVertexOffsetBytes = 0;
			mesh.PackedIndexOffsetBytes = 0;
			mesh.PackedShadowOpaqueIndexOffsetBytes = 0;
			mesh.PackedShadowAlphaTestIndexOffsetBytes = 0;
			mesh.PackedBaseVertex = 0;
			return default;
		}

		// Growth replaces the buffer objects, so these are read only after capacity has been secured.
		var vertexBuffer = _packedVertexBuffer ?? throw new InvalidOperationException("Packed geometry buffers were lost during growth.");
		var indexBuffer = _packedIndexBuffer ?? throw new InvalidOperationException("Packed geometry buffers were lost during growth.");
		if (vertexBuffer is not IWritableGpuBuffer writableVertexBuffer ||
		    indexBuffer is not IWritableGpuBuffer writableIndexBuffer)
		{
			throw new InvalidOperationException("Direct3D12 packed mesh buffers must support CPU uploads.");
		}

		writableVertexBuffer.Write<VertexData>(vertices, vertexOffsetBytes / vertexStride);
		shadowIndices.Upload(writableIndexBuffer);

		mesh.VertexBuffer = vertexBuffer;
		mesh.IndexBuffer = indexBuffer;
		mesh.StrideInBytes = vertexStride;
		mesh.IndexCount = (uint)mesh.Indices.Length;
		mesh.PackedVertexOffsetBytes = vertexOffsetBytes;
		shadowIndices.AssignOffsets(mesh);
		mesh.PackedBaseVertex = checked((int)(vertexOffsetBytes / vertexStride));

		return new PackedMeshRanges(vertexOffsetBytes, vertexDataSize, indexOffsetBytes, indexDataSize);
	}

	/// <summary>
	/// The mesh's vertices in the packed vertex format. The first frame of a large scene packs millions of vertices,
	/// so the arrays are read once rather than per vertex, and a large mesh is packed on several threads.
	/// </summary>
	private static VertexData[] PackVertices(Mesh mesh)
	{
		var positions = mesh.Vertices;
		var normals = mesh.Normals;
		var uvs = mesh.UVs;
		var tangents = mesh.Tangents;
		var vertices = GC.AllocateUninitializedArray<VertexData>(positions.Length);
		const int ChunkSize = 16384;
		if (positions.Length <= ChunkSize)
		{
			PackVertexRange(positions, normals, uvs, tangents, vertices, 0, positions.Length);
			return vertices;
		}

		Parallel.For(0, (positions.Length + ChunkSize - 1) / ChunkSize, chunk =>
		{
			var start = chunk * ChunkSize;
			PackVertexRange(positions, normals, uvs, tangents, vertices, start, Math.Min(start + ChunkSize, positions.Length));
		});
		return vertices;
	}

	private static void PackVertexRange(
		Vector4[] positions,
		Vector3[] normals,
		Vector2[] uvs,
		Vector4[] tangents,
		VertexData[] vertices,
		int start,
		int end)
	{
		for (var i = start; i < end; i++)
		{
			ref var vertex = ref vertices[i];
			var position = positions[i];
			vertex.Position = new Vector3(position.X, position.Y, position.Z);
			vertex.Normal = i < normals.Length ? normals[i] : Vector3.UnitY;
			vertex.TexCoord = i < uvs.Length ? uvs[i] : Vector2.Zero;
			vertex.Tangent = i < tangents.Length ? tangents[i] : new Vector4(1, 0, 0, 1);
		}
	}

	public void EnsureMeshResources(Mesh mesh)
	{
		if (_meshResources.Contains(mesh))
		{
			return;
		}

		_meshResources.Set(mesh, CreateMeshResources(mesh));
		mesh.ReleaseCpuGeometryAfterUpload();
	}

	public void EnsureSkinnedInstanceResources(Mesh skinnedInstance)
	{
		ArgumentNullException.ThrowIfNull(skinnedInstance);
		var source = skinnedInstance.SkinningSource
			?? throw new InvalidOperationException("Mesh is not a skinned instance.");

		// Unconditionally, before the instance check: the instance may already have been uploaded
		// through the ordinary mesh path, but the skinning shader reads its bind pose out of the
		// source's range, so the source has to be resident either way.
		EnsureMeshResources(source);
		if (source.VertexBuffer is null || source.IndexBuffer is null)
		{
			return;
		}

		if (_meshResources.Contains(skinnedInstance))
		{
			return;
		}

		EnsurePackedGeometryBuffers();
		var vertexStride = (uint)Unsafe.SizeOf<VertexData>();
		var vertexCount = skinnedInstance.VertexCount;
		var vertexRangeBytes = (ulong)vertexStride * (uint)vertexCount;

		var vertexOffsetBytes = _packedVertexRanges.Allocate(vertexRangeBytes);
		if (EnsurePackedGeometryCapacity(_packedVertexRanges.EndBytes, _packedIndexRanges.EndBytes) == false)
		{
			// Leaving the instance unregistered skips its draw rather than aborting the frame; the
			// source mesh it was cloned from stays resident and keeps drawing.
			_packedVertexRanges.Release(vertexOffsetBytes, vertexRangeBytes);
			_hardeningStats.IncrementFallbackProxySubstitutions();
			return;
		}

		var vertexBuffer = _packedVertexBuffer ?? throw new InvalidOperationException("Packed geometry buffers were lost during growth.");
		if (vertexBuffer is not IWritableGpuBuffer writableVertexBuffer)
		{
			throw new InvalidOperationException("Direct3D12 packed mesh buffers must support CPU uploads.");
		}

		// Seed the range with the bind pose so the instance is drawable even on the first frame,
		// before any skinning dispatch has run.
		var bindPose = new VertexData[vertexCount];
		for (var i = 0; i < vertexCount; i++)
		{
			bindPose[i].Position = new Vector3(
				skinnedInstance.Vertices[i].X,
				skinnedInstance.Vertices[i].Y,
				skinnedInstance.Vertices[i].Z);
			bindPose[i].Normal = i < skinnedInstance.Normals.Length ? skinnedInstance.Normals[i] : Vector3.UnitY;
			bindPose[i].TexCoord = i < skinnedInstance.UVs.Length ? skinnedInstance.UVs[i] : Vector2.Zero;
			bindPose[i].Tangent = i < skinnedInstance.Tangents.Length ? skinnedInstance.Tangents[i] : new Vector4(1, 0, 0, 1);
		}

		writableVertexBuffer.Write<VertexData>(bindPose, vertexOffsetBytes / vertexStride);

		skinnedInstance.VertexBuffer = vertexBuffer;
		skinnedInstance.IndexBuffer = source.IndexBuffer;
		skinnedInstance.StrideInBytes = vertexStride;
		skinnedInstance.IndexCount = source.IndexCount;
		skinnedInstance.PackedVertexOffsetBytes = vertexOffsetBytes;
		skinnedInstance.PackedIndexOffsetBytes = source.PackedIndexOffsetBytes;
		skinnedInstance.PackedShadowOpaqueIndexOffsetBytes = source.PackedShadowOpaqueIndexOffsetBytes;
		skinnedInstance.PackedShadowAlphaTestIndexOffsetBytes = source.PackedShadowAlphaTestIndexOffsetBytes;
		skinnedInstance.PackedBaseVertex = checked((int)(vertexOffsetBytes / vertexStride));

		// The indices are the source's.
		_meshResources.Set(skinnedInstance, new PackedMeshRanges(vertexOffsetBytes, vertexRangeBytes, 0, 0));
	}

    public SkinnedGeometryResourceStatistics GetSkinnedGeometryResourceStatistics()
    {
        var meshes = _meshResources.Owners.Where(mesh => mesh.IsSkinnedInstance);
        return new(meshes.Count(), (ulong)meshes.Sum(mesh => (long)mesh.VertexCount * Marshal.SizeOf<VertexData>()));
    }

	public void ReleaseMeshResources(Mesh mesh)
	{
		ArgumentNullException.ThrowIfNull(mesh);
		if (_meshResources.Remove(mesh, out var ranges) == false)
		{
			return;
		}

		ReleasePackedRanges(ranges);
		mesh.VertexBuffer = null;
		mesh.IndexBuffer = null;
		mesh.StrideInBytes = 0;
		mesh.IndexCount = 0;
		mesh.PackedVertexOffsetBytes = 0;
		mesh.PackedIndexOffsetBytes = 0;
		mesh.PackedShadowOpaqueIndexOffsetBytes = 0;
		mesh.PackedShadowAlphaTestIndexOffsetBytes = 0;
		mesh.PackedBaseVertex = 0;
	}

	public void ReleaseCollectedMeshes()
	{
		var orphans = _meshResources.TakeOrphans();
		for (var i = 0; i < orphans.Count; i++)
		{
			var ranges = orphans[i];
			_gfxDevice.Retire(() => ReleasePackedRanges(ranges), "Collected mesh geometry");
		}
	}

	private void ReleasePackedRanges(PackedMeshRanges ranges)
	{
		_packedVertexRanges.Release(ranges.VertexOffsetBytes, ranges.VertexBytes);
		_packedIndexRanges.Release(ranges.IndexOffsetBytes, ranges.IndexBytes);
	}

	public IGfxBuffer GetPackedMeshVertexBuffer() => _packedVertexBuffer!;

	public IGfxBuffer GetPackedMeshIndexBuffer() => _packedIndexBuffer!;

	public ulong PackedGeometryGeneration => _packedGeometryGeneration;

	public uint GetPackedMeshVertexStride() => (uint)Unsafe.SizeOf<VertexData>();

	public bool SupportsGpuCapture => D3D12ProgrammaticCapture.IsAvailable;

	public bool IsGpuCaptureActive => _isGpuCaptureActive;

	public string LastGpuCapturePath => _lastGpuCapturePath;

	public bool TryStartGpuCapture(string outputPath, out string error)
	{
		if (_isGpuCaptureActive)
		{
			error = "GPU capture is already active.";
			return false;
		}

		if (D3D12ProgrammaticCapture.TryBeginCapture(out error) == false)
		{
			return false;
		}

		// PIX chooses the capture's filename itself, so the requested path is only what we report back.
		_lastGpuCapturePath = outputPath ?? string.Empty;
		_isGpuCaptureActive = true;
		Console.WriteLine("[gpu capture] started; the capture covers everything submitted until it is stopped.");
		return true;
	}

	public bool TryStopGpuCapture(out string error)
	{
		if (_isGpuCaptureActive == false)
		{
			error = "GPU capture is not active.";
			return false;
		}

		_isGpuCaptureActive = false;
		if (D3D12ProgrammaticCapture.TryEndCapture(out error) == false)
		{
			return false;
		}

		Console.WriteLine("[gpu capture] stopped; pixtool has written the capture.");
		return true;
	}

	private DescriptorHandle GetOrCreateDefaultMaterialSampler()
	{
		if (_defaultMaterialSamplerHandle.IsValid)
		{
			return _defaultMaterialSamplerHandle;
		}

		var sampler = new SamplerDescriptor(
			FilterMode.Anisotropic,
			AddressMode.Wrap,
			AddressMode.Wrap,
			AddressMode.Wrap,
			maxAnisotropy: 16.0f);
		_defaultMaterialSamplerHandle = _gfxDevice.GlobalTable.AllocateSampler(sampler);
		return _defaultMaterialSamplerHandle;
	}

	private void OnUpdate(double deltaSeconds)
	{
		// Command processing is now handled by the render graph
	}

	private void OnFramebufferResize(Int2 windowSize)
	{
		if (windowSize.X == 0 || windowSize.Y == 0)
		{
			return;
		}

		_windowFramebufferSize = windowSize;
		if (_swapchain.Handle is null || _commandQueue.Handle is null || _fence.Handle is null)
		{
			return;
		}

		var newSize = ResolveBackbufferSize();
		if (newSize == _framebufferSize)
		{
			return;
		}

		Screen.CurrentResolution = newSize;
		_framebufferSize = newSize;

		WaitForGpu();

		for (var i = 0; i < FrameCount; i++)
		{
			if (_renderTargets[i].Handle is not null)
			{
				_renderTargets[i].Dispose();
			}
		}

		if (_rtvHeap.Handle is not null)
		{
			_rtvHeap.Dispose();
		}

		SilkMarshal.ThrowHResult(_swapchain.ResizeBuffers(FrameCount, (uint) newSize.X, (uint) newSize.Y,
			Format.FormatB8G8R8A8Unorm, _swapchainFlags));
		_backbufferIndex = _swapchain.GetCurrentBackBufferIndex();

		CreateRtvHeapAndTargets();
		if (_gfxDevice is ITexturePoolDevice poolDevice)
		{
			poolDevice.ClearTexturePool();
		}
	}

	public void BeginFrame()
	{
		_gfxDevice.ResetConstantUploadStats();

		var frameIdx = _backbufferIndex;

		// Wait only until the GPU is done with the backbuffer we are about to reuse. Waiting on the most
		// recent submission instead would serialize the CPU against the previous frame's entire GPU
		// workload, leaving no CPU/GPU overlap. Per-frame GPU-visible buffers are slot-rotated over
		// GpuDrawResources.MaxFramesInFlight, and the transient texture, command list, and constant upload
		// pools are all fence-gated, so several frames may safely be in flight.
		if (_fence.GetCompletedValue() < _frameFenceValues[frameIdx])
		{
			SilkMarshal.ThrowHResult(_fence.SetEventOnCompletion(_frameFenceValues[frameIdx], (void*) _fenceEvent));
			WaitForSingleObject(_fenceEvent, 0xFFFFFFFF);
		}
	}

	public void Render(
		RenderGraphResourceRegistry resourceRegistry,
		RenderGraphResourceHandle finalColor)
	{
		var finalColorResource = resourceRegistry.GetTexture(finalColor);
		var finalColorTexture = finalColorResource as ID3D12BackendTexture
		                        ?? throw new InvalidOperationException(
			                        "Render graph returned a texture incompatible with the Direct3D12 backend.");
		var swapchainBackbuffer = _renderTargets[_backbufferIndex].Handle;
		if (swapchainBackbuffer is null)
		{
			throw new InvalidOperationException("Active swapchain backbuffer is unavailable.");
		}

		var presentCommandList = _gfxDevice.BeginGraphics() as D3D12CommandList
		                         ?? throw new InvalidOperationException("Failed to create present command list.");
		presentCommandList.SetDebugName("Present");
		var nativeCommandList = (ID3D12GraphicsCommandList*) presentCommandList.CommandList.Handle;

		ResourceBarrier finalColorToCopySource = new() {Type = ResourceBarrierType.Transition, Flags = ResourceBarrierFlags.None};
		finalColorToCopySource.Anonymous.Transition = new()
		{
			PResource = finalColorTexture.Resource,
			Subresource = D3D12.ResourceBarrierAllSubresources,
			StateBefore = ResourceStates.RenderTarget,
			StateAfter = ResourceStates.CopySource
		};
		nativeCommandList->ResourceBarrier(1, &finalColorToCopySource);

		ResourceBarrier swapchainToCopyDest = new() {Type = ResourceBarrierType.Transition, Flags = ResourceBarrierFlags.None};
		swapchainToCopyDest.Anonymous.Transition = new()
		{
			PResource = swapchainBackbuffer,
			Subresource = D3D12.ResourceBarrierAllSubresources,
			StateBefore = ResourceStates.Present,
			StateAfter = ResourceStates.CopyDest
		};
		nativeCommandList->ResourceBarrier(1, &swapchainToCopyDest);

		nativeCommandList->CopyResource(swapchainBackbuffer, finalColorTexture.Resource);

		ResourceBarrier finalColorBackToRenderTarget = new() {Type = ResourceBarrierType.Transition, Flags = ResourceBarrierFlags.None};
		finalColorBackToRenderTarget.Anonymous.Transition = new()
		{
			PResource = finalColorTexture.Resource,
			Subresource = D3D12.ResourceBarrierAllSubresources,
			StateBefore = ResourceStates.CopySource,
			StateAfter = ResourceStates.RenderTarget
		};
		nativeCommandList->ResourceBarrier(1, &finalColorBackToRenderTarget);

		ResourceBarrier swapchainToPresent = new() {Type = ResourceBarrierType.Transition, Flags = ResourceBarrierFlags.None};
		swapchainToPresent.Anonymous.Transition = new()
		{
			PResource = swapchainBackbuffer,
			Subresource = D3D12.ResourceBarrierAllSubresources,
			StateBefore = ResourceStates.CopyDest,
			StateAfter = ResourceStates.Present
		};
		nativeCommandList->ResourceBarrier(1, &swapchainToPresent);

		_gfxDevice.Submit(presentCommandList, GpuSubmissionKind.PrimaryFrame);

		var vsyncEnabled = _vsyncRequested;
		var presentInterval = vsyncEnabled ? 1u : 0u;
		// The tearing flag is only legal at SyncInterval 0 on a swapchain created with SwapChainFlag.AllowTearing.
		var presentFlags = !vsyncEnabled && _allowTearing ? PresentAllowTearing : 0u;
		var presentResult = _swapchain.Present(presentInterval, presentFlags);
		if (presentResult < 0)
		{
			DumpDxgiDebugMessages("Present failure");
			var removalReason = _device.GetDeviceRemovedReason();
			var message =
				$"IDXGISwapChain::Present failed with HRESULT 0x{presentResult:X8}. DeviceRemovedReason=0x{removalReason:X8}.";

			throw new InvalidOperationException(message);
		}

		_fenceValue++;
		SilkMarshal.ThrowHResult(_commandQueue.Signal(_fence, _fenceValue));
		_frameFenceValues[_backbufferIndex] = _fenceValue;

		_backbufferIndex = _swapchain.GetCurrentBackBufferIndex();
	}

	private void DumpDxgiDebugMessages(string context)
	{
		if (GraphicsConfig.EnableD3DDebugLayer == false)
		{
			return;
		}

		ComPtr<IDXGIInfoQueue> infoQueue = default;
		try
		{
			var hr = _dxgi.GetDebugInterface1(0, out infoQueue);
			if (hr < 0 || infoQueue.Handle is null)
			{
				return;
			}

			var messageCount = infoQueue.GetNumStoredMessages(DxgiDebugAll);
			if (messageCount == 0)
			{
				return;
			}

			Console.WriteLine($"DXGI debug messages ({context}): {messageCount}");
			for (ulong i = 0; i < messageCount; i++)
			{
				nuint messageLength = 0;
				hr = infoQueue.GetMessageA(DxgiDebugAll, i, (InfoQueueMessage*)null, ref messageLength);
				if (hr < 0 || messageLength == 0)
				{
					continue;
				}

				var messageMemory = NativeMemory.Alloc(messageLength);
				try
				{
					var message = (InfoQueueMessage*)messageMemory;
					hr = infoQueue.GetMessageA(DxgiDebugAll, i, message, ref messageLength);
					if (hr < 0)
					{
						continue;
					}

					var descriptionLength = checked((int)message->DescriptionByteLength);
					if (descriptionLength > 0)
					{
						descriptionLength--;
					}

					var description = Marshal.PtrToStringAnsi((nint)message->PDescription, descriptionLength) ?? string.Empty;
					Console.WriteLine($"[DXGI {message->Severity}] ({message->Category}/{message->ID}) {description}");
				}
				finally
				{
					NativeMemory.Free(messageMemory);
				}
			}

			infoQueue.ClearStoredMessages(DxgiDebugAll);
		}
		catch
		{
			// Best-effort diagnostics only.
		}
		finally
		{
			if (infoQueue.Handle is not null)
			{
				infoQueue.Dispose();
			}
		}
	}

	private void DumpDredData(string context)
	{
		if (_device.Handle is null || _device.GetDeviceRemovedReason() >= 0)
		{
			return;
		}

		ComPtr<ID3D12DeviceRemovedExtendedData1> dred = default;
		try
		{
			dred = _device.QueryInterface<ID3D12DeviceRemovedExtendedData1>();
			if (dred.Handle is null)
			{
				return;
			}

			// The removal reason separates a hang (DXGI_ERROR_DEVICE_HUNG, 0x887A0006, a shader or indirect
			// draw that never retired) from a bad access (DXGI_ERROR_DEVICE_REMOVED plus a page fault below),
			// which are diagnosed in completely different directions.
			Console.WriteLine($"DRED data ({context}): removal reason 0x{(uint) _device.GetDeviceRemovedReason():X8}");
			DredAutoBreadcrumbsOutput1 breadcrumbs = default;
			if (dred.GetAutoBreadcrumbsOutput1(&breadcrumbs) >= 0)
			{
				var node = breadcrumbs.PHeadAutoBreadcrumbNode;
				for (var nodeIndex = 0; node is not null && nodeIndex < 256; nodeIndex++, node = node->PNext)
				{
					var commandListName = ReadDredName(node->PCommandListDebugNameW, node->PCommandListDebugNameA);
					var commandQueueName = ReadDredName(node->PCommandQueueDebugNameW, node->PCommandQueueDebugNameA);
					var reportedCompletedBreadcrumbs = node->PLastBreadcrumbValue is null
						? 0U
						: *node->PLastBreadcrumbValue;
					var completedBreadcrumbs = Math.Min(reportedCompletedBreadcrumbs, node->BreadcrumbCount);

					var enclosingContext = string.Empty;
					if (completedBreadcrumbs < node->BreadcrumbCount)
					{
						var enclosingIndex = -1L;
						for (var i = 0U; i < node->BreadcrumbContextsCount; i++)
						{
							var candidate = node->PBreadcrumbContexts[i];
							if (candidate.BreadcrumbIndex > completedBreadcrumbs ||
							    candidate.BreadcrumbIndex <= enclosingIndex ||
							    candidate.PContextString is null)
							{
								continue;
							}

							enclosingIndex = candidate.BreadcrumbIndex;
							enclosingContext = $" enclosing='{new string((char*) candidate.PContextString)}'";
						}
					}

					Console.WriteLine(
						$"[DRED breadcrumb] list='{commandListName}' queue='{commandQueueName}' " +
						$"completed={reportedCompletedBreadcrumbs}/{node->BreadcrumbCount}{enclosingContext}");

					if (node->PCommandHistory is null || node->BreadcrumbCount == 0)
					{
						continue;
					}

					var first = completedBreadcrumbs > 4U ? completedBreadcrumbs - 4U : 0U;
					var last = Math.Min(node->BreadcrumbCount, completedBreadcrumbs + 5U);
					for (var operationIndex = first; operationIndex < last; operationIndex++)
					{
						var marker = operationIndex == completedBreadcrumbs ? "next" : "near";

						// The marker string DRED recorded against this breadcrumb is what actually identifies the offending pass.
						var operationContext = string.Empty;
						for (var i = 0U; i < node->BreadcrumbContextsCount; i++)
						{
							var breadcrumbContext = node->PBreadcrumbContexts[i];
							if (breadcrumbContext.BreadcrumbIndex != operationIndex ||
							    breadcrumbContext.PContextString is null)
							{
								continue;
							}

							var text = new string((char*) breadcrumbContext.PContextString);
							operationContext = text.Length == 0 ? string.Empty : $" ctx='{text}'";
							break;
						}

						Console.WriteLine(
							$"  [{marker} {operationIndex}] {node->PCommandHistory[operationIndex]}{operationContext}");
					}
				}
			}

			DredPageFaultOutput1 pageFault = default;
			if (dred.GetPageFaultAllocationOutput1(&pageFault) >= 0 && pageFault.PageFaultVA != 0)
			{
				Console.WriteLine($"[DRED page fault] GPU VA=0x{pageFault.PageFaultVA:X16}");
				DumpDredAllocations("existing", pageFault.PHeadExistingAllocationNode);
				DumpDredAllocations("recently freed", pageFault.PHeadRecentFreedAllocationNode);
			}
		}
		catch (Exception exception)
		{
			Console.WriteLine($"DRED collection failed: {exception.Message}");
		}
		finally
		{
			if (dred.Handle is not null)
			{
				dred.Dispose();
			}
		}
	}

	private static string ReadDredName(char* unicodeName, byte* ansiName)
	{
		if (unicodeName is not null)
		{
			return Marshal.PtrToStringUni((nint)unicodeName) ?? string.Empty;
		}

		return ansiName is not null
			? Marshal.PtrToStringAnsi((nint)ansiName) ?? string.Empty
			: string.Empty;
	}

	private static void DumpDredAllocations(string category, DredAllocationNode1* node)
	{
		for (var index = 0; node is not null && index < 64; index++, node = node->PNext)
		{
			var name = ReadDredName(node->ObjectNameW, node->ObjectNameA);
			Console.WriteLine($"  [DRED {category}] type={node->AllocationType} name='{name}'");
		}
	}

	private void ConfigureDxgiDebugQueueIfRequested()
	{
		if (GraphicsConfig.EnableD3DDebugLayer == false)
		{
			return;
		}

		ComPtr<IDXGIInfoQueue> infoQueue = default;
		try
		{
			var hr = _dxgi.GetDebugInterface1(0, out infoQueue);
			if (hr < 0 || infoQueue.Handle is null)
			{
				return;
			}

			infoQueue.SetMuteDebugOutput(DxgiDebugAll, new Silk.NET.Core.Bool32(0));

			// Breaking with no debugger attached is a fail-fast, so an advisory message the editor could
			// have logged and survived instead takes the process down. Messages are dumped either way.
			var breakOnErrors = new Silk.NET.Core.Bool32(GraphicsConfig.BreakOnD3DDebugError ? 1u : 0u);
			infoQueue.SetBreakOnSeverity(DxgiDebugAll, InfoQueueMessageSeverity.Corruption, breakOnErrors);
			infoQueue.SetBreakOnSeverity(DxgiDebugAll, InfoQueueMessageSeverity.Error, breakOnErrors);
		}
		catch
		{
			// Best-effort diagnostics only.
		}
		finally
		{
			if (infoQueue.Handle is not null)
			{
				infoQueue.Dispose();
			}
		}
	}

	public RenderGraphResourceHandle ImportBackbuffer(RenderGraphResourceRegistry registry,
		int width, int height)
	{
		var descriptor = new TextureDescriptor(
			Math.Max(width, 1),
			Math.Max(height, 1),
			TextureFormat.Bgra8Unorm,
			TextureUsage.RenderTarget,
			Vector4.Zero);

		var imported = _gfxDevice.ImportExternalTexture(
			descriptor,
			_renderTargets[_backbufferIndex].Handle,
			_rtvCpuHandles[_backbufferIndex],
			null);

		return registry.ImportTexture(imported, takeOwnership: false, initialState: ResourceState.Present);
	}

	private void SignalAndWait()
	{
		_fenceValue++;
		SilkMarshal.ThrowHResult(_commandQueue.Signal(_fence, _fenceValue));
		if (_fence.GetCompletedValue() < _fenceValue)
		{
			SilkMarshal.ThrowHResult(_fence.SetEventOnCompletion(_fenceValue, (void*) _fenceEvent));
			WaitForSingleObject(_fenceEvent, 0xFFFFFFFF);
		}
	}

	private void WaitForGpu()
	{
		_fenceValue++;
		SilkMarshal.ThrowHResult(_commandQueue.Signal(_fence, _fenceValue));
		SilkMarshal.ThrowHResult(_fence.SetEventOnCompletion(_fenceValue, (void*) _fenceEvent));
		WaitForSingleObject(_fenceEvent, 0xFFFFFFFF);
	}

	private void Dispose()
	{
		_isDisposing = true;

		if (_commandQueue.Handle is not null && _fence.Handle is not null)
		{
			SignalAndWait();
		}

		for (var i = 0; i < FrameCount; i++)
		{
			_renderTargets[i].Dispose();
			_commandAllocators[i].Dispose();
		}

		// Command lists are now created per-pass
		_rtvHeap.Dispose();

		// Cleared as well as released: ComPtr.Dispose leaves the handle dangling, so anything that reaches a
		// released object later would deref freed memory instead of hitting the null checks guarding these.
		_swapchain.Dispose();
		_swapchain = default;
		_factory.Dispose();
		_factory = default;
		_commandQueue.Dispose();
		_commandQueue = default;

		_meshResources.Clear();
		_packedVertexRanges.Clear();
		_packedIndexRanges.Clear();
		(_packedVertexBuffer as IDisposable)?.Dispose();
		(_packedIndexBuffer as IDisposable)?.Dispose();
		_packedVertexBuffer = null;
		_packedIndexBuffer = null;

		// TODO: material disposal should be handled by render graph

		if (_fence.Handle is not null)
		{
			_fence.Dispose();
			_fence = default;
		}

		if (_gfxDevice is IDisposable disposableDevice)
		{
			disposableDevice.Dispose();
		}

		_device.Dispose();
		_adapter.Dispose();
		_d3d12.Dispose();
		_dxgi.Dispose();

		if (_fenceEvent != nint.Zero)
		{
			CloseHandle(_fenceEvent);
			_fenceEvent = nint.Zero;
		}

		if (_inputContext is not null)
		{
			foreach (var keyboard in _keyboards)
			{
				keyboard.KeyDown -= HandleKeyDown;
				keyboard.KeyUp -= HandleKeyUp;
				keyboard.KeyChar -= HandleKeyChar;
			}

			foreach (var mouse in _mice)
			{
				mouse.MouseMove -= HandleMouseMove;
				mouse.Scroll -= HandleMouseScroll;
				mouse.MouseDown -= HandleMouseDown;
				mouse.MouseUp -= HandleMouseUp;
			}

			_keyboards.Clear();
			_mice.Clear();

			//_inputContext.Dispose();
			_inputContext = null!;
		}

		if (_window is not null)
		{
			// Unhooked before DetachWindow, not after: restoring the default chrome calls SetWindowPos, which
			// synchronously drives GLFW's resize callback back into this instance while these are still live.
			_window.Load -= OnWindowLoad;
			_window.FocusChanged -= OnWindowFocusChanged;
			_window.Update -= OnWindowUpdate;
			_window.FramebufferResize -= OnWindowFramebufferResize;
			_window.Closing -= OnWindowClosing;
			_windowChromeController.DetachWindow();
			try
			{
				_window.Dispose();
			}
			catch (InvalidOperationException ex) when (ex.Message.Contains("inside of the render loop", StringComparison.Ordinal))
			{
				// Silk.NET can still report render-loop context while unwinding from callback exceptions.
			}
			_window = null!;
		}

		_isInitialized = false;
	}

	[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern nint CreateEventEx(nint lpEventAttributes, string? lpName, uint dwFlags, uint dwDesiredAccess);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CloseHandle(nint hObject);
}
