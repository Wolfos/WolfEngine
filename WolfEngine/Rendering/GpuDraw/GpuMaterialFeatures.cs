namespace WolfEngine.Rendering;

/// <summary>
/// Which optional shading features the materials in the GPU material table use, so that a pass can run a shader compiled
/// without a feature that nothing uses. See docs/clear-coat.md.
/// </summary>
/// <remarks>
/// It follows the table rather than the scene: a material counts from the update that uploads it until its slot is
/// released. The draw update records first in a frame, so every pass after it agrees with what the GPU reads.
/// </remarks>
internal sealed class GpuMaterialFeatures
{
	private readonly HashSet<uint> _clearCoatMaterials = new();

	/// <summary>Whether any material in the table has a clear coat, in any view.</summary>
	public bool UsesClearCoat => _clearCoatMaterials.Count > 0;

	/// <summary>Records the <see cref="GpuMaterialFlags"/> uploaded for a material.</summary>
	public void SetMaterial(in GpuDrawHandle material, uint materialFlags)
	{
		if ((materialFlags & GpuMaterialFlags.ClearCoat) != 0u)
		{
			_clearCoatMaterials.Add(material.Value);
			return;
		}

		_clearCoatMaterials.Remove(material.Value);
	}

	/// <summary>Drops the materials whose slot has been released since the last call.</summary>
	public void ForgetReleased(GpuDrawDatabase database)
	{
		ArgumentNullException.ThrowIfNull(database);

		foreach (var material in _clearCoatMaterials)
		{
			if (database.IsCurrentMaterialHandle(new GpuDrawHandle(material)) == false)
			{
				_clearCoatMaterials.Remove(material);
			}
		}
	}
}
