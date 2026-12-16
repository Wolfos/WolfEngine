using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// This frame's DDGI probes, resolved for a pass that samples them at arbitrary world positions, such as a ray hit.
/// Written into a shader's <c>DdgiProbeSampling</c> constant (ddgi_sample.slang). <see cref="None"/> when the view
/// has no ray traced DDGI this frame; the shader then lights with the sky instead.
/// </summary>
internal readonly record struct DdgiProbeSamplingBinding(
	bool Enabled,
	Vector3 Origin,
	float ProbeSpacing,
	Int3 StorageOffset,
	DdgiGridShape GridShape,
	int VisibilityTileInteriorSize,
	float MaxRayDistance,
	float ViewBias,
	float HorizontalBlendDistance,
	float VerticalBlendDistance,
	DescriptorHandle ProbeSample,
	DescriptorHandle Visibility,
	DescriptorHandle RelocationDecision)
{
	public static DdgiProbeSamplingBinding None => new(
		false,
		Vector3.Zero,
		1.0f,
		default,
		default,
		1,
		0.0f,
		0.0f,
		1.0f,
		1.0f,
		DescriptorHandle.Invalid,
		DescriptorHandle.Invalid,
		DescriptorHandle.Invalid);

	/// <summary>
	/// Whether this frame updates probes a pass can sample. A pass that does declares the reads with
	/// <see cref="ViewResourceReads.ReadDdgiProbes"/>.
	/// </summary>
	internal static bool IsAvailable(in RenderViewResources resources)
	{
		return DdgiUtilities.IsRayTracedDdgiEnabled(resources.Config) &&
		       resources.DdgiProbeSample.IsValid &&
		       resources.DdgiVisibilityHistoryWrite.IsValid &&
		       resources.DdgiProbeRelocationDecision.IsValid;
	}

	internal static DdgiProbeSamplingBinding Resolve(
		RenderGraphContext context,
		in RenderViewResources resources,
		BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(bindlessRegistry);

		if (IsAvailable(resources) == false)
		{
			return None;
		}

		var config = resources.Config.DiffuseGlobalIllumination;
		return new DdgiProbeSamplingBinding(
			true,
			resources.DdgiRuntimeOrigin,
			Math.Max(config.ProbeSpacing, 0.001f),
			resources.DdgiStorageOffset,
			DdgiUtilities.GetGridShape(config),
			DdgiUtilities.GetVisibilityTileInteriorSize(config),
			DdgiUtilities.GetMaxRayDistance(config),
			Math.Max(config.ViewBias, 0.0f),
			Math.Max(config.HorizontalBlendDistance, 0.001f),
			Math.Max(config.VerticalBlendDistance, 0.001f),
			bindlessRegistry.GetTextureHandle(context.GetTexture(resources.DdgiProbeSample)),
			bindlessRegistry.GetTextureHandle(context.GetTexture(resources.DdgiVisibilityHistoryWrite)),
			bindlessRegistry.GetTextureHandle(context.GetTexture(resources.DdgiProbeRelocationDecision)));
	}

	/// <summary>Writes the binding into the shader constant named <paramref name="constantName"/>.</summary>
	internal void Write(ShaderPropertyWriter writer, string constantName)
	{
		ArgumentNullException.ThrowIfNull(writer);

		writer.SetUInt(CachedNames.Member(constantName, "enabled"), Enabled ? 1u : 0u);
		if (Enabled == false)
		{
			return;
		}

		writer.SetFloat(CachedNames.Member(constantName, "originX"), Origin.X);
		writer.SetFloat(CachedNames.Member(constantName, "originY"), Origin.Y);
		writer.SetFloat(CachedNames.Member(constantName, "originZ"), Origin.Z);
		writer.SetFloat(CachedNames.Member(constantName, "probeSpacing"), ProbeSpacing);
		writer.SetInt(CachedNames.Member(constantName, "storageOffsetX"), StorageOffset.X);
		writer.SetInt(CachedNames.Member(constantName, "storageOffsetY"), StorageOffset.Y);
		writer.SetInt(CachedNames.Member(constantName, "storageOffsetZ"), StorageOffset.Z);
		writer.SetUInt(CachedNames.Member(constantName, "probeCountX"), (uint)GridShape.CountX);
		writer.SetUInt(CachedNames.Member(constantName, "probeCountY"), (uint)GridShape.CountY);
		writer.SetUInt(CachedNames.Member(constantName, "probeCountZ"), (uint)GridShape.CountZ);
		writer.SetUInt(CachedNames.Member(constantName, "totalProbeCount"), (uint)GridShape.ProbeCount);
		writer.SetUInt(CachedNames.Member(constantName, "atlasColumns"), (uint)GridShape.AtlasColumns);
		writer.SetUInt(CachedNames.Member(constantName, "atlasRows"), (uint)GridShape.AtlasRows);
		writer.SetUInt(CachedNames.Member(constantName, "visibilityTileInteriorSize"), (uint)VisibilityTileInteriorSize);
		writer.SetFloat(CachedNames.Member(constantName, "maxRayDistance"), MaxRayDistance);
		writer.SetFloat(CachedNames.Member(constantName, "viewBias"), ViewBias);
		writer.SetFloat(CachedNames.Member(constantName, "horizontalBlendDistance"), HorizontalBlendDistance);
		writer.SetFloat(CachedNames.Member(constantName, "verticalBlendDistance"), VerticalBlendDistance);
		writer.SetUInt(CachedNames.Member(constantName, "probeSampleHandle"), ProbeSample.Value);
		writer.SetUInt(CachedNames.Member(constantName, "visibilityHandle"), Visibility.Value);
		writer.SetUInt(CachedNames.Member(constantName, "relocationDecisionHandle"), RelocationDecision.Value);
	}
}
