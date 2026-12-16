using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace WolfEngine;

public struct MeshRenderer: IEntityComponent, IJsonOnDeserialized
{
	public AssetRef<Mesh> MeshAsset;
	public AssetRef<Material> MaterialAsset;
	// Null until the asset references are resolved; see IsValid / TryValidate.
	[JsonIgnore]
	public Material? Material;
	[JsonIgnore]
	public Mesh? Mesh;

	public void AssignMeshAsset(AssetRef<Mesh> meshAsset)
	{
		MeshAsset = meshAsset;
		Mesh = meshAsset.IsValid ? meshAsset.Asset : null;
	}

	/// <summary>
	/// Draws with the material asset <paramref name="materialAsset"/> refers to, resolving it now. An invalid reference
	/// keeps the material already resolved. The material is uploaded by itself; see
	/// <see cref="global::WolfEngine.Material"/>.
	/// </summary>
	/// <remarks>
	/// The renderer re-reads a mesh renderer on frames its transform changed, so call
	/// <see cref="World.MarkWorldTransformChanged"/> after swapping the material of one that stands still.
	/// </remarks>
	public void AssignMaterialAsset(AssetRef<Material> materialAsset)
	{
		MaterialAsset = materialAsset;
		if (materialAsset.IsValid == false)
		{
			return;
		}

		Material = materialAsset.Asset;
	}

	/// <summary>
	/// Draws with <paramref name="material"/>, such as one created in code, and clears <see cref="MaterialAsset"/>. The
	/// material is uploaded by itself the first time it is drawn; see <see cref="global::WolfEngine.Material"/>.
	/// </summary>
	/// <remarks>
	/// The renderer re-reads a mesh renderer on frames its transform changed, so call
	/// <see cref="World.MarkWorldTransformChanged"/> after swapping the material of one that stands still.
	/// </remarks>
	public void AssignRuntimeMaterial(Material material)
	{
		MaterialAsset = default;
		Material = material;
	}

	[MemberNotNullWhen(true, nameof(Mesh), nameof(Material))]
	public bool TryValidate()
	{
		if (Mesh == null && MeshAsset.IsValid)
		{
			Mesh = MeshAsset.Asset;
		}

		if (Material == null && MaterialAsset.IsValid)
		{
			Material = MaterialAsset.Asset;
		}

		if (Mesh == null)
		{
			return false; // TODO: Try link mesh asset
		}

		return IsValid;
	}

	/// <summary>Resolves <see cref="MeshAsset"/> and <see cref="MaterialAsset"/> again, after the assets were reloaded.</summary>
	internal void RefreshResolvedAssets()
	{
		Mesh = MeshAsset.IsValid ? MeshAsset.Asset : null;
		Material = MaterialAsset.IsValid ? MaterialAsset.Asset : null;
	}

	[MemberNotNullWhen(true, nameof(Material), nameof(Mesh))]
	public bool IsValid => Material != null && Mesh != null;

	public void OnDeserialized()
	{
		Mesh = MeshAsset.IsValid ? MeshAsset.Asset : null;
		Material = MaterialAsset.IsValid ? MaterialAsset.Asset : null;
	}
}
