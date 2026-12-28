using System.Runtime.Versioning;
using SharpMetal.Foundation;
using SharpMetal.Metal;

namespace WolfEngine.Rendering.Backend.Metal;

/// <summary>
/// The descriptor table owns one set for the device lifetime. Only shader-read-only
/// textures can skip per-encoder useResource. Render targets, depth and writable
/// textures still need usage declarations for Metal's hazard tracking.
/// </summary>
[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
internal sealed class MetalTextureResidency : IDisposable
{
	private readonly Dictionary<int, MTLTexture> _encoderReads = new();
	private readonly Dictionary<nint, int> _residentViewCounts = new();
	private MTLResidencySet _set;
	private bool _dirty;

	internal MetalTextureResidency(MTLResidencySet set)
	{
		_set = set;
	}

	internal static MTLResidencySet CreateSet(MTLDevice device)
	{
		if (GraphicsConfig.EnableMetalResidencySets == false) return default;

		if (OperatingSystem.IsMacOSVersionAtLeast(15) == false &&
			OperatingSystem.IsIOSVersionAtLeast(18) == false)
		{
			return default;
		}

		// Devices without residency support can return nil even on a recent OS.
		using var descriptor = new MTLResidencySetDescriptor();
		NSError error = default;

		return device.NewResidencySet(descriptor, ref error);
	}

	internal Dictionary<int, MTLTexture>.ValueCollection EncoderReads => _encoderReads.Values;

	internal void AddView(int index, MTLTexture texture, TextureUsage usage)
	{
		var allocation = texture.NativePtr;
		if (_set.NativePtr == 0 || usage != TextureUsage.ShaderResource)
		{
			_encoderReads.Add(index, texture);
			return;
		}

		// Several descriptors may refer to the same allocation. Metal set membership
		// is unique, so only the last view can remove it.
		_residentViewCounts.TryGetValue(allocation, out var count);
		_residentViewCounts[allocation] = count + 1;
		if (count > 0) return;

		_set.AddAllocation(new MTLAllocation(allocation));
		_dirty = true;
	}

	internal void RemoveView(int index, MTLTexture texture)
	{
		if (_encoderReads.Remove(index) || _set.NativePtr == 0) return;

		var allocation = texture.NativePtr;
		var count = _residentViewCounts[allocation];
		if (count > 1)
		{
			_residentViewCounts[allocation] = count - 1;
			return;
		}

		_residentViewCounts.Remove(allocation);
		_set.RemoveAllocation(new MTLAllocation(allocation));
		_dirty = true;
	}

	internal void Use(MTLCommandBuffer commandBuffer)
	{
		if (_set.NativePtr == 0) return;

		// Batch descriptor changes through the end of recording. The same set is
		// referenced once per bindless command buffer, including the UI submission.
		if (_dirty)
		{
			_set.Commit();
			_dirty = false;
		}

		commandBuffer.UseResidencySet(_set);
	}

	public void Dispose()
	{
		if (_set.NativePtr == 0) return;

		_set.Dispose();
		_set = default;
		_residentViewCounts.Clear();
	}
}
