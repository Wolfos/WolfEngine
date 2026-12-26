namespace WolfEngine.Rendering;

/// <summary>
/// Which optional shading features the materials in the GPU material table use, so that a pass can run a shader compiled
/// without a feature that nothing uses. See docs/clear-coat.md and docs/glints.md.
/// </summary>
/// <remarks>
/// It follows the table rather than the scene: a material counts from the update that uploads it until its slot is
/// released. The draw update records first in a frame, so every pass after it agrees with what the GPU reads.
/// </remarks>
internal sealed class GpuMaterialFeatures
{
	private readonly HashSet<uint> _clearCoatMaterials = new();
	private readonly HashSet<uint> _glintMaterials = new();
	private readonly HashSet<uint> _glintTerrains = new();

	/// <summary>Whether any material in the table has a clear coat, in any view.</summary>
	public bool UsesClearCoat => _clearCoatMaterials.Count > 0;

	/// <summary>Whether any mesh material in the table has glints, in any view.</summary>
	public bool UsesGlints => _glintMaterials.Count > 0;

	/// <summary>Whether any terrain in the table has a layer with glints, in any view.</summary>
	public bool UsesTerrainGlints => _glintTerrains.Count > 0;

	/// <summary>Records the <see cref="GpuMaterialFlags"/> uploaded for a material.</summary>
	public void SetMaterial(in GpuDrawHandle material, uint materialFlags)
	{
		Track(_clearCoatMaterials, material, (materialFlags & GpuMaterialFlags.ClearCoat) != 0u);
		Track(_glintMaterials, material, (materialFlags & GpuMaterialFlags.Glints) != 0u);
	}

	/// <summary>Records whether the layers uploaded for a terrain's material have glints.</summary>
	public void SetTerrain(in GpuDrawHandle material, bool hasGlints)
	{
		Track(_glintTerrains, material, hasGlints);
	}

	/// <summary>Drops the materials whose slot has been released since the last call.</summary>
	public void ForgetReleased(GpuDrawDatabase database)
	{
		ArgumentNullException.ThrowIfNull(database);

		ForgetReleased(_clearCoatMaterials, database);
		ForgetReleased(_glintMaterials, database);
		ForgetReleased(_glintTerrains, database);
	}

	private static void Track(HashSet<uint> materials, in GpuDrawHandle material, bool usesFeature)
	{
		if (usesFeature)
		{
			materials.Add(material.Value);
			return;
		}

		materials.Remove(material.Value);
	}

	private static void ForgetReleased(HashSet<uint> materials, GpuDrawDatabase database)
	{
		foreach (var material in materials)
		{
			if (database.IsCurrentMaterialHandle(new GpuDrawHandle(material)) == false)
			{
				materials.Remove(material);
			}
		}
	}
}
