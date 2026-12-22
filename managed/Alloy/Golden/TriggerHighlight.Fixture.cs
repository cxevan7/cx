using System;
using System.Numerics;

namespace CX.Alloy;

/// <summary>The trigger highlight golden's fixture: the frame's highlighted triggers staged as <see cref="Enroll"/> would
/// have staged them, without a trigger table to read.</summary>
internal static partial class TriggerHighlight
{
    /// <summary>One more highlighted trigger: its <paramref name="outline"/> in world xy, the world z it spans (its height
    /// already added) and its colour. False when the caps are reached.</summary>
    internal static bool EnrollFixture(ReadOnlySpan<Vector2> outline, float zLo, float zHi, Vector4 colour)
    {
        StageState s = _st;
        int np = outline.Length;
        if (s.Count >= MaxTriggers || np < 3 || s.Points + np > MaxPoints) return false;
        for (int p = 0; p < np; p++) s.Stage[PointBase + s.Points + p] = new Vector4(outline[p], 0f, 0f);
        s.Stage[s.Count] = new Vector4(s.Points, np, zLo, zHi);
        s.Stage[MaxTriggers + s.Count] = colour;
        s.Points += np;
        s.Count++;
        return true;
    }

    /// <summary>No trigger highlighted: what the frames after the golden see.</summary>
    internal static void ClearFixture() => _st.Count = _st.Points = 0;
}
