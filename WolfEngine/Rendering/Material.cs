using System.Numerics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.AssetPipeline;

namespace WolfEngine;

/// <summary>
/// How a surface is shaded: its shader, textures and factors. Renderers draw with one through
/// <see cref="MeshRenderer.Material"/> or <see cref="Animation.SkinnedMeshRenderer.Material"/>.
/// </summary>
/// <remarks>
/// A material reaches the GPU by itself. One created in code is uploaded the first time a renderer draws with it, and
/// setting a property of one in use updates every draw using it from the next frame on; neither needs a call to the
/// renderer. All four textures must be set before a material can draw; <see cref="IMaterialFactory"/> fills in
/// neutral ones. See docs/material-upload.md.
/// </remarks>
[RuntimeAsset(AssetType.Material, typeof(MaterialAsset), typeof(IMaterialRuntimeAssetResolver))]
public sealed class Material
{
	/// <summary>How many textures a material samples: albedo, ORM, normal and emissive.</summary>
	internal const int TextureSlotCount = 4;

	private readonly object _stateSync = new();
	private ColorRGBA _color = ColorRGBA.White;
	private Vector4 _uvOffsetScale = new(0.0f, 0.0f, 1.0f, 1.0f);
	private float _metallicFactor = 1.0f;
	private float _roughnessFactor = 1.0f;
	private float _normalScale = 1.0f;
	private Vector3 _emissiveFactor = Vector3.Zero;
	private float _emissiveIntensity = 1.0f;
	private Texture _albedoTexture = null!;
	private Texture _ormTexture = null!;
	private Texture _normalTexture = null!;
	private Texture _emissiveTexture = null!;
	private AlphaMode _alphaMode;
	private float _alphaCutoff;
	private bool _doubleSided;
	private FoliageShading? _foliage;
	private WaterShading? _water;
	private ImpostorShading? _impostor;
	private ClearCoatShading? _clearCoat;
	private GlintShading? _glints;
	private bool _tracedReflections;
	private MaterialWind _wind = new();
	private IMaterialResources? _resources;
	private int _contentRevision = 1;
	private int _resourceRevision;
	private int _lastBuiltContentRevision;
	private int _lastBuiltTextureRevisionHash;
	private bool _hasGpuResources;
	private bool _resourceRequestPending;
	private MaterialUploadQueue? _uploadQueue;

	public Material(string shaderPath)
	{
		if (string.IsNullOrWhiteSpace(shaderPath))
		{
			throw new ArgumentException("Shader path cannot be empty.", nameof(shaderPath));
		}

		ShaderPath = shaderPath;
	}

	public string ShaderPath { get; }

	public ColorRGBA Color
	{
		get => _color;
		set => SetField(ref _color, value);
	}

	public Vector4 UvOffsetScale
	{
		get => _uvOffsetScale;
		set => SetField(ref _uvOffsetScale, value);
	}

	public float MetallicFactor
	{
		get => _metallicFactor;
		set => SetField(ref _metallicFactor, value);
	}

	public float RoughnessFactor
	{
		get => _roughnessFactor;
		set => SetField(ref _roughnessFactor, value);
	}

	public float NormalScale
	{
		get => _normalScale;
		set => SetField(ref _normalScale, value);
	}

	public System.Numerics.Vector3 EmissiveFactor
	{
		get => _emissiveFactor;
		set => SetField(ref _emissiveFactor, value);
	}

	public float EmissiveIntensity
	{
		get => _emissiveIntensity;
		set => SetField(ref _emissiveIntensity, value);
	}

	public Texture AlbedoTexture
	{
		get => _albedoTexture;
		set => SetTextureField(ref _albedoTexture, value);
	}

	public Texture OrmTexture
	{
		get => _ormTexture;
		set => SetTextureField(ref _ormTexture, value);
	}

	public Texture NormalTexture
	{
		get => _normalTexture;
		set => SetTextureField(ref _normalTexture, value);
	}

	public Texture EmissiveTexture
	{
		get => _emissiveTexture;
		set => SetTextureField(ref _emissiveTexture, value);
	}

	public AlphaMode AlphaMode
	{
		get => _alphaMode;
		set => SetField(ref _alphaMode, value);
	}

	public float AlphaCutoff
	{
		get => _alphaCutoff;
		set => SetField(ref _alphaCutoff, value);
	}

