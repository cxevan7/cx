// sdk/services/cx_creature.h for C# plugins.
using System.Numerics;
using System.Runtime.InteropServices;

namespace CX.PluginSdk;

/// <summary>cx_creature.h constants.</summary>
public static class CxCreatureAbi
{
    public const int Fresh = 1;
    /// <summary>v2: the server's damage level for the body is the stock dead row (5).</summary>
    public const int Down = 2;
    /// <summary>v2: the damage level row is known; <see cref="LevelOf"/> reads it.</summary>
    public const int Level = 4;
    /// <summary>The damagelevels.2da row in <paramref name="flags"/> (valid with <see cref="Level"/>).</summary>
    public static int LevelOf(int flags) => flags >> 8 & 0xFF;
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
