using System.Numerics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.AssetPipeline;

namespace WolfEngine;

[RuntimeAsset(AssetType.Material, typeof(MaterialAsset), typeof(IMaterialRuntimeAssetResolver))]
public sealed class Material
{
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
	private bool _tracedReflections;
	private MaterialWind _wind = new();
    private IMaterialResources? _resources;
    private int _contentRevision = 1;
    private int _resourceRevision;
    private int _lastBuiltContentRevision;
    private int _lastBuiltTextureRevisionHash;
    private bool _hasGpuResources;
    private bool _resourceRequestPending;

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
        set => SetReferenceField(ref _albedoTexture, value);
    }

    public Texture OrmTexture
    {
        get => _ormTexture;
        set => SetReferenceField(ref _ormTexture, value);
    }

    public Texture NormalTexture
    {
        get => _normalTexture;
        set => SetReferenceField(ref _normalTexture, value);
    }

    public Texture EmissiveTexture
    {
        get => _emissiveTexture;
        set => SetReferenceField(ref _emissiveTexture, value);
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

    internal void MarkGpuResourcesBuilt(IMaterialResources resources)
    {
        ArgumentNullException.ThrowIfNull(resources);

        lock (_stateSync)
        {
            _resources = resources;
            _hasGpuResources = true;
            _resourceRequestPending = false;
            _lastBuiltContentRevision = _contentRevision;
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

    internal Texture[] GetTrackedTextures()
    {
        lock (_stateSync)
        {
            return new[]
            {
                _albedoTexture,
                _ormTexture,
                _normalTexture,
                _emissiveTexture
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

    private void MarkContentDirty()
    {
        lock (_stateSync)
        {
            _contentRevision++;
            _resources = null;
            _hasGpuResources = false;
        }
    }

    private void SetField<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        MarkContentDirty();
    }

    private void SetReferenceField<T>(ref T field, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (ReferenceEquals(field, value))
        {
            return;
        }

        field = value;
        MarkContentDirty();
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
