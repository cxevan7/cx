// The plugin's GLSL, spliced into CX's cx.shader slots. Each text replaces the slot's default whole and defines the same
// functions (docs/spec/plugins/ice.md). Both read the param ice as CX_PLUG_ICE and stand down in a capture (uCapture).
namespace CX.Plugins.Ice;

internal static class IceGlsl
{
    /// <summary>What both stages share: the solid ice's crack network, its trapped bubbles and the snow dusting it.
    /// Each stage defines <c>CxIceNoise</c> (0..1 at uv <c>p</c>) ahead of it.</summary>
    private const string Solid = """
        // CX_PLUG_ICE: x the freeze shown, y the lying snow, z the crack amount, w the snow-on-ice setting
        const vec3 CX_ICE = vec3(0.72, 0.8, 0.86), CX_FROST = vec3(0.9, 0.93, 0.96);
        // solid ice: the body clear and clouded, a fracture's white, the snow dusting it
        const vec3 CX_ICE_CLEAR = vec3(0.5, 0.66, 0.78), CX_ICE_CLOUD = vec3(0.78, 0.86, 0.91);
        const vec3 CX_ICE_FRACTURE = vec3(0.93, 0.96, 0.99), CX_ICE_SNOW = vec3(0.94, 0.96, 0.99);
        // the freeze over which ice reads solid; the crack plates and the fine crazing between them (m)
        const vec2 CX_ICE_SOLID = vec2(0.7, 0.95);
        const float CX_ICE_PLATE_M = 1.7, CX_ICE_FINE_M = 0.45;
        // metres sideways per metre down a ray bends to inside ice (index 1.31), and the depth the fracture sheets reach
        const float CX_ICE_BEND = 0.76, CX_ICE_SHEET_M = 0.09;
        // the sheen: a slightly rough lobe at ice's own head-on reflectance
        const float CX_ICE_ROUGH = 0.16, CX_ICE_F0 = 0.018;

        float CxIceSolid(float a) { return smoothstep(CX_ICE_SOLID.x, CX_ICE_SOLID.y, a); }

        vec2 CxIceHash2(vec2 c)
        {
            uvec2 q = uvec2(ivec2(c)) * uvec2(1597334673u, 3812015801u);
            uint n = (q.x ^ q.y) * 1597334673u;
            return vec2(uvec2(n, n * 16807u)) * (1.0 / 4294967295.0);
        }

        /// Distance (cell units) to the nearest border of a jittered cell field, and that border's normal. Hashed per
        /// world cell, so the network never repeats; the jitter is held to 0.75 so a 3x3 search stays exact enough.
        vec3 CxIceCells(vec2 p)
        {
            vec2 n = floor(p), f = p - n, mg = vec2(0.0), mr = vec2(0.0);
            float md = 8.0;
            for (int j = -1; j <= 1; j++)
            for (int i = -1; i <= 1; i++)
            {
                vec2 g = vec2(i, j), r = g + 0.125 + 0.75 * CxIceHash2(n + g) - f;
                float d = dot(r, r);
                if (d < md) { md = d; mr = r; mg = g; }
            }
            md = 8.0;
            vec2 mn = vec2(0.0);
            for (int j = -1; j <= 1; j++)
            for (int i = -1; i <= 1; i++)
            {
                vec2 g = mg + vec2(i, j), r = g + 0.125 + 0.75 * CxIceHash2(n + g) - f;
                vec2 e = r - mr;
                if (dot(e, e) < 1e-5) continue;
                e = normalize(e);
                float d = dot(0.5 * (mr + r), e);
                if (d < md) { md = d; mn = e; }
            }
            return vec3(md, mn);
        }

        /// The cracks at <surf>, seen again at <deep> (the same point CX_ICE_SHEET_M down the view ray): x = the hairline at
        /// the surface, y = the white fracture sheet inside, zw = the tilt a crack's lip gives the surface. px = the pixel
        /// footprint (m); amount 0..1 thins the network out in patches.
        vec4 CxIceCracks(vec2 surf, vec2 deep, float px, float amount)
        {
            if (amount <= 0.0) return vec4(0.0);
            // the warp bends the plates' straight edges into a fracture's wander
            vec2 warp = (vec2(CxIceNoise(surf * 0.11), CxIceNoise(surf * 0.11 + vec2(0.37, 0.71))) - 0.5) * 0.7;
            float keep = smoothstep(0.9 - amount, 1.1 - amount, CxIceNoise(surf * 0.043 + 0.5) + 0.25);
            vec3 c = CxIceCells((surf + warp) / CX_ICE_PLATE_M);
            float dm = c.x * CX_ICE_PLATE_M;
            float hair = (1.0 - smoothstep(0.003, 0.003 + 1.5 * px, dm)) * keep;
            float dd = CxIceCells((deep + warp) / CX_ICE_PLATE_M).x * CX_ICE_PLATE_M;
            float sheet = max(1.0 - smoothstep(0.008, 0.03 + 2.0 * px, dd), 0.5 * (1.0 - smoothstep(0.01, 0.04 + 2.0 * px, dm))) * keep;
            // the crazing between plates, only near enough to resolve
            float fineFade = 1.0 - smoothstep(0.006, 0.02, px);
            if (fineFade > 0.0)
            {
                float fk = smoothstep(0.95 - amount, 1.15 - amount, CxIceNoise(surf * 0.17 + 0.2) + 0.2);
                float fd = CxIceCells((deep + warp * 0.5) / CX_ICE_FINE_M + 13.7).x * CX_ICE_FINE_M;
                sheet = max(sheet, (1.0 - smoothstep(0.003, 0.012 + 1.5 * px, fd)) * fk * fineFade * 0.6);
            }
            // a lip either side of the crack faces away from it, so the edge catches the sun
            vec2 tilt = -c.yz * (1.0 - smoothstep(0.0, 0.03 + px, dm)) * 0.3 * keep;
            return vec4(hair, sheet, tilt);
        }

        /// Small bubbles trapped at three depths under <surf>, read along <par> (metres sideways per metre down): 0..1.
        float CxIceBubbles(vec2 surf, vec2 par, float px)
        {
            const float cell = 0.06;
            float b = 0.0;
            for (int k = 0; k < 3; k++)
            {
                vec2 q = surf + par * (0.03 + 0.06 * float(k));
                vec2 g = floor(q / cell), h = CxIceHash2(g + float(k) * 41.0);
                // bubbles gather in streams, as gas rising from the bed is caught
                if (h.x > 0.3 * CxIceNoise(q * 0.21 + float(k) * 0.3)) continue;
                vec2 at = (g + 0.25 + 0.5 * CxIceHash2(g + 7.0 + float(k))) * cell;
                float r = 0.004 + 0.008 * h.y, d = length(q - at);
                float disc = 1.0 - smoothstep(r - px, r + px, d);
                b += disc * (0.35 + 0.65 * smoothstep(0.3 * r, r, d)) * (1.0 - 0.25 * float(k)) * (1.0 - smoothstep(0.7 * r, 2.0 * r, px));
            }
            return min(b, 1.0);
        }

        /// The snow dusting the ice at <p>: amount 0..1, shore 1 at the bank to 0 out on the ice. Patchy, its patches drawn
        /// out along the area's wind.
        float CxIceSnow(vec2 p, float amount, float shore)
        {
            if (amount <= 0.0) return 0.0;
            float wl = length(uAreaWind.xy);
            vec2 dir = wl > 0.01 ? uAreaWind.xy / wl : vec2(0.707, 0.707);
            vec2 q = vec2(dot(p, dir) * mix(1.0, 0.3, min(wl, 1.0)), dot(p, vec2(-dir.y, dir.x)));
            float n = CxIceNoise(q * 0.09) * 0.65 + CxIceNoise(q * 0.5 + 0.3) * 0.35 + shore * 0.35 - 0.15;
            float t = 1.0 - amount;
            return smoothstep(t - 0.12, t + 0.12, n) * sqrt(amount);
        }

        /// How deep a footprint is pressed at <p> (0..1): the footprint field where this stage carries it, else none.
        float CxIcePrint(vec2 p)
        {
        #ifdef CX_WX_TRACK
            return CxTrack(p).x;
        #else
            return 0.0;
        #endif
        }

        /// Solid ice's own colour before light: the body, its fracture sheets and its bubbles. thick 0..1 deepens the blue.
        vec3 CxIceBody(vec2 p, vec4 cr, float bubbles, float thick)
        {
            vec3 body = mix(CX_ICE_CLOUD, CX_ICE_CLEAR, thick * (0.4 + 0.3 * CxIceNoise(p * 0.05)));
            body = mix(body, CX_ICE_FRACTURE, max(cr.y * 0.75, bubbles * 0.6));
            // the hairline at the surface is a dark seam
            return body * (1.0 - 0.35 * cr.x);
        }

        """;

