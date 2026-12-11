// sdk/services/cx_water.h for C# plugins.
using System.Runtime.InteropServices;

namespace CX.PluginSdk;

/// <summary>cx_water.h <c>CX_WATER_*</c> flag bits.</summary>
public static class CxWaterFlags
{
    public const int Active = 1, Rain = 2, Snow = 4, Settled = 8;
}

[StructLayout(LayoutKind.Sequential)]
public struct CxWaterTick
{
    public float Dt;
    public int Flags;
    public float Density, Snow, MeltSec;
    public int Frame;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CxWaterService
{
    public uint Version, Size;
    public delegate* unmanaged[Cdecl]<CxWaterTick*, void> State;
    public delegate* unmanaged[Cdecl]<int, float, void> SetIce;
    public delegate* unmanaged[Cdecl]<float> Ice;
    /// <summary>v2: the moving surface's window (x0, y0, metres a cell, cells a side; 0 = off).</summary>
    public delegate* unmanaged[Cdecl]<int, float, float, float, int, void> SetSurface;
    /// <summary>v2: the water surface map's serial.</summary>
    public delegate* unmanaged[Cdecl]<long> SurfaceSerial;
    /// <summary>v2: a copy of the water surface map (z, key), origin = x, y, texels a metre; returns the side.</summary>
    public delegate* unmanaged[Cdecl]<float*, byte*, int, float*, int> SurfaceCover;
    /// <summary>v2: where falling water lands in a pool: x, y, the surface height, strength 0..1; returns the count.</summary>
    public delegate* unmanaged[Cdecl]<float*, int, int> SurfaceFalls;
    /// <summary>v3: the flow at world (x, y): xy m/s, z the channel width (m), w how much it is a channel; 1 on the map.</summary>
    public delegate* unmanaged[Cdecl]<float, float, float*, int> SurfaceFlow;
}
