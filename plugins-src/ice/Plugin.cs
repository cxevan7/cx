// Frozen water: ponds, streams and pools freeze while it snows and thaw once the snow has gone, faster in rain.
// The weather comes from cx.water's tick; the look is GLSL in cx.shader's ice and icepaint slots, driven by one param.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CX.PluginSdk;

namespace CX.Plugins.Ice;

internal static unsafe class Plugin
{
    /// <summary>Snow cover over which lying snow keeps the water frozen once the fall has stopped.</summary>
    internal const float HoldSnow = 0.5f;
    /// <summary>How much faster rain thaws ice than a dry spell does.</summary>
    internal const float RainThaw = 4f;

    private sealed class IceState
    {
        public CxWaterService* Water;
        public CxShaderService* Shader;
        public int Strength = -1, FreezeSec = -1, Param = -1;
        public float Amount;
    }

    private static readonly IceState _s = new();

    [UnmanagedCallersOnly(EntryPoint = "cx_plugin_init", CallConvs = [typeof(CallConvCdecl)])]
    private static int Init(CxHostTable* host, int self)
    {
        if (!Cx.Attach(host, self)) return 1;
        _s.Water = Cx.Service<CxWaterService>("cx.water", 1);
        _s.Shader = Cx.Service<CxShaderService>("cx.shader", 1);
        if (_s.Water == null || _s.Shader == null) { Cx.Log("this CX has no cx.water or cx.shader service"); return 1; }
        _s.Strength = Cx.Slider("strength", "Freezing water", 0f, 1f, 0.05f, 1f,
                                "Ponds, streams and pools freeze while it snows: frost gathers along the banks, then ice creeps across "
                              + "the water, stilling its ripples. They thaw once the snow has gone, faster in rain. 0 = off.", CxAbi.TierAdvanced);
        _s.FreezeSec = Cx.Slider("freeze", "Freeze time", 30f, 3600f, 30f, 300f,
                                 "Seconds of full snowfall to freeze water over completely; thawing takes the melt time.", CxAbi.TierAdvanced);
        _s.Param = _s.Shader->Param(self, Pin("ice"));
        int water = _s.Shader->Splice(self, Pin("ice"), Pin(IceGlsl.Water));
        int paint = _s.Shader->Splice(self, Pin("icepaint"), Pin(IceGlsl.Paint));
        if (_s.Param < 0 || water < 0 || paint < 0) { Cx.Log($"cx.shader refused (param {_s.Param}, ice {water}, icepaint {paint})"); return 1; }
        if (Cx.On("cx.water.tick", CxAbi.After, &OnTick) < 0 || Cx.On("cx.water.reset", CxAbi.After, &OnReset) < 0)
        {
            Cx.Log("cx.water's points refused a hook");
            return 1;
        }
        Cx.Command("icecheck", "Runs the ice plugin's self-checks.", &OnCheck);
        return 0;
    }

    /// <summary>A NUL-terminated UTF-8 copy held for the process: init only.</summary>
    private static byte* Pin(string s)
    {
        byte[] b = Encoding.UTF8.GetBytes(s + "\0");
        byte* p = (byte*)NativeMemory.Alloc((nuint)b.Length);
        b.CopyTo(new Span<byte>(p, b.Length));
        return p;
    }

    /// <summary>One tick of the freeze: water freezes under falling snow, holds while snow still lies, and thaws as the
    /// snow does -- faster in rain. Off (no surface weather here) it is open water.</summary>
    internal static float Step(float amount, in CxWaterTick t, float freezeSec)
    {
        if ((t.Flags & CxWaterFlags.Active) == 0) return 0f;
        bool rain = (t.Flags & CxWaterFlags.Rain) != 0, snow = (t.Flags & CxWaterFlags.Snow) != 0;
        if ((t.Flags & CxWaterFlags.Settled) != 0) amount = snow ? 1f : 0f;
        float rate = snow ? t.Density / MathF.Max(freezeSec, 1f)
                   : t.Snow > HoldSnow && !rain ? 0f
                   : -(rain ? RainThaw : 1f) / MathF.Max(t.MeltSec, 1f);
        return Math.Clamp(amount + rate * t.Dt, 0f, 1f);
    }

    /// <summary>The amount the shader sees: the freeze under the player's row.</summary>
    private static void Show()
    {
        _s.Shader->SetParam(_s.Param, _s.Amount * Cx.GetFloat(_s.Strength), 0f, 0f, 0f);
        _s.Water->SetIce(Cx.Self, _s.Amount);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnTick(void* user, void* ctx)
    {
        _s.Amount = Step(_s.Amount, *(CxWaterTick*)ctx, Cx.GetFloat(_s.FreezeSec));
        Show();
        return CxAbi.Continue;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnReset(void* user, void* ctx)
    {
        _s.Amount = 0f;
        Show();
        return CxAbi.Continue;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnCheck(void* user, byte* args, byte* reply, int cap) => Cx.Reply(reply, cap, IceCheck.Run());
}