    /// <summary>Slot "ice", the owned water stage: frost at the shore first, then an ice front creeping out over the
    /// water's thickness, stilling the waves; ice has no foam and its edge is crusted, not faded. Near full freeze the
    /// ice turns solid: opaque, cracked, with bubbles in it, its own sheen in place of the water's reflection, and the
    /// lying snow dusted over it with the footprints the field carries.</summary>
    internal const string Water = """
        #include "cx_plug_params.glsl"
        float CxIceNoise(vec2 p) { return texture(uNoise, p).r; }

        """ + Solid + """
        // the ice front's reach into the water at full freeze (metres of thickness), the shore's frost crust
        const float CX_ICE_REACH = 4.0, CX_FROST_RIM = 0.3;
        // metres of water this fragment stands over, kept from CxPlugIceCover for the shading
        float cxIceDepth = 0.0;

        float CxIceAmount() { return uCapture != 0 ? 0.0 : CX_PLUG_ICE.x; }

        vec2 CxPlugIceCover(vec3 world, float depth)
        {
            cxIceDepth = depth;
            float a = CxIceAmount();
            if (a <= 0.0) return vec2(0.0);
            float reach = a * CX_ICE_REACH + (texture(uNoise, world.xy * 0.35).r - 0.5) * 0.6;
            float ice = a >= 0.98 ? 1.0 : 1.0 - smoothstep(reach - 0.25, reach, depth);
            float frost = (1.0 - smoothstep(0.0, CX_FROST_RIM, depth)) * min(a * 3.0, 1.0) + ice * (1.0 - ice) * 3.0;
            frost = clamp(frost * smoothstep(0.3, 0.7, texture(uNoise, world.xy * 2.1).r + 0.3), 0.0, 1.0);
            return vec2(ice, frost);
        }

        float CxPlugIceShore() { return 1.0 - min(CxIceAmount() * 3.0, 1.0); }

        /// Solid ice, lit: the water's light with the sun's shadow taken back out, on the ice's body, plus its sheen and
        /// the snow over it. Nothing of the bed or the reflection reaches it.
        vec3 CxIceSolidLit(vec3 light)
        {
            vec3 Nf = normalize(vNrm), V = normalize(uEyePos - vWorld);
            float px = CxWeatherImpactPx(vWorld, V);
            float ndl = clamp(dot(Nf, uAreaDir), 0.0, 1.0);
            float vis = CxSunShadow(vWorld, Nf, ndl, ndl);
            // the water's light is unshadowed (its sky reflection wants that); opaque ice takes the shadow
            vec3 lightSh = max(light - uAreaDiffuse * (ndl * (1.0 - vis)), vec3(0.0));
            vec2 par = -V.xy / max(V.z, 0.25) * CX_ICE_BEND;
            vec4 cr = CxIceCracks(vWorld.xy, vWorld.xy + par * CX_ICE_SHEET_M, px, CX_PLUG_ICE.z);
            float bubbles = vDepth < 25.0 ? CxIceBubbles(vWorld.xy, par, px) : 0.0;
            vec3 body = CxIceBody(vWorld.xy, cr, bubbles, smoothstep(0.2, 3.0, cxIceDepth));
            vec2 grain = (vec2(CxIceNoise(vWorld.xy * 0.9), CxIceNoise(vWorld.xy * 0.9 + 0.5)) - 0.5) * 0.04;
            vec3 Ni = normalize(Nf + vec3(cr.zw + grain, 0.0));
            float NdotV = max(dot(Ni, V), 0.0);
            float sun = clamp(dot(Ni, uAreaDir), 0.0, 1.0) * vis;
            vec3 sheen = uAreaDiffuse * (sun * CxSpecLobe(Ni, V, uAreaDir, CX_ICE_ROUGH, CX_ICE_F0) * CxSpecBase(NdotV, CX_ICE_ROUGH))
                       + uAreaAmbient * (0.5 * mix(CX_ICE_F0, 1.0, CxFresnel(NdotV)));
            vec3 col = body * lightSh + sheen;
            // snow lies thicker in the shallows by the bank; a footprint scuffs it off the ice
            float snow = CxIceSnow(vWorld.xy, CX_PLUG_ICE.y * CX_PLUG_ICE.w * CxIceSolid(CxIceAmount()),
                                   1.0 - smoothstep(0.3, 2.5, cxIceDepth));
            snow *= 1.0 - 0.9 * CxIcePrint(vWorld.xy);
            return CxLitFloor(mix(col, CX_ICE_SNOW * lightSh, snow));
        }

        // forming ice: pale, faintly clouded, the bed half seen through it and a dull sheen; solid ice over that near full
        // freeze; frost is matte white over both
        vec3 CxPlugIceShade(vec3 lit, vec2 cover, vec3 refr, vec3 refl, float fresnel, vec3 shaded, vec3 light)
        {
            vec3 iceCol = mix(refr * 0.6, CX_ICE * light, 0.65) + refl * (fresnel * 0.3) + shaded * 0.2;
            lit = mix(lit, CxLitFloor(iceCol), cover.x);
            float solid = CxIceSolid(CxIceAmount()) * cover.x;
            if (solid > 0.0) lit = mix(lit, CxIceSolidLit(light), solid);
            return mix(lit, CX_FROST * light, cover.y * 0.85);
        }

        """;

