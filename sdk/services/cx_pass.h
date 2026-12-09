/* cx.pass (version 1): a Vulkan pass of the plugin's own, drawn into the scene at a named point of the frame.
 *
 *   const CxPassService* ps = host->service(self, "cx.pass", 1);
 *
 * declare() (init only) names the pass, its insertion point, its program as GLSL text and what of the scene it reads.
 * The text is compiled by CX as its own world stages are: CX libraries are #included by name ("cx_wx_lib.glsl",
 * "cx_pass.glsl", ...), and the program is translated for Vulkan with CX's sampler units. A program that does not
 * build is said once in cx.log and the pass sits the session out.
 *
 * Each frame, at its point, CX calls record(user, rec). Inside it (and only there) the plugin may set its uniforms
 * and issue draws: set(rec, i, x, y, z, w) stages vec4 uniform i (the i-th name in desc->uniforms) for the draws that
 * follow, and draw(rec, n) draws n vertices with no vertex input (a stage builds its geometry from gl_VertexIndex).
 * A record that issues no draw costs nothing more. record runs on the render thread: it must not block and should
 * not allocate. image() hands CX the pass's one data image: CX copies the texels when gen differs from the image it
 * holds and sends them to the device at the next draw, so the plugin may call it every frame with an unchanged gen.
 *
 * Insertion points:
 *   after.deferred_lights  after the deferred lights, the sky fog and the coverage layer, ahead of the grass: the
 *                          pass draws into the lit scene colour (RGBA16F) testing and writing the scene depth.
 *
 * Limits of version 1: one pass per plugin per point; triangles, no culling, no blending; up to 16 vec4 uniforms
 * and one 2D data image (on its own sampler, linear, clamped); no G-buffer or normals as sampled inputs.
 */
#ifndef CX_PASS_H
#define CX_PASS_H
#include "../cx_plugin.h"

/* CxPassDesc.inputs */
#define CX_PASS_LIT 0x1 /* CX's lit world terms (camera, sun and shadows, sky, fog, weather, cover, footprint field) and,
                           while lighting is on, the cluster light SSBOs, as CX's own lit stages read them */

/* image() formats */
#define CX_PASS_R32F 1
#define CX_PASS_RG32F 2
#define CX_PASS_RGBA32F 3

/* What record() is handed: the pass and the frame it draws in. */
typedef struct CxPassRec
{
    int32_t pass;           /* the id declare() returned */
    int32_t lit;            /* 1 when the scene is lit this frame (the cluster SSBOs are bound) */
    int32_t width, height;  /* the scene target, pixels */
    float near_z, far_z;    /* the frame's clip planes */
} CxPassRec;

typedef void (*CxPassRecordFn)(void* user, CxPassRec* rec);

typedef struct CxPassDesc
{
    uint32_t size;              /* sizeof(CxPassDesc) */
    const char* name;           /* 1-24 lowercase letters, digits and underscores: the pass's label */
    const char* point;          /* an insertion point above */
    const char* vs;             /* vertex stage GLSL, #version line first */
    const char* fs;             /* fragment stage GLSL */
    int32_t inputs;             /* CX_PASS_* */
    const char* image_sampler;  /* the sampler2D name the stages read the data image through, or NULL */
    const char* const* uniforms;/* vec4 uniform names the plugin sets, index = set()'s i */
    int32_t uniform_count;      /* 0..16 */
    CxPassRecordFn record;
    void* user;
} CxPassDesc;

typedef struct CxPassService
{
    uint32_t version, size;
    /* The pass's id, or negative: -1 bad desc, -2 unknown point, -3 a pass of this plugin already there, -5 after init. */
    int32_t (*declare)(CxPlugin self, const CxPassDesc* desc);
    /* w x h texels of format at texels (tightly packed rows), copied when gen differs from the image CX holds. */
    void (*image)(int32_t pass, int32_t w, int32_t h, int32_t format, const void* texels, int64_t gen);
    void (*set)(CxPassRec* rec, int32_t uniform, float x, float y, float z, float w);
    /* 0 when drawn; negative when outside record, the program is not built, or the frame's uniform room is full. */
    int32_t (*draw)(CxPassRec* rec, int32_t vertices);
} CxPassService;

#endif
