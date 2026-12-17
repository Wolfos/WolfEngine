using System.Numerics;
using ImGuiNET;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

/// <summary>
/// The spline tool for a <see cref="WaterBody"/>: a river's banks, as wide as its width channel, and a lake's outline
/// kept flat at the surface, since a lake reads only X and Z.
/// </summary>
internal sealed class WaterSplineEditorExtension : ISplineEditorExtension
{
	private static readonly ColorRGBA BankColor = new(0.35f, 0.8f, 1.0f, 0.45f);

	private Vector3[] _leftBank = [];
	private Vector3[] _rightBank = [];
	private int _banksSignature;

	public bool AppliesTo(World world, Entity entity)
	{
		return world.HasComponent<WaterBody>(entity);
	}

	public Vector3 ConstrainPoint(World world, Entity entity, Vector3 localPosition)
	{
		return world.GetComponent<WaterBody>(entity).Kind == WaterBodyKind.Lake
			? localPosition with { Y = 0.0f }
			: localPosition;
	}

	/// <summary>A river's two banks, as wide as its width channel along the sampled centreline.</summary>
	public void Draw(World world, Entity entity, in Spline spline, in SplineToolView view)
	{
		if (world.GetComponent<WaterBody>(entity).Kind != WaterBodyKind.River || spline.PointCount < Spline.MinOpenPoints)
		{
			return;
		}

		var localToWorld = world.GetComponent<WorldTransform>(entity).LocalToWorld;
		var signature = HashCode.Combine(entity, spline.ComputeSignature(), localToWorld);
		if (signature != _banksSignature)
		{
			BuildBanks(spline, localToWorld);
			_banksSignature = signature;
		}

		var color = ImGui.ColorConvertFloat4ToU32(BankColor);
		view.DrawPolyline(_leftBank, color, 1.0f);
		view.DrawPolyline(_rightBank, color, 1.0f);
	}

	/// <summary>The banks in world space, kept until the river or its transform changes.</summary>
	private void BuildBanks(in Spline spline, in Matrix4x4 localToWorld)
	{
		var samples = WaterRiverPath.Sample(spline);
		_leftBank = new Vector3[samples.Length];
		_rightBank = new Vector3[samples.Length];
		for (var i = 0; i < samples.Length; i++)
		{
			var offset = samples[i].Right * (samples[i].Width * 0.5f);
			_leftBank[i] = Vector3.Transform(samples[i].Position - offset, localToWorld);
			_rightBank[i] = Vector3.Transform(samples[i].Position + offset, localToWorld);
		}
	}
}
