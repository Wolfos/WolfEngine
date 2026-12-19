using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Shaders;

internal interface IShaderProvider
{
	long Revision { get; }
	event Action<long>? RevisionChanged;
	CompiledShaderArtifact GetArtifact(ShaderRequest request);

	/// <summary>
	/// The artifact for <paramref name="request"/> when the provider has it without compiling, for work ahead of use
	/// such as creating pipelines early, which must not hold up the render thread's own requests behind a compile.
	/// It does not count as a use of the shader. A provider that cannot tell returns false.
	/// </summary>
	bool TryGetArtifactWithoutCompiling(ShaderRequest request, out CompiledShaderArtifact? artifact)
	{
		artifact = null;
		return false;
	}
	void SetProjectRoot(string? projectRootPath);
	ShaderReloadResult Reload(GraphicsBackendKind backendKind);
}

internal static class ShaderProviderExtensions
{
	public static CompiledComputeShaderWithReflection GetComputeShaderWithReflection(this IShaderProvider provider,
		ShaderProgramId programId, string entryPoint, GraphicsBackendKind backendKind, params string[] defines)
	{
		var artifact = provider.GetArtifact(ShaderRequest.Compute(programId, entryPoint, backendKind, defines));
		return new CompiledComputeShaderWithReflection(artifact.Bytecode.Compute!.Value, artifact.ReflectionLayout,
			artifact.ThreadGroupSize!.Value);
	}

	public static CompiledGraphicsShaderWithReflection GetGraphicsShaderWithReflection(this IShaderProvider provider,
		ShaderProgramId programId, string vertexEntryPoint, string pixelEntryPoint, GraphicsBackendKind backendKind,
		params string[] defines)
	{
		var artifact = provider.GetArtifact(ShaderRequest.Graphics(programId, vertexEntryPoint, pixelEntryPoint, backendKind, defines));
		return new CompiledGraphicsShaderWithReflection(artifact.Bytecode, artifact.ReflectionLayout);
	}
}