    /// <summary>Slot "icepaint", painted water in the lit stage: it has no depth to freeze in from its shore, so sheets
    /// grow in patches, frost on each sheet's growing edge, until the whole surface is iced over; near full freeze it
    /// turns solid as the owned water does, as far as an albedo, a normal and the film reach.</summary>
    internal const string Paint = """
        #include "cx_plug_params.glsl"
        float CxIceNoise(vec2 p) { return CxWxNoise(p * CX_WX_NOISE_TILE_M, 0.0).z; }

        """ + Solid + """
        float CxIcePaintAmount() { return uCapture != 0 ? 0.0 : CX_PLUG_ICE.x; }

        vec2 CxPlugIcePaintCover(vec3 world)
        {
            float a = CxIcePaintAmount();
            if (a <= 0.0) return vec2(0.0);
            float n = CxWxNoise(world.xy * 2.0, 0.0).z;
            float ice = a >= 0.98 ? 1.0 : smoothstep(n - 0.12, n + 0.12, a * 1.25 - 0.1);
            return vec2(ice, ice * (1.0 - ice) * 4.0);
        }

        // solid ice keeps a dull sheen: the film mostly goes and what is left is rough; a crack's lip tilts the normal
        void CxPlugIcePaintSurface(vec3 world, vec2 cover, inout vec3 N, inout float film, inout float filmRough)
        {
            float solid = CxIceSolid(CxIcePaintAmount()) * cover.x;
            if (solid <= 0.0) return;
            vec3 V = normalize(uEyePos - world);
            vec4 cr = CxIceCracks(world.xy, world.xy, CxWeatherImpactPx(world, V), CX_PLUG_ICE.z);
            N = normalize(N + vec3(cr.zw * solid, 0.0));
            film *= 1.0 - 0.85 * solid;
            filmRough = mix(filmRough, CX_ICE_ROUGH, solid);
        }

        vec3 CxPlugIcePaintAlbedo(vec3 albedo, vec3 bed, vec2 cover)
        {
            albedo = mix(albedo, mix(bed * 0.5 + 0.12, CX_ICE, 0.55), cover.x);
            float solid = CxIceSolid(CxIcePaintAmount()) * cover.x;
            if (solid > 0.0)
            {
                vec3 V = normalize(uEyePos - vWorld);
                float px = CxWeatherImpactPx(vWorld, V);
                vec2 par = -V.xy / max(V.z, 0.25) * CX_ICE_BEND;
                vec4 cr = CxIceCracks(vWorld.xy, vWorld.xy + par * CX_ICE_SHEET_M, px, CX_PLUG_ICE.z);
                float bubbles = vDepth < 25.0 ? CxIceBubbles(vWorld.xy, par, px) : 0.0;
                // painted water has no depth: a middling thickness
                vec3 body = CxIceBody(vWorld.xy, cr, bubbles, 0.5);
                float snow = CxIceSnow(vWorld.xy, CX_PLUG_ICE.y * CX_PLUG_ICE.w * CxIceSolid(CxIcePaintAmount()), 0.0);
                snow *= 1.0 - 0.9 * CxIcePrint(vWorld.xy);
                albedo = mix(albedo, mix(body, CX_ICE_SNOW, snow), solid);
            }
            return mix(albedo, CX_FROST, cover.y * 0.8);
        }

        """;
}
