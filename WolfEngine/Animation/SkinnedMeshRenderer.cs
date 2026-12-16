using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine.Animation;

/// <summary>
/// Draws a mesh deformed by an <see cref="Animator"/>'s pose.
/// </summary>
/// <remarks>
/// Each renderer owns a private copy of the mesh's GPU vertex range, which the skinning compute
/// pass writes every frame. That costs memory per instance, but it is what makes a skinned
/// character real geometry rather than a vertex-shader illusion — which in turn is what lets it
/// appear correctly in ray-traced reflections and in DDGI, and lets it reuse the existing culling
/// and indirect-draw path unchanged.
/// </remarks>
public struct SkinnedMeshRenderer : IEntityComponent, IJsonOnDeserialized
{
	public SkinnedMeshRenderer()
	{
	}

	public AssetRef<Mesh> MeshAsset;
	public AssetRef<Material> MaterialAsset;
	public AssetRef<Skeleton> SkeletonAsset;

	/// <summary>Entity carrying the driving <see cref="Animator"/>. Defaults to this entity when unset.</summary>
	public Entity AnimatorEntity;

	/// <summary>
	/// Imported mesh bind coordinates to the skeleton's model coordinates: the part of the mesh's placement in the rig
	/// that the skeleton's inverse bind matrices do not already apply. When unset, the mesh's placement relative to the
	/// animator on its first drawn frame stands in.
	/// </summary>
	public Matrix4x4? MeshBindToRig;

	[JsonIgnore] internal Matrix4x4[] LocalSkinningMatrices = [];
	[JsonIgnore] internal Matrix4x4[] PreviousLocalSkinningMatrices = [];
	[JsonIgnore] internal uint LocalPoseGeneration;
	[JsonIgnore] private uint _animatorPoseGeneration;
	[JsonIgnore] private Matrix4x4 _cachedBindToRig;
	[JsonIgnore] private Matrix4x4 _cachedMeshToAnimator;
	[JsonIgnore] private Matrix4x4 _cachedRigToMesh;
	[JsonIgnore] private Matrix4x4? _capturedBindToRig;
	[JsonIgnore] private bool _paletteInitialized;
	[JsonIgnore] private Matrix4x4[]? _sourcePalette;
	[JsonIgnore] private SkinBoneBounds? _boneBounds;
	[JsonIgnore] private Mesh? _boneBoundsMesh;
	[JsonIgnore] private BoundingSphere _poseBounds;
	[JsonIgnore] private bool _hasPoseBounds;
	[JsonIgnore] private uint _poseBoundsGeneration;

	/// <summary>
	/// Headroom on bounds fitted to a pose, so an animation refits them, and uploads them, only once its pose leaves
	/// them.
	/// </summary>
	internal const float PoseBoundsMargin = 1.25f;

