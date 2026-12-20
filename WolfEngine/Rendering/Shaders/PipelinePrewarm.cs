using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Shaders;

/// <summary>
/// Creates compute pipelines on worker threads while the renderer starts and a project loads, before passes first
/// use them.
/// </summary>
/// <remarks>
/// A pipeline takes the driver tens of milliseconds to create. Created on first use, a large scene's first frames
/// spent most of a second creating them: nine for DDGI probe classification alone took half a second. Creating
/// them ahead of time costs some memory for kernels a scene never uses.
/// </remarks>
internal static class PipelinePrewarm
{
	public static void Start(IGfxDevice device, IReadOnlyList<ComputeKernel> kernels)
	{
		ArgumentNullException.ThrowIfNull(device);
		ArgumentNullException.ThrowIfNull(kernels);

		// Only the Direct3D 12 device creates pipelines safely from several threads.
		if (device.BackendKind != GraphicsBackendKind.D3D12 || kernels.Count == 0)
		{
			return;
		}

		var workers = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
		var thread = new Thread(() => Run(device, kernels, workers))
		{
			IsBackground = true,
			Name = "Pipeline prewarm",
			Priority = ThreadPriority.BelowNormal
		};
		thread.Start();
	}

	private static void Run(IGfxDevice device, IReadOnlyList<ComputeKernel> kernels, int workers)
	{
		// A kernel whose shader is not compiled yet is tried again for a while: opening a project brings its shader
		// cache, which holds the shaders its scenes use.
		var pending = kernels.ToList();
		var deadline = DateTime.UtcNow + RetryPeriod;
		while (true)
		{
			var skipped = new System.Collections.Concurrent.ConcurrentBag<ComputeKernel>();
			Parallel.ForEach(
				pending,
				new ParallelOptions { MaxDegreeOfParallelism = workers },
				kernel =>
				{
					try
					{
						if (kernel.PrewarmPipeline(device) == false)
						{
							skipped.Add(kernel);
						}
					}
					catch (Exception)
					{
						// The kernel's first use creates the pipeline again and reports the failure where it matters.
					}
				});

			if (skipped.IsEmpty || DateTime.UtcNow >= deadline)
			{
				return;
			}

			pending = skipped.ToList();
			Thread.Sleep(RetryInterval);
		}
	}

	private static readonly TimeSpan RetryPeriod = TimeSpan.FromMinutes(1);
	private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
}
