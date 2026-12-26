namespace WolfEngine.Rendering.Shaders;

/// <summary>
/// A lighting kernel compiled with and without clear coats. The coat's code costs time on every pixel, coated or not, so
/// a pass runs the kernel without it while no material has a coat. See docs/clear-coat.md.
/// </summary>
internal sealed class ClearCoatKernel
{
	/// <summary>Compiles clear coats out of a shader; see HasClearCoat in common_lighting.slang.</summary>
	public const string WithoutClearCoatDefine = "WOLF_NO_CLEAR_COAT";

	private readonly ComputeKernel _withClearCoat;
	private readonly ComputeKernel _withoutClearCoat;

	public ClearCoatKernel(ShaderSource source, ShaderProgramId program, string entryPoint)
	{
		_withClearCoat = new ComputeKernel(source, program, entryPoint);
		_withoutClearCoat = new ComputeKernel(source, program, entryPoint, WithoutClearCoatDefine);
	}

	/// <summary>The kernel for this frame's materials.</summary>
	public ComputeKernel Select(GpuMaterialFeatures materialFeatures)
	{
		ArgumentNullException.ThrowIfNull(materialFeatures);

		return materialFeatures.UsesClearCoat
			? _withClearCoat
			: _withoutClearCoat;
	}

	/// <summary>Whether a program is compiled both ways.</summary>
	public static bool IsUsedBy(ShaderProgramId program) =>
		program == EngineShaderPrograms.DeferredLighting ||
		program == EngineShaderPrograms.ReflectionsRayTraced;
}