	/// <summary>
	/// Renders both faces of the surface, for geometry authored as single-sided cards such as foliage
	/// or cloth. Draws using it are routed to a separate execution lane whose pipelines disable face
	/// culling, so toggling this moves the draw between lanes rather than changing shading.
	/// </summary>
	public bool DoubleSided
	{
		get => _doubleSided;
		set => SetField(ref _doubleSided, value);
	}

	/// <summary>
	/// The foliage shading model, or null for the standard surface model. Foliage writes its translucency to the
	/// G-buffer so the deferred lighting pass adds light transmitted through the leaf; see docs/foliage.md.
	/// </summary>
	public FoliageShading? Foliage
	{
		get => _foliage;
		set => SetField(ref _foliage, value);
	}

	/// <summary>
	/// The water shading model, or null for any other. A water material draws in the transparent pass's water lane,
	/// which refracts the scene behind it; see docs/water.md.
	/// </summary>
	public WaterShading? Water
	{
		get => _water;
		set => SetField(ref _water, value);
	}

	/// <summary>
	/// The impostor shading model, or null for any other. An impostor material draws in the impostor lane, which builds a
	/// camera-facing card from its frames; see docs/impostors.md.
	/// </summary>
	public ImpostorShading? Impostor
	{
		get => _impostor;
		set => SetField(ref _impostor, value);
	}

	/// <summary>
	/// A clear layer over the standard surface model, or null for none. Ignored on a material that uses the foliage,
	/// water or impostor shading model.
	/// </summary>
	public ClearCoatShading? ClearCoat
	{
		get => _clearCoat;
		set => SetField(ref _clearCoat, value);
	}

	/// <summary>
	/// Flakes that sparkle in the sun, or null for none. Ignored on a transparent material, and on one that uses the
	/// foliage, water or impostor shading model.
	/// </summary>
	public GlintShading? Glints
	{
		get => _glints;
		set => SetField(ref _glints, value);
	}

	/// <summary>
	/// For a transparent material: reflections are traced from its surface rather than read from the sky, when the
	/// view traces reflections. Only the nearest such surface in each pixel gets them; see docs/transparent-reflections.md.
	/// </summary>
	public bool TracedReflections
	{
		get => _tracedReflections;
		set => SetField(ref _tracedReflections, value);
	}

	/// <summary>How the material's vertices move in the scene's wind, in every pass that rasterises it.</summary>
	public MaterialWind Wind
	{
		get => _wind;
		set => SetField(ref _wind, value);
	}

	internal IMaterialResources? Resources
	{
		get
		{
			lock (_stateSync)
			{
				return _resources;
			}
		}
	}

	internal int ContentRevision
	{
		get
		{
			lock (_stateSync)
			{
				return _contentRevision;
			}
		}
	}

	internal int ResourceRevision
	{
		get
		{
			lock (_stateSync)
			{
				return _resourceRevision;
			}
		}
	}

	internal int LastBuiltContentRevision
	{
		get
		{
			lock (_stateSync)
			{
				return _lastBuiltContentRevision;
			}
		}
	}

	internal bool HasGpuResources
	{
		get
		{
			lock (_stateSync)
			{
				return _hasGpuResources;
			}
		}
	}

	internal bool ResourceRequestPending
	{
		get
		{
			lock (_stateSync)
			{
				return _resourceRequestPending;
			}
		}
	}

	/// <summary>The queue this material sends itself to when it changes, or null until a renderer tracks it.</summary>
	internal MaterialUploadQueue? UploadQueue
	{
		get
		{
			lock (_stateSync)
			{
				return _uploadQueue;
			}
		}
	}

	/// <summary>
	/// Sends this material's changes to <paramref name="queue"/> from now on, and marks it requested, since the queue
	/// holds it from the moment it starts tracking it.
	/// </summary>
	internal void AttachUploadQueue(MaterialUploadQueue queue)
	{
		ArgumentNullException.ThrowIfNull(queue);

		lock (_stateSync)
		{
			_uploadQueue = queue;
			_resourceRequestPending = true;
		}
	}

	internal void MarkResourceRequested()
	{
		lock (_stateSync)
		{
			_resourceRequestPending = true;
		}
	}

	internal void ClearResourceRequestPending()
	{
		lock (_stateSync)
		{
			_resourceRequestPending = false;
		}
	}

