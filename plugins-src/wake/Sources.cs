// What stirs the water: a ring train at each footfall in it (stronger at a run), and a moving body's push, which the
// wave field spreads into a V behind it. All scale with the body's size. Packed for wake_cs.glsl's uWakeSrc[64].
using System.Numerics;

namespace CX.Plugins.Wake;

internal static class Sources
{
    /// <summary>A footfall's ring train: how long it pumps the water and its peak forcing, m/s of surface, for a body of
    /// <see cref="RefRadius"/>; a run's is this many times that.</summary>
    internal const float PulseSec = 0.3f, StepForcing = 1.0f, RunScale = 2.5f;
    /// <summary>A moving body's push, m/s of surface per m/s of its speed, the speed it counts up to, and the slowest move
    /// that stirs at all.</summary>
    internal const float PushPerSpeed = 0.2f, MaxSpeed = 6f, MinSpeed = 0.25f;
    /// <summary>Speed past which a body runs, m/s.</summary>
    internal const float RunSpeed = 3f;
    /// <summary>The body every size is relative to, its share that stirs, and the narrowest source, metres.</summary>
    internal const float RefRadius = 0.5f, StirShare = 1.6f, MinStir = 0.5f, MaxStir = 2f;
    /// <summary>A body's own stride length, as a share of its radius past the reference, between footfalls it makes up when
    /// cx.snow.stride is quiet (interiors, weather off); and how long a quiet stride point is trusted to be on.</summary>
    internal const float StepLenM = 0.9f, StrideQuietSec = 2f;
    /// <summary>Footfall rings held at once, and the bodies tracked for made-up footfalls (direct-mapped).</summary>
    internal const int MaxPulses = 16, StepBuckets = 64;

    internal struct Pulse
    {
        public Vector2 At;
        public float Born, Forcing, Radius;
    }

    internal sealed class SourceState
    {
        public readonly Pulse[] Pulses = new Pulse[MaxPulses];
        public int NextPulse;
        public float LastStride = float.NegativeInfinity;
        public readonly uint[] StepId = new uint[StepBuckets];
        public readonly Vector2[] StepAt = new Vector2[StepBuckets];
        public readonly float[] StepDist = new float[StepBuckets];
        public int Footfalls, MadeUp;
    }

    /// <summary>A body's size against the reference, held to a sane range.</summary>
    internal static float SizeScale(float radius) => Math.Clamp(radius / RefRadius, 0.4f, 3f);

    /// <summary>The radius a body of <paramref name="radius"/> stirs over.</summary>
    internal static float StirRadius(float radius) => Math.Clamp(radius * StirShare, MinStir, MaxStir);

    /// <summary>A footfall at <paramref name="at"/> by a body of <paramref name="radius"/> moving at <paramref name="speed"/>.</summary>
    internal static void Footfall(SourceState s, Vector2 at, float radius, float speed, float now)
    {
        float k = SizeScale(radius) * (speed >= RunSpeed ? RunScale : 1f);
        s.Pulses[s.NextPulse] = new Pulse { At = at, Born = now, Forcing = StepForcing * k, Radius = StirRadius(radius) * (speed >= RunSpeed ? 1.3f : 1f) };
        s.NextPulse = (s.NextPulse + 1) % MaxPulses;
        s.Footfalls++;
    }

    /// <summary>A ring train's forcing <paramref name="age"/> seconds in: one push down and one up, so the water it moves
    /// comes back and the rings it leaves do not lift the pool.</summary>
    internal static float PulseForcing(float forcing, float age)
        => age < 0f || age >= PulseSec ? 0f : -forcing * MathF.Sin(MathF.Tau * age / PulseSec);

    /// <summary>Has a body moved far enough since its last made-up footfall to make another? Only while the stride point
    /// has been quiet; a body new to its bucket starts counting.</summary>
    internal static bool MadeUpStep(SourceState s, uint id, Vector2 at, float radius, float now)
    {
        if (now - s.LastStride < StrideQuietSec) return false;
        int b = (int)(unchecked(id * 2654435761u) >> 26) & (StepBuckets - 1);
        if (s.StepId[b] != id) { s.StepId[b] = id; s.StepAt[b] = at; s.StepDist[b] = 0f; return false; }
        s.StepDist[b] += Vector2.Distance(at, s.StepAt[b]);
        s.StepAt[b] = at;
        if (s.StepDist[b] < StepLenM * MathF.Sqrt(SizeScale(radius))) return false;
        s.StepDist[b] = 0f;
        s.MadeUp++;
        return true;
    }

