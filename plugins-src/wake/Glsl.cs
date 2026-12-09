// The plugin's GLSL, embedded: the compute step (wake_cs.glsl) and the water stage's wake slot (wake_slot.glsl).
namespace CX.Plugins.Wake;

internal static class Glsl
{
    /// <summary>An embedded file's text, LF line ends; empty when the plugin carries no such file.</summary>
    internal static string Read(string name)
    {
        using Stream? s = typeof(Glsl).Assembly.GetManifestResourceStream(name);
        if (s == null) return "";
        using var r = new StreamReader(s);
        return r.ReadToEnd().Replace("\r\n", "\n");
    }
}
