using System.Runtime.CompilerServices;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering;

/// <summary>What <see cref="MaterialUploadQueue.Upload"/> needs from the renderer.</summary>
internal interface IMaterialUploadTarget
{
	/// <summary>Requests GPU resources for a texture a queued material samples. Called again until they exist.</summary>
	void RequestTexture(Texture texture);

	/// <summary>Builds a material's GPU resources from its textures' resources, which all exist.</summary>
	IMaterialResources CreateMaterialResources(Material material);
}

/// <summary>
/// The materials a renderer keeps on the GPU, and the ones among them whose resources it has yet to build or rebuild.
/// See docs/material-upload.md.
/// </summary>
/// <remarks>
/// A material joins with <see cref="Track"/>: when the renderer is asked for it, or the first time a draw uses it. From
/// then on the material queues itself whenever one of its properties changes, so finding changed materials costs
/// nothing per frame and an unchanged material is never looked at. Only a shader reload and a texture re-upload walk
/// every tracked material. Materials change on the game thread while <see cref="Upload"/> runs on the render thread;
/// every member is thread-safe.
/// </remarks>
internal sealed class MaterialUploadQueue
{
	private static readonly object TrackedMarker = new();

	private readonly object _sync = new();
	private readonly HashSet<Material> _pending = new(ReferenceEqualityComparer.Instance);
	// Weak, so that an unloaded material goes.
	private readonly ConditionalWeakTable<Material, object> _tracked = new();
	// Render thread only: the materials one Upload or invalidation works through, kept to avoid allocating each frame.
	private readonly List<Material> _working = new();

	/// <summary>How many materials wait for the next <see cref="Upload"/>.</summary>
	public int PendingCount
	{
		get
		{
			lock (_sync)
			{
				return _pending.Count;
			}
		}
	}

	/// <summary>Whether <paramref name="material"/> sends its changes to this queue.</summary>
	public bool IsTracking(Material material)
	{
		ArgumentNullException.ThrowIfNull(material);

		return ReferenceEquals(material.UploadQueue, this);
	}

	/// <summary>
	/// Tracks <paramref name="material"/> and queues it, so the next <see cref="Upload"/> builds its resources, or
	/// rebuilds them if it changed since they were built. A material another queue tracked moves to this one.
	/// </summary>
	public void Track(Material material)
	{
		ArgumentNullException.ThrowIfNull(material);

		material.AttachUploadQueue(this);
		lock (_sync)
		{
			_tracked.AddOrUpdate(material, TrackedMarker);
			_pending.Add(material);
		}
	}

	/// <summary>Queues a tracked material that changed. The material calls this itself.</summary>
	internal void Queue(Material material)
	{
		lock (_sync)
		{
			_pending.Add(material);
		}
	}

	/// <summary>
	/// Drops every tracked material's resources and queues it, for a shader reload that disposed the pipelines those
	/// resources hold.
	/// </summary>
	public void InvalidateAll()
	{
		lock (_sync)
		{
			foreach (var (material, _) in _tracked)
			{
				material.MarkGpuResourcesDirty();
				_pending.Add(material);
			}
		}
	}

	/// <summary>
	/// Drops the resources of every tracked material that samples one of <paramref name="changedTextures"/>, whose
	/// descriptors they hold, and queues it. Render thread only.
	/// </summary>
	public void InvalidateDependents(IReadOnlyList<Texture> changedTextures)
	{
		ArgumentNullException.ThrowIfNull(changedTextures);

		_working.Clear();
		lock (_sync)
		{
			foreach (var (material, _) in _tracked)
			{
				_working.Add(material);
			}
		}

		for (var i = 0; i < _working.Count; i++)
		{
			var material = _working[i];
			for (var textureIndex = 0; textureIndex < changedTextures.Count; textureIndex++)
			{
				if (material.DependsOnTexture(changedTextures[textureIndex]) == false)
				{
					continue;
				}

				material.MarkGpuResourcesDirty();
				material.MarkResourceRequested();
				Queue(material);
				break;
			}
		}

		_working.Clear();
	}

	/// <summary>
	/// Builds the resources of every queued material that needs them and whose textures are ready, and adds the
	/// materials it built to <paramref name="uploaded"/>. Render thread only.
	/// </summary>
	/// <remarks>
	/// A material still waiting for a texture's resources stays queued. One with a texture unset leaves the queue,
	/// since it cannot build before that texture is set, which queues it again. A queued material that has not changed
	/// since its resources were built is left as it is.
	/// </remarks>
	public void Upload(IMaterialUploadTarget target, List<Material> uploaded)
	{
		ArgumentNullException.ThrowIfNull(target);
		ArgumentNullException.ThrowIfNull(uploaded);

		_working.Clear();
		lock (_sync)
		{
			if (_pending.Count == 0)
			{
				return;
			}

			_working.AddRange(_pending);
			_pending.Clear();
		}

		for (var i = 0; i < _working.Count; i++)
		{
			UploadMaterial(target, _working[i], uploaded);
		}

		_working.Clear();
	}

	private void UploadMaterial(IMaterialUploadTarget target, Material material, List<Material> uploaded)
	{
		// From here on a change queues the material again, so one made while it builds is not lost.
		material.ClearResourceRequestPending();

		var textureUnset = false;
		for (var slot = 0; slot < Material.TextureSlotCount; slot++)
		{
			var texture = material.GetTexture(slot);
			if (texture is null)
			{
				textureUnset = true;
				continue;
			}

			target.RequestTexture(texture);
		}

		if (material.AreRequiredTextureResourcesReady() == false)
		{
			if (textureUnset)
			{
				return;
			}

			material.MarkResourceRequested();
			Queue(material);
			return;
		}

		if (material.NeedsGpuResourceRebuild() == false)
		{
			return;
		}

		var contentRevision = material.ContentRevision;
		var resources = target.CreateMaterialResources(material);
		material.MarkGpuResourcesBuilt(resources, contentRevision);
		uploaded.Add(material);
	}
}
