using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// Marches the depth buffer toward the light that casts the shadow maps, and writes how visible it is from each pixel.
/// Deferred lighting combines the result with the shadow maps. See docs/screen-space-shadows.md.
/// </summary>
internal sealed class ScreenSpaceShadowPass
{
	private readonly ComputeKernel _kernel;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly ShadowMapPass _shadowMapPass;
	private readonly Action<RenderGraphContext> _execute;
	private uint _jitterIndex;

	public ScreenSpaceShadowPass(
		ShaderSource shaderSource,
		BindlessResourceRegistry bindlessRegistry,
		ShadowMapPass shadowMapPass)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_kernel = new ComputeKernel(shaderSource, EngineShaderPrograms.ScreenSpaceShadows, "ScreenSpaceShadowsCS");
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_shadowMapPass = shadowMapPass ?? throw new ArgumentNullException(nameof(shadowMapPass));
		_execute = Execute;
	}

	/// <summary>
	/// Whether a frame with this config has screen-space shadows. They follow the light the shadow maps choose, so
	/// they need shadow maps to be on.
	/// </summary>
	internal static bool IsEnabled(RenderConfig config)
	{
		var settings = config.ScreenSpaceShadows;

		return settings.Enabled &&
		       config.ShadowMaps.Enabled &&
		       settings.StepCount > 0 &&
		       settings.Length > 0.0f &&
		       (settings.NearStrength > 0.0f || settings.FarStrength > 0.0f);
	}

	/// <summary>
	/// The distance from the camera at which the shadow maps start to fade out and the strength starts to move from
	/// near to far. Both are done at <paramref name="shadowMapMaxDistance"/>.
	/// </summary>
	internal static float GetShadowMapFadeStart(in ScreenSpaceShadowConfig config, float shadowMapMaxDistance)
	{
		return Math.Max(shadowMapMaxDistance - Math.Max(config.FadeDistance, 0.0f), 0.0f);
	}

	/// <summary>Adds the Screen Space Shadows node, which writes the sun's visibility at full resolution.</summary>
	internal void AddNodes(RenderGraph graph, in RenderViewResources resources)
	{
		graph.AddPass("Screen Space Shadows", PassKind.Compute)
			.ReadTexture(resources.GBufferDepth, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferNormal, ResourceState.ShaderResource)
			.WriteTexture(resources.ScreenSpaceShadows, ResourceState.UnorderedAccess)
			.SetExecute(_execute);
	}

	private void Execute(RenderGraphContext context)
	{
		var resources = context.ViewState.FrameResources;
		var sceneData = context.SceneData;
		var settings = resources.Config.ScreenSpaceShadows;
		var shadowData = _shadowMapPass.GetFrameData(resources.Config.ShadowMaps);
		var hasLight = ShadowMapPass.TryGetShadowedDirectionalLight(
			sceneData,
			out var lightDirection,
			out _,
			out var lightShadowStrength,
			out _);

		if (Matrix4x4.Invert(sceneData.InverseProjection, out var projection) == false)
		{
			throw new InvalidOperationException("Screen-space shadow projection could not be reconstructed.");
		}

		var pipeline = _kernel.GetPipeline(context.Device);
		_bindlessRegistry.EnsureInitialized(context.Device);

		var commandList = context.CommandList;
		commandList.BindPipeline(pipeline);

		var bindlessWriter = _kernel.Writer("BindlessHandles");
		bindlessWriter.Clear();
		bindlessWriter.SetUInt(
			"depthHandle",
			_bindlessRegistry.RegisterDepthTexture(context.GetTexture(resources.GBufferDepth)).Value);
		bindlessWriter.SetUInt(
			"normalHandle",
			_bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferNormal)).Value);
		bindlessWriter.SetUInt(
			"outputHandle",
			_bindlessRegistry.RegisterRwTexture(context.GetTexture(resources.ScreenSpaceShadows)).Value);
		commandList.SetComputeConstants(bindlessWriter.RegisterIndex, bindlessWriter.AsBytes());

		// Without a shadow-casting light both strengths are zero, and the shader writes a fully lit target.
		var strengthScale = hasLight ? lightShadowStrength : 0.0f;
		var size = resources.SceneFramebufferSize;
		var width = (uint)Math.Max(size.X, 1);
		var height = (uint)Math.Max(size.Y, 1);

		// Only temporal anti-aliasing can average a pattern that changes every frame; without it the pattern stays put.
		var jitterIndex = resources.Config.AntiAliasing.Enabled ? _jitterIndex++ : 0u;

		var settingsWriter = _kernel.Writer("ScreenSpaceShadowSettings");
		settingsWriter.Clear();
		settingsWriter.SetMatrix4x4("projection", projection);
		settingsWriter.SetMatrix4x4("inverseProjection", sceneData.InverseProjection);
		settingsWriter.SetMatrix4x4("viewMatrix", sceneData.ViewMatrix);
		settingsWriter.SetVector4("directionToLight", new Vector4(-lightDirection, 0.0f));
		settingsWriter.SetUInt("frameSizeX", width);
		settingsWriter.SetUInt("frameSizeY", height);
		settingsWriter.SetUInt("stepCount", (uint)Math.Clamp(settings.StepCount, 1, ScreenSpaceShadowConfig.MaxStepCount));
		settingsWriter.SetUInt("jitterIndex", jitterIndex);
		settingsWriter.SetFloat("nearStrength", Math.Clamp(settings.NearStrength, 0.0f, 1.0f) * strengthScale);
		settingsWriter.SetFloat("farStrength", Math.Clamp(settings.FarStrength, 0.0f, 1.0f) * strengthScale);
		settingsWriter.SetFloat("shadowMapFadeStart", GetShadowMapFadeStart(in settings, shadowData.MaxDistance));
		settingsWriter.SetFloat("shadowMapMaxDistance", shadowData.MaxDistance);
		settingsWriter.SetFloat("rayLength", settings.Length);
		settingsWriter.SetFloat("thickness", Math.Max(settings.Thickness, 0.0f));
		settingsWriter.SetFloat("nearPlane", sceneData.NearPlane);
		commandList.SetComputeConstants(settingsWriter.RegisterIndex, settingsWriter.AsBytes());

		var (dispatchX, dispatchY, dispatchZ) = _kernel.ThreadGroupSize.GetDispatchGroupCount(width, height);
		commandList.Dispatch(dispatchX, dispatchY, dispatchZ);
	}
}