	/// <summary>Records resources built from this material as it stood at <paramref name="builtContentRevision"/>.</summary>
	/// <param name="builtContentRevision">
	/// The <see cref="ContentRevision"/> read before building, so a change made while the resources were being built
	/// still counts as unbuilt and is built on the next upload.
	/// </param>
	internal void MarkGpuResourcesBuilt(IMaterialResources resources, int builtContentRevision)
	{
		ArgumentNullException.ThrowIfNull(resources);

		lock (_stateSync)
		{
			_resources = resources;
			_hasGpuResources = true;
			_resourceRequestPending = false;
			_lastBuiltContentRevision = builtContentRevision;
			_lastBuiltTextureRevisionHash = ComputeTextureRevisionHashUnsafe();
			_resourceRevision++;
		}
	}

	internal void MarkGpuResourcesDirty()
	{
		lock (_stateSync)
		{
			_resources = null;
			_hasGpuResources = false;
			_resourceRequestPending = false;
		}
	}

	internal bool NeedsGpuResourceRebuild()
	{
		lock (_stateSync)
		{
			if (_hasGpuResources == false || _resources is null)
			{
				return true;
			}

			return _lastBuiltContentRevision != _contentRevision ||
			       _lastBuiltTextureRevisionHash != ComputeTextureRevisionHashUnsafe();
		}
	}

	internal bool AreRequiredTextureResourcesReady()
	{
		lock (_stateSync)
		{
			return _albedoTexture?.HasGpuResources == true &&
			       _ormTexture?.HasGpuResources == true &&
			       _normalTexture?.HasGpuResources == true &&
			       _emissiveTexture?.HasGpuResources == true;
		}
	}

	/// <summary>The texture in <paramref name="slot"/>, from 0 to <see cref="TextureSlotCount"/> - 1, or null when unset.</summary>
	internal Texture? GetTexture(int slot)
	{
		lock (_stateSync)
		{
			return slot switch
			{
				0 => _albedoTexture,
				1 => _ormTexture,
				2 => _normalTexture,
				3 => _emissiveTexture,
				_ => throw new ArgumentOutOfRangeException(nameof(slot))
			};
		}
	}

	internal bool DependsOnTexture(Texture texture)
	{
		ArgumentNullException.ThrowIfNull(texture);

		lock (_stateSync)
		{
			return ReferenceEquals(_albedoTexture, texture) ||
			       ReferenceEquals(_ormTexture, texture) ||
			       ReferenceEquals(_normalTexture, texture) ||
			       ReferenceEquals(_emissiveTexture, texture);
		}
	}

	/// <summary>
	/// Counts a change and, once a renderer tracks this material, queues it to be rebuilt. It queues itself at most
	/// once until the queue takes it, however many properties change in between.
	/// </summary>
	/// <param name="texturesChanged">
	/// Whether a texture was replaced. The built resources point at the old textures, which can be released, so they are
	/// dropped and draws using this material wait for the rebuild. Any other change keeps them, since they do not depend
	/// on it, and draws keep drawing until the rebuild picks the change up.
	/// </param>
	private void MarkContentDirty(bool texturesChanged)
	{
		MaterialUploadQueue? queue = null;
		lock (_stateSync)
		{
			_contentRevision++;
			if (texturesChanged)
			{
				_resources = null;
				_hasGpuResources = false;
			}

			if (_uploadQueue is not null && _resourceRequestPending == false)
			{
				_resourceRequestPending = true;
				queue = _uploadQueue;
			}
		}

		// Outside this material's lock: the queue holds its own while it reads materials.
		queue?.Queue(this);
	}

	private void SetField<T>(ref T field, T value)
	{
		if (EqualityComparer<T>.Default.Equals(field, value))
		{
			return;
		}

		field = value;
		MarkContentDirty(texturesChanged: false);
	}

	private void SetTextureField(ref Texture field, Texture value)
	{
		ArgumentNullException.ThrowIfNull(value);
		if (ReferenceEquals(field, value))
		{
			return;
		}

		field = value;
		MarkContentDirty(texturesChanged: true);
	}

	private int ComputeTextureRevisionHashUnsafe()
	{
		var hash = new HashCode();
		hash.Add(_albedoTexture?.ResourceRevision ?? 0);
		hash.Add(_ormTexture?.ResourceRevision ?? 0);
		hash.Add(_normalTexture?.ResourceRevision ?? 0);
		hash.Add(_emissiveTexture?.ResourceRevision ?? 0);
		return hash.ToHashCode();
	}
}

public enum AlphaMode
{
	Opaque,
	AlphaTest,
	AlphaBlend
}