	/// <summary>
	/// Converts the animator's rig-space skinning palette into this mesh's own coordinates.
	/// </summary>
	/// <param name="meshToAnimator">
	/// Where this mesh entity sits relative to the animator's entity now. The palette undoes it, so a skinned mesh lands
	/// where its skeleton puts it wherever the entity sits: at its bind, under a bone socket that follows the animation,
	/// or anywhere else.
	/// </param>
	internal void PrepareSkinningPalette(
		Matrix4x4[] current,
		Matrix4x4[] previous,
		uint generation,
		in Matrix4x4 meshToAnimator)
	{
		_capturedBindToRig ??= meshToAnimator;
		var bind = MeshBindToRig ?? _capturedBindToRig.Value;
		var spacesUnchanged = bind == _cachedBindToRig && meshToAnimator == _cachedMeshToAnimator;
		if (_paletteInitialized && ReferenceEquals(current, _sourcePalette) && generation == _animatorPoseGeneration && spacesUnchanged && LocalSkinningMatrices.Length == current.Length)
		{
			return;
		}

		if (_paletteInitialized == false || meshToAnimator != _cachedMeshToAnimator)
		{
			if (Matrix4x4.Invert(meshToAnimator, out _cachedRigToMesh) == false)
			{
				throw new InvalidOperationException("Skinned mesh transform relative to its animator must be invertible.");
			}
		}

		var rigToMesh = _cachedRigToMesh;
		if (LocalSkinningMatrices is null || LocalSkinningMatrices.Length != current.Length)
		{
			LocalSkinningMatrices = new Matrix4x4[current.Length];
			PreviousLocalSkinningMatrices = new Matrix4x4[current.Length];
		}

		// A consecutive generation's previous rig pose is the palette we converted last frame.
		// Rebuild it when rendering skipped a generation or either space changed.
		var reusePrevious = _paletteInitialized && ReferenceEquals(current, _sourcePalette) &&
			generation == unchecked(_animatorPoseGeneration + 1) && spacesUnchanged;
		for (var bone = 0; bone < current.Length; bone++)
		{
			// Row vectors: mesh -> rig -> deformed rig -> this entity's own space. The draw transform then
			// places mesh-local output in the scene. Sockets keep using rig-space poses.
			var lastCurrent = LocalSkinningMatrices[bone];
			LocalSkinningMatrices[bone] = bind * current[bone] * rigToMesh;
			PreviousLocalSkinningMatrices[bone] = reusePrevious ? lastCurrent : bind * previous[bone] * rigToMesh;
		}

		_sourcePalette = current;
		_animatorPoseGeneration = generation;
		_cachedBindToRig = bind;
		_cachedMeshToAnimator = meshToAnimator;
		_paletteInitialized = true;
		LocalPoseGeneration++;
	}

	/// <summary>
	/// Fits culling bounds, in this entity's own space, to the pose <see cref="PrepareSkinningPalette"/> last converted,
	/// from each bone's bind-space box (<see cref="SkinBoneBounds"/>). They are measured in the space the skin is drawn
	/// in, so they hold whatever the units of the mesh and its rig and whatever <see cref="MeshBindToRig"/> is, where the
	/// bind pose's own bounds would cull a character whose mesh is not in its rig's units. They keep
	/// <see cref="PoseBoundsMargin"/> of headroom, and are refitted only when the pose leaves them or would fit in half
	/// of them.
	/// </summary>
	/// <param name="mesh">The bind-pose mesh the palette deforms.</param>
	/// <returns>False when the pose cannot be bounded, as for a mesh without weighted vertices.</returns>
	internal bool UpdatePoseBounds(Mesh mesh)
	{
		ArgumentNullException.ThrowIfNull(mesh);

		if (_hasPoseBounds && _poseBoundsGeneration == LocalPoseGeneration && ReferenceEquals(_boneBoundsMesh, mesh))
		{
			return true;
		}

		if (ReferenceEquals(_boneBoundsMesh, mesh) == false)
		{
			_boneBounds = SkinBoneBounds.Get(mesh);
			_boneBoundsMesh = mesh;
			_hasPoseBounds = false;
		}

		if (_boneBounds!.TryGetPoseBounds(LocalSkinningMatrices, out var min, out var max) == false)
		{
			_hasPoseBounds = false;
			return false;
		}

		var center = (min + max) * 0.5f;
		var radius = MathF.Max(Vector3.Distance(min, max) * 0.5f, 1e-4f);
		_poseBoundsGeneration = LocalPoseGeneration;
		if (_hasPoseBounds)
		{
			var inside = Vector3.Distance(center, _poseBounds.Center) + radius <= _poseBounds.Radius;
			var shrunk = radius * PoseBoundsMargin * 2.0f < _poseBounds.Radius;
			if (inside && shrunk == false)
			{
				return true;
			}
		}

		_poseBounds = new BoundingSphere(center, radius * PoseBoundsMargin);
		_hasPoseBounds = true;

		return true;
	}

	/// <summary>The bounds <see cref="UpdatePoseBounds"/> last fitted, in this entity's own space.</summary>
	internal bool TryGetPoseBounds(out BoundingSphere bounds)
	{
		bounds = _poseBounds;

		return _hasPoseBounds;
	}

