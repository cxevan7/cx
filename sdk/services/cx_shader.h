/* cx.shader (version 1): plugin GLSL spliced into CX's shaders, and parameters it reads.
 *
 *   const CxShaderService* sh = host->service(self, "cx.shader", 1);
 *
 * A slot is a library CX's shaders include where plugin code may go: cx_plug_<slot>.glsl. Each ships a default
 * that does nothing (its functions return their input). splice() replaces that default with the plugin's text, which
 * must define the same functions. One plugin per slot. The slots and their function signatures are listed in
 * docs/spec/plugins.md.
 *
 * Parameters: param("snowdepth") reserves one vec4 and returns its index; the plugin's GLSL reads it as
 * CX_PLUG_SNOWDEPTH after #include "cx_plug_params.glsl". set_param() updates it, any time, cheaply (no allocation).
 * The values reach the GPU in the CxPass block (uCxPlug[16]), so every stage that binds it reads them: lit, water,
 * grass, particles, weather, sky, fog, deferred and the lightmap bake. The post chain and the GUI cannot.
 * Register (splice, param) only inside cx_plugin_init.
 */
#ifndef CX_SHADER_H
#define CX_SHADER_H
#include "../cx_plugin.h"

typedef struct CxShaderService
{
    uint32_t version, size;
    int32_t (*splice)(CxPlugin self, const char* slot, const char* glsl);
    int32_t (*param)(CxPlugin self, const char* name);
    void (*set_param)(int32_t index, float x, float y, float z, float w);
} CxShaderService;

#endif
