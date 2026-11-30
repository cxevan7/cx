using System;
using System.Runtime.InteropServices;
using CX.Engine;
using CX.Framework;

namespace CX.Services.Nui;

/// <summary>Where NUI text meets <see cref="NuiColorText"/>: the baked font's width sees no tokens, so alignment and
/// wrapping see none; <c>nk_convert</c>'s text case, under either renderer, draws one colour piece at a time; edit fields
/// and text widgets mark the commands they push, and <c>nk_clear</c> ends the frame. Hot, allocation-free.</summary>
internal static unsafe class NuiColorHooks
{
    /// <summary>The trampolines and the context slot, set once at install; <see cref="Live"/> only when all five hooked.</summary>
    private sealed class HookState
    {
        public NkFontTextWidthFn Width;
        public IntPtr WidthTarget;
        public NkDrawListAddTextFn AddText;
        public NkEditBufferFn Edit;
        public NuiTextWidgetDrawFn Block;
        public NkClearFn Clear;
        public IntPtr* CtxSlot;
        public bool Live;
        /// <summary>Text commands drawn since the last <c>nk_clear</c>, the count <see cref="Looping"/> reads.</summary>
        public long Calls;
        public bool SaidLoop;
        public ExtenderLog? Log;
    }

    /// <summary>The smallest text command nuklear queues: its header and an empty string. More text draws in one frame
    /// than the queue holds at this size means the conversion is walking a cycle.</summary>
    private const int MinTextCommandBytes = 48;
    /// <summary>The queue size past which the cycle walk is not run: its visited set lives on the stack.</summary>
    private const ulong MaxWalkBytes = 1UL << 22;
    private const string LoopMessage = "NuiColorText: nuklear's command chain looped (the command at 0xXXXX linked back to 0xYYYY) -- the link was cut so the frame ends; once per session";

    private static readonly HookState H = new();

    internal static void Init(ExtenderLog log, HookService hooks)
    {
        if (!SymbolMap.Require(log, "NuiColorText", SymbolMap.NkFontTextWidth, SymbolMap.NkDrawListAddText,
                SymbolMap.NkEditBuffer, SymbolMap.NuiTextWidgetDraw, SymbolMap.NkClear, SymbolMap.Nuklear)
            || !EngineLayout.Require(log, "NuiColorText", "NkContext", "NkUserFont"))
        {
            Fail(log, "a nuklear text function or field did not resolve");
            return;
        }
        H.Log = log;
        H.CtxSlot = (IntPtr*)Native.Sym(SymbolMap.Nuklear);
        H.WidthTarget = SymbolMap.Resolve(SymbolMap.NkFontTextWidth, log);
        H.Width = hooks.InstallNkFontTextWidth(&OnWidth);
        H.Edit = hooks.InstallNkEditBuffer(&OnEdit);
        H.Block = hooks.InstallNuiTextWidgetDraw(&OnBlock);
        H.Clear = hooks.InstallNkClear(&OnClear);
        H.AddText = hooks.InstallNkDrawListAddText(&OnAddText);
        H.Live = H.Width != null && H.Edit != null && H.Block != null && H.Clear != null && H.AddText != null;
        if (!H.Live) Fail(log, "a nuklear text function did not hook");
    }

    private static void Fail(ExtenderLog log, string why)
    {
        log.Always($"NuiColorText: {why} -- NUI text shows colour tokens as the stock client does");
        Notice.Show(log, "Colour tokens in NUI text are off: " + why);
    }

    /// <summary>The client's one nuklear context; its slot resolved before any hook went in.</summary>
    private static NkContext Ctx => new(*H.CtxSlot);

    /// <summary>The font's own width, through the trampoline when the font is the baked atlas's, so measuring a piece
    /// never comes back through <see cref="OnWidth"/>.</summary>
    private static TextMeasure Measure(IntPtr font)
    {
        var f = new NkUserFont(font);
        return new TextMeasure(f.UserData, f.Height, f.Width == H.WidthTarget ? H.Width : (NkFontTextWidthFn)f.Width);
    }

    /// <summary>The queue's commands chain back on themselves, so <c>nk_convert</c> would draw forever: walk the chain from
    /// its first window as <c>nk__begin</c> does and end it at the link that closes the cycle. Seen live on Windows: a
    /// window's last command linked back into its own commands.</summary>
    private static string StringReplace2(string m, ulong a, ulong b) => m.Replace("XXXX", a.ToString("x")).Replace("YYYY", b.ToString("x"));

    private static void BreakCycle(NkContext c)
    {
        ulong allocated = c.MemAllocated;
        H.Calls = 0;
        if (allocated == 0 || allocated > MaxWalkBytes) return;
        IntPtr w = c.WindowBegin;
        uint seq = c.Seq;
        while (w != IntPtr.Zero)
        {
            var win = new NkWindow(w);
            if (win.BufBegin != win.BufEnd && (win.Flags & CX.Alloy.NuiWindows.WinHidden) == 0 && win.Seq == seq) break;
            w = win.Next;
        }
        if (w == IntPtr.Zero) return;
        Span<ulong> seen = stackalloc ulong[(int)(allocated / 8 / 64) + 1];
        ulong at = new NkWindow(w).BufBegin;
        while (at < allocated)
        {
            ulong bit = at / 8;
            seen[(int)(bit / 64)] |= 1UL << (int)(bit % 64);
            NkCommand cmd = c.CommandAt(at);
            ulong next = cmd.Next;
            if (next >= allocated) return;
            ulong nb = next / 8;
            if ((seen[(int)(nb / 64)] & (1UL << (int)(nb % 64))) != 0)
            {
                cmd.Next = allocated;
                if (!H.SaidLoop) { H.SaidLoop = true; H.Log?.Always(StringReplace2(LoopMessage, at, next)); }
                return;
            }
            at = next;
        }
    }

