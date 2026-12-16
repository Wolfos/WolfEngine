using System.Numerics;

namespace WolfEngine.Rendering;

internal readonly record struct FogVolumePacket(FogVolume Volume, Matrix4x4 Transform);
