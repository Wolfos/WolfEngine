using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Miniaudio;

namespace WolfEngine.Audio;

/// <summary>The MiniAudio engine, with one sound group per <see cref="AudioBus"/>. Used only on the audio thread.</summary>
internal sealed unsafe class MiniAudioEngine : IAudioBackend
{
	private ma_engine* _engine;
	private readonly nint[] _groups = new nint[AudioBuses.Count];

	public MiniAudioEngine()
	{
		_engine = (ma_engine*)NativeMemory.AllocZeroed((nuint)sizeof(ma_engine));
		Ensure(ma.engine_init(null, _engine), "initialize audio engine");
		try
		{
			for (var i = 0; i < _groups.Length; i++)
			{
				_groups[i] = (nint)CreateGroup();
			}
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	public IAudioBackendVoice CreateVoice(AudioContentStream content, AudioBus bus, bool loop, float volume, float pitch)
	{
		return new MiniAudioVoice(_engine, GetGroup(bus), content, loop, volume, pitch);
	}

	public void SetBusVolume(AudioBus bus, float volume)
	{
		ma.sound_group_set_volume(GetGroup(bus), volume);
	}

	public void SetMasterVolume(float volume)
	{
		Ensure(ma.engine_set_volume(_engine, volume), "set master volume");
	}

	private ma_sound* GetGroup(AudioBus bus)
	{
		return (ma_sound*)_groups[AudioBuses.ToIndex(bus)];
	}

	private ma_sound* CreateGroup()
	{
		var group = (ma_sound*)NativeMemory.AllocZeroed((nuint)sizeof(ma_sound));
		var result = ma.sound_group_init(_engine, 0, null, group);
		if (result != ma_result.MA_SUCCESS)
		{
			NativeMemory.Free(group);
			Ensure(result, "create audio bus");
		}

		return group;
	}

	public void Dispose()
	{
		for (var i = 0; i < _groups.Length; i++)
		{
			var group = (ma_sound*)_groups[i];
			if (group is null)
			{
				continue;
			}

			ma.sound_group_uninit(group);
			NativeMemory.Free(group);
			_groups[i] = 0;
		}

		if (_engine is not null)
		{
			ma.engine_uninit(_engine);
			NativeMemory.Free(_engine);
			_engine = null;
		}
	}

	internal static void Ensure(ma_result result, string action)
	{
		if (result != ma_result.MA_SUCCESS)
			throw new InvalidOperationException($"MiniAudio failed to {action} ({result}).");
	}
}

internal sealed unsafe class MiniAudioVoice : IAudioBackendVoice
{
	private ma_sound* _sound;
	private ma_decoder* _decoder;
	private GCHandle _stateHandle;
	private GCHandle _payloadHandle;
	private byte[]? _payloadBytes;
	private AudioContentStream? _content;

	public MiniAudioVoice(ma_engine* engine, ma_sound* group, AudioContentStream content, bool loop, float volume,
		float pitch)
	{
		_content = content;
		_decoder = (ma_decoder*)NativeMemory.AllocZeroed((nuint)sizeof(ma_decoder));
		_sound = (ma_sound*)NativeMemory.AllocZeroed((nuint)sizeof(ma_sound));
		try
		{
			var config = ma.decoder_config_init_default();
			if (content.Header.StorageMode == AudioStorageMode.Predecoded)
			{
				// Cooked SFX are PCM WAV. Give MiniAudio a stable buffer directly instead of
				// using managed read callbacks on the real-time playback path.
				_payloadBytes = ReadAllBytes(content.Payload);
				_payloadHandle = GCHandle.Alloc(_payloadBytes, GCHandleType.Pinned);
				MiniAudioEngine.Ensure(
					ma.decoder_init_memory(_payloadHandle.AddrOfPinnedObject().ToPointer(), (nuint)_payloadBytes.Length,
						&config, _decoder), "initialize SFX decoder");
			}
			else
			{
				// The artifact stream is positioned just past the WOLFAUD header; MiniAudio seeks are
				// relative to the encoded payload, so remember where it starts.
				_stateHandle = GCHandle.Alloc(new StreamDecoderState(content.Payload, content.Payload.Position));
				MiniAudioEngine.Ensure(
					ma.decoder_init(&Read, &Seek, (void*)GCHandle.ToIntPtr(_stateHandle), &config, _decoder),
					"initialize stream decoder");
			}
			MiniAudioEngine.Ensure(
				ma.sound_init_from_data_source(engine, _decoder, (uint)ma_sound_flags.MA_SOUND_FLAG_NO_SPATIALIZATION,
					group, _sound), "create sound");
			ma.sound_set_spatialization_enabled(_sound, 0);
			ma.sound_set_looping(_sound, loop ? 1u : 0u);
			SetVolume(volume);
			SetPitch(pitch);
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	public bool IsFinished => _sound is not null && ma.sound_at_end(_sound) != 0;

	public void Start()
	{
		if (_sound is not null) MiniAudioEngine.Ensure(ma.sound_start(_sound), "start sound");
	}

	public void Pause()
	{
		if (_sound is not null) MiniAudioEngine.Ensure(ma.sound_stop(_sound), "pause sound");
	}

	public void SetVolume(float volume)
	{
		if (_sound is not null) ma.sound_set_volume(_sound, volume);
	}

	public void SetPitch(float pitch)
	{
		if (_sound is not null) ma.sound_set_pitch(_sound, pitch);
	}

	public void SetPan(float pan)
	{
		if (_sound is not null) ma.sound_set_pan(_sound, pan);
	}

	public void Dispose()
	{
		if (_sound is not null)
		{
			ma.sound_uninit(_sound);
			NativeMemory.Free(_sound);
			_sound = null;
		}

		if (_decoder is not null)
		{
			if (_decoder->pBackend is not null) ma.decoder_uninit(_decoder);
			NativeMemory.Free(_decoder);
			_decoder = null;
		}

		if (_stateHandle.IsAllocated) _stateHandle.Free();
		if (_payloadHandle.IsAllocated) _payloadHandle.Free();
		_payloadBytes = null;
		_content?.Dispose();
		_content = null;
	}

	private static byte[] ReadAllBytes(Stream stream)
	{
		using var memory = new MemoryStream();
		stream.CopyTo(memory);
		return memory.ToArray();
	}

	[UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
	private static ma_result Read(ma_decoder* decoder, void* output, nuint bytesToRead, nuint* bytesRead)
	{
		try
		{
			var state = (StreamDecoderState)GCHandle.FromIntPtr((nint)decoder->pUserData).Target!;
			var total = 0;
			var remaining = bytesToRead;
			while (remaining > 0)
			{
				var amount = checked((int)Math.Min(remaining, (nuint)int.MaxValue));
				var read = state.Stream.Read(new Span<byte>((byte*)output + total, amount));
				if (read == 0) break;
				total += read;
				remaining -= (nuint)read;
			}

			*bytesRead = (nuint)total;
			return total == 0 ? ma_result.MA_AT_END : ma_result.MA_SUCCESS;
		}
		catch
		{
			*bytesRead = 0;
			return ma_result.MA_IO_ERROR;
		}
	}

	[UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
	private static ma_result Seek(ma_decoder* decoder, long offset, ma_seek_origin origin)
	{
		try
		{
			var state = (StreamDecoderState)GCHandle.FromIntPtr((nint)decoder->pUserData).Target!;
			var target = origin switch
			{
				ma_seek_origin.ma_seek_origin_start => state.PayloadStart + offset,
				ma_seek_origin.ma_seek_origin_end => state.Stream.Length + offset,
				_ => state.Stream.Position + offset
			};
			if (target < state.PayloadStart || target > state.Stream.Length) return ma_result.MA_BAD_SEEK;
			state.Stream.Position = target;
			return ma_result.MA_SUCCESS;
		}
		catch
		{
			return ma_result.MA_BAD_SEEK;
		}
	}

	private sealed record StreamDecoderState(Stream Stream, long PayloadStart);
}