    /// <summary>A moving body's two sources: the water it shoves up ahead of it and the trough it leaves, each its push.</summary>
    internal static void AddBody(Span<Vector4> into, ref int count, Vector2 at, Vector2 vel, float radius, float gain)
    {
        float push = Push(vel.Length(), radius) * gain;
        if (push == 0f || !BodyEnds(at, vel, radius, out Vector2 bow, out Vector2 stern)) return;
        float r = StirRadius(radius);
        Add(into, ref count, bow, r, -push, vel);
        Add(into, ref count, stern, r, push, vel);
    }

    /// <summary>Appends a source's two vec4s at <paramref name="count"/>; false when the array is full.</summary>
    internal static bool Add(Span<Vector4> into, ref int count, Vector2 at, float radius, float forcing, Vector2 vel)
    {
        if (count >= Sim.MaxSources || forcing == 0f) return false;
        into[2 * count] = new Vector4(at, radius, forcing * Sim.SubDt);
        into[2 * count + 1] = new Vector4(vel, 0f, 0f);
        count++;
        return true;
    }

    /// <summary>The live footfall rings into <paramref name="into"/>, scaled by <paramref name="gain"/>.</summary>
    internal static void AddPulses(SourceState s, Span<Vector4> into, ref int count, float now, float gain)
    {
        foreach (ref readonly Pulse p in s.Pulses.AsSpan())
        {
            float f = PulseForcing(p.Forcing, now - p.Born) * gain;
            if (f != 0f) Add(into, ref count, p.At, p.Radius, f, Vector2.Zero);
        }
    }

    /// <summary>A waterfall's churn: its forcing at strength 1, its stir radius from narrow to wide, and the two beat
    /// rates (Hz) it pounds at; most falls hold at most <see cref="MaxFallSources"/> sources.</summary>
    internal const float FallForcing = 1.4f, FallRadiusMin = 0.6f, FallRadiusMax = 1.4f, FallHzA = 2.3f, FallHzB = 3.7f;
    internal const int MaxFallSources = 8;

    /// <summary>A fall's forcing at <paramref name="now"/>: two beats out of step with each other and with every other
    /// fall (<paramref name="seed"/>), mean zero so the pool does not rise under it.</summary>
    internal static float FallBeat(float strength, float now, int seed)
    {
        float p = seed * 1.618f;
        return -FallForcing * strength * (0.65f * MathF.Sin(MathF.Tau * FallHzA * now + p) + 0.35f * MathF.Sin(MathF.Tau * FallHzB * now + 2.4f * p));
    }

    /// <summary>A fall into <paramref name="into"/>: a source that pounds the pool where the water lands.</summary>
    internal static void AddFall(Span<Vector4> into, ref int count, Vector4 fall, int seed, float now, float gain)
    {
        float s = Math.Clamp(fall.W, 0f, 1f);
        Add(into, ref count, new Vector2(fall.X, fall.Y), FallRadiusMin + (FallRadiusMax - FallRadiusMin) * s, FallBeat(s, now, seed) * gain, Vector2.Zero);
    }

    /// <summary>Where a moving body's bow mound and trough sit; false when it moves too slowly to make them.</summary>
    internal static bool BodyEnds(Vector2 at, Vector2 vel, float radius, out Vector2 bow, out Vector2 stern)
    {
        float speed = vel.Length(), r = StirRadius(radius);
        bow = stern = at;
        if (speed < MinSpeed) return false;
        Vector2 dir = vel / speed;
        bow = at + dir * (r * BowAhead);
        stern = at - dir * (r * TroughBehind);
        return true;
    }

    /// <summary>How far ahead of a moving body, in stir radii, its bow mound rides; the trough sits this far behind.</summary>
    internal const float BowAhead = 0.8f, TroughBehind = 0.3f;

    /// <summary>A moving body's push: a dip under it, travelling with it.</summary>
    internal static float Push(float speed, float radius)
        => speed < MinSpeed ? 0f : -PushPerSpeed * MathF.Min(speed, MaxSpeed) * SizeScale(radius);
}