	private void ResetSkinningPalette()
	{
		LocalSkinningMatrices = [];
		PreviousLocalSkinningMatrices = [];
		_capturedBindToRig = null;
		_sourcePalette = null;
		_paletteInitialized = false;
		LocalPoseGeneration = 0;
		_boneBounds = null;
		_boneBoundsMesh = null;
		_hasPoseBounds = false;
		_poseBoundsGeneration = 0;
	}

	/// <summary>
	/// Multiplier on the bind-pose bounds used for culling until a pose has been fitted (see
	/// <see cref="UpdatePoseBounds"/>), and on the last fitted pose's bounds when deciding whether an offscreen
	/// character needs animating.
	/// </summary>
	public float BoundsExpansion;

	[JsonIgnore] public Material? Material;

	/// <summary>The shared bind-pose mesh, including its skin influences.</summary>
	[JsonIgnore] public Mesh? Mesh;

	/// <summary>This instance's deformed geometry. Created lazily by the renderer.</summary>
	[JsonIgnore] internal Mesh? SkinnedInstance;

	[JsonIgnore] public Skeleton? Skeleton;

	public static SkinnedMeshRenderer Create(
		AssetRef<Mesh> mesh,
		AssetRef<Material> material,
		AssetRef<Skeleton> skeleton,
		Entity animatorEntity) =>
		new()
		{
			MeshAsset = mesh,
			MaterialAsset = material,
			SkeletonAsset = skeleton,
			AnimatorEntity = animatorEntity,
			BoundsExpansion = DefaultBoundsExpansion,
			Mesh = mesh.IsValid ? mesh.Asset : null,
			Material = material.IsValid ? material.Asset : null,
			Skeleton = skeleton.IsValid ? skeleton.Asset : null
		};

	public const float DefaultBoundsExpansion = 1.5f;

	/// <summary>
	/// Changes the material. Setting <see cref="MaterialAsset"/> alone keeps drawing the one already resolved. The
	/// material is uploaded by itself; see <see cref="global::WolfEngine.Material"/>.
	/// </summary>
	public void AssignMaterialAsset(AssetRef<Material> material)
	{
		MaterialAsset = material;

		// TryValidate resolves it before the next draw.
		Material = null;
	}

	[MemberNotNullWhen(true, nameof(Mesh), nameof(Material))]
	public bool TryValidate()
	{
		Mesh ??= MeshAsset.IsValid ? MeshAsset.Asset : null;
		Material ??= MaterialAsset.IsValid ? MaterialAsset.Asset : null;
		Skeleton ??= SkeletonAsset.IsValid ? SkeletonAsset.Asset : null;

		if (BoundsExpansion <= 0.0f)
		{
			BoundsExpansion = DefaultBoundsExpansion;
		}

		return Mesh is not null && Material is not null && Mesh.IsSkinned;
	}

	/// <summary>Resolves the asset references again, after the assets were reloaded, and starts the skinning over.</summary>
	internal void RefreshResolvedAssets()
	{
		Mesh = MeshAsset.IsValid ? MeshAsset.Asset : null;
		Material = MaterialAsset.IsValid ? MaterialAsset.Asset : null;
		Skeleton = SkeletonAsset.IsValid ? SkeletonAsset.Asset : null;
		SkinnedInstance = null;
		ResetSkinningPalette();
	}

	public void OnDeserialized()
	{
		Mesh = MeshAsset.IsValid ? MeshAsset.Asset : null;
		Material = MaterialAsset.IsValid ? MaterialAsset.Asset : null;
		Skeleton = SkeletonAsset.IsValid ? SkeletonAsset.Asset : null;
		SkinnedInstance = null;
		ResetSkinningPalette();
		if (BoundsExpansion <= 0.0f)
		{
			BoundsExpansion = DefaultBoundsExpansion;
		}
	}
}
