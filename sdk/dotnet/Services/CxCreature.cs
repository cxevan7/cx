// sdk/services/cx_creature.h for C# plugins.
using System.Numerics;
using System.Runtime.InteropServices;

namespace CX.PluginSdk;

/// <summary>cx_creature.h constants.</summary>
public static class CxCreatureAbi
{
    public const int Fresh = 1;
    /// <summary>v2: the server's damage level for the body is the dead row.</summary>
    public const int Down = 2;
}

[StructLayout(LayoutKind.Sequential)]
public struct CxCreature
{
    public uint Id;
    public int Flags;
    public Vector3 Pos, Vel;
    public float Radius, Height;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct CxCreatureService
{
    public uint Version, Size;
    public delegate* unmanaged[Cdecl]<float, float, float, CxCreature*, int, int> Nearby;
    /// <summary>Version 2.</summary>
    public delegate* unmanaged[Cdecl]<uint, float, int> SetCoat;
}
