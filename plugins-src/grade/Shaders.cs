// The GLSL this plugin splices into CX's slots (cx.shader): cx_plug_grade in the resolve, cx_plug_haze in the fog.
namespace CX.Plugins.Grade;

internal static class Shaders
{
    /// <summary>The cx.shader parameter the haze reads as CX_PLUG_HAZE.</summary>
    internal const string HazeParam = "haze";
    /// <summary>The slots this plugin fills.</summary>
    internal const string GradeSlot = "grade", HazeSlot = "haze";

    // Guarded: a stage may take more than one slot that reads the parameters.
    private const string Params = """
        #ifndef CX_PLUG_PARAMS_IN
        #define CX_PLUG_PARAMS_IN
        #include "cx_plug_params.glsl"
        #endif

        """;

    /// <summary>CX_GRADE, cx.grade's vector (the resolve binds no pass block, so not a cx.shader parameter):
    /// x = contrast - 1, y = saturation - 1, so an unset vector is the neutral grade. Skipped at neutral so the
    /// default frame is bit-identical to no plugin.</summary>
    internal const string Grade = """
        vec3 CxPlugGrade(vec3 c)
        {
            vec4 g = CX_GRADE;
            if (g.y != 0.0) c = max(mix(vec3(dot(c, vec3(0.2126, 0.7152, 0.0722))), c, 1.0 + g.y), vec3(0.0));
            // contrast pivots on 18% grey in log2, so mid-tones hold and the ends spread or gather
            if (g.x != 0.0) c = min(exp2((log2(max(c, vec3(1e-5))) - log2(0.18)) * (1.0 + g.x) + log2(0.18)), vec3(1.0));
            return c;
        }

        """;

    /// <summary>CX_PLUG_HAZE: x = 1 / haze distance (0 = off), y = sun glow, z = glow tightness g. CX's uFogHaze.x
    /// says where outdoor air may haze at all, and uFogHazeColor is the sky colour it hazes toward.</summary>
    internal const string Haze = Params + """
        float CxHazeT(vec3 world)
        {
            float k = uFogHaze.x * CX_PLUG_HAZE.x;
            return k > 0.0 ? exp(-distance(world, uEyePos) * k) : 1.0;
        }
        // toward the sky's colour with distance, brighter looking toward the sun (a Henyey-Greenstein lobe, 1 at g 0)
        vec3 CxHaze(vec3 lin, vec3 world)
        {
            float k = uFogHaze.x * CX_PLUG_HAZE.x;
            if (k <= 0.0) return lin;
            vec3 v = world - uEyePos;
            float d = length(v);
            float t = exp(-d * k);
            float g = CX_PLUG_HAZE.z;
            float mu = dot(v / max(d, 1e-4), uFogSun.xyz);
            float lobe = (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * mu, 1e-4), 1.5);
            return lin * t + uFogHazeColor * (1.0 + CX_PLUG_HAZE.y * lobe) * (1.0 - t);
        }

        """;
}