    [UnmanagedCallersOnly]
    private static float OnWidth(IntPtr userData, float height, byte* text, int len)
    {
        if (!H.Live || text == null || len <= 0) return H.Width(userData, height, text, len);
        return NuiColorText.Width(Native.Bytes((IntPtr)text, len), new TextMeasure(userData, height, H.Width));
    }

    [UnmanagedCallersOnly]
    private static void OnAddText(IntPtr list, IntPtr font, NkRect r, byte* text, int len, float height, uint fg)
    {
        if (H.Live && ++H.Calls > (long)(Ctx.MemAllocated / MinTextCommandBytes) + 64) BreakCycle(Ctx);
        var bytes = Native.Bytes((IntPtr)text, len);
        Span<ColorPiece> pieces = stackalloc ColorPiece[NuiColorText.MaxPieces];
        int n = !H.Live || bytes.IsEmpty ? -1 : NuiColorText.PlanAt(Ctx.OffsetOf(text), bytes, fg, Measure(font), pieces);
        if (n < 0)
        {
            H.AddText(list, font, r, text, len, height, fg);
            return;
        }
        for (int k = 0; k < n; k++)
        {
            var p = pieces[k];
            var at = new NkRect { X = r.X + p.X, Y = r.Y, W = r.W - p.X, H = r.H };
            fixed (byte* start = bytes.Slice(p.Start, p.Length)) H.AddText(list, font, at, start, p.Length, height, p.Color);
        }
    }

    [UnmanagedCallersOnly]
    private static uint OnEdit(IntPtr ctx, uint flags, IntPtr edit, IntPtr filter)
    {
        var c = new NkContext(ctx);
        ulong from = c.MemAllocated;
        NuiColorText.EnterEdit();
        uint r = H.Edit(ctx, flags, edit, filter);
        NuiColorText.LeaveEdit();
        NuiColorText.Mark(from, c.MemAllocated, edit: true);
        return r;
    }

    [UnmanagedCallersOnly]
    private static void OnBlock(IntPtr arg0, IntPtr arg1, IntPtr arg2)
    {
        ulong from = Ctx.MemAllocated;
        H.Block(arg0, arg1, arg2);
        NuiColorText.Mark(from, Ctx.MemAllocated, edit: false);
    }

    [UnmanagedCallersOnly]
    private static void OnClear(IntPtr ctx)
    {
        H.Clear(ctx);
        H.Calls = 0;
        NuiColorText.EndFrame();
    }

    /// <summary>Off-device: a three-command queue whose last command links back to its second is cut at that link, and
    /// a straight queue is left alone. Oracle: the offsets typed here.</summary>
    internal static void LoopSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "NuiColorHooks.LoopSelfCheck");
        const int CtxBytes = 1 << 15, WinBytes = 1 << 10, QueueBytes = 256;
        byte* ctx = (byte*)NativeMemory.AllocZeroed(CtxBytes);
        byte* win = (byte*)NativeMemory.AllocZeroed(WinBytes);
        byte* queue = (byte*)NativeMemory.AllocZeroed(QueueBytes);
        bool said = H.SaidLoop;
        ExtenderLog? was = H.Log;
        try
        {
            check.Expect(EngineLayout.NkCtxSeq < CtxBytes - 8 && EngineLayout.NkWinNext < WinBytes - 8, "the fake context and window hold every field the walk reads");
            var c = new NkContext((IntPtr)ctx);
            var w = new NkWindow((IntPtr)win);
            c.MemPtr = (IntPtr)queue; c.MemAllocated = 72; c.WindowBegin = (IntPtr)win; c.Seq = 1;
            w.Seq = 1; w.BufBegin = 0; w.BufEnd = 72;
            c.CommandAt(0).Next = 24; c.CommandAt(24).Next = 48; c.CommandAt(48).Next = 72;
            H.Log = null;
            BreakCycle(c);
            check.Expect(c.CommandAt(48).Next == 72 && c.CommandAt(24).Next == 48, "a queue that ends is left as it was");
            c.CommandAt(48).Next = 24;
            BreakCycle(c);
            check.Expect(c.CommandAt(48).Next == 72, "the link back to an already walked command is cut to the queue end");
            check.Expect(c.CommandAt(0).Next == 24 && c.CommandAt(24).Next == 48, "only the closing link changes");
        }
        finally
        {
            H.SaidLoop = said; H.Log = was;
            NativeMemory.Free(ctx); NativeMemory.Free(win); NativeMemory.Free(queue);
        }
        if (check.Ok) log.Info("NuiColorHooks.LoopSelfCheck: passed");
    }
}
