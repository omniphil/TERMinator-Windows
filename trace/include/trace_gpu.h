/*
 * trace_gpu.h -- the graphics card, for a TRACE module. Part of the TRACE module API (see trace_api.h).
 *
 * A module draws on the player's own GPU. TERMinator runs the calls below on WebGPU (wgpu-native, the engine Firefox
 * uses), which checks every call and compiles every shader itself, so a module from a BBS can't reach the graphics
 * driver directly and a bad shader can't do more than fail. Shaders are WGSL, the same language a web page uses.
 *
 * Modules that don't call any of this pay nothing: the GPU is only started by the first trace_gpu_available().
 *
 *   1. Ask:      if (!trace_gpu_available()) -> draw on the CPU with trace_present() as before
 *   2. Build:    shaders, pipelines, buffers, textures (once)
 *   3. Each frame:
 *        int32_t screen = trace_gpu_screen(width, height);   // the picture, at the size you were resized to
 *        trace_gpu_pass(screen, depth, 0xFF000000, TRACE_GPU_CLEAR);
 *        trace_gpu_pipeline(p); trace_gpu_bind(0, group); trace_gpu_vertices(0, vbuf, 0);
 *        trace_gpu_draw(3, 1, 0, 0);
 *        trace_gpu_end();
 *        trace_gpu_present(0);                               // shows it, in place of trace_present()
 *
 * Every handle is an int32: 0 means it failed, and trace_gpu_error() says why. Handles are freed with
 * trace_gpu_release(), and everything goes when the module ends.
 *
 * Threads: the GPU calls are for one thread at a time. Do the drawing from the thread that calls trace_update().
 */

#ifndef TRACE_GPU_H
#define TRACE_GPU_H

#include <stdint.h>

#ifndef TRACE_IMPORT
#define TRACE_IMPORT(name) __attribute__((import_module("trace"), import_name(#name)))
#endif

/* Texture formats */
#define TRACE_GPU_RGBA8    0   /* 8 bits a channel, what a texture you upload usually is */
#define TRACE_GPU_BGRA8    1   /* the screen's own format */
#define TRACE_GPU_R8       2
#define TRACE_GPU_R32F     3
#define TRACE_GPU_RGBA16F  4
#define TRACE_GPU_RGBA32F  5
#define TRACE_GPU_DEPTH32  6   /* a depth buffer: pass it to trace_gpu_pass(). With TRACE_GPU_SAMPLE as well, a later
                                  pass can read it (WGSL texture_depth_2d, textureLoad: 0 near .. 1 far). Older hosts
                                  ignore that flag: binding it then fails, so test the bind group and fall back. */

/* What a texture is for (add them together) */
#define TRACE_GPU_SAMPLE   1   /* read in a shader */
#define TRACE_GPU_RENDER   2   /* drawn into (a render target) */
#define TRACE_GPU_STORE    4   /* written by a compute shader (a storage texture) */

/* What a buffer is for (add them together). Copying in and out is always allowed. */
#define TRACE_GPU_VERTEX   1
#define TRACE_GPU_INDEX    2
#define TRACE_GPU_UNIFORM  4
#define TRACE_GPU_STORAGE  8

/* Vertex attribute formats */
#define TRACE_GPU_F32      0
#define TRACE_GPU_F32X2    1
#define TRACE_GPU_F32X3    2
#define TRACE_GPU_F32X4    3
#define TRACE_GPU_U8X4N    4   /* four bytes, 0-255 read as 0-1 (a packed colour) */
#define TRACE_GPU_U32      5

/* How the vertices join up */
#define TRACE_GPU_TRIANGLES       0
#define TRACE_GPU_TRIANGLE_STRIP  1
#define TRACE_GPU_LINES           2
#define TRACE_GPU_POINTS          3

/* Blending */
#define TRACE_GPU_OPAQUE   0
#define TRACE_GPU_ALPHA    1
#define TRACE_GPU_ADD      2

/* Which side of a triangle to skip */
#define TRACE_GPU_CULL_NONE  0
#define TRACE_GPU_CULL_BACK  1
#define TRACE_GPU_CULL_FRONT 2

/* Depth test */
#define TRACE_GPU_DEPTH_OFF        0
#define TRACE_GPU_DEPTH_LESS       1
#define TRACE_GPU_DEPTH_LESS_EQUAL 2
#define TRACE_GPU_DEPTH_GREATER    3
#define TRACE_GPU_DEPTH_ALWAYS     4

/* Samplers */
#define TRACE_GPU_NEAREST  0
#define TRACE_GPU_LINEAR   1
#define TRACE_GPU_CLAMP    0
#define TRACE_GPU_REPEAT   1
#define TRACE_GPU_MIRROR   2

/* Index formats */
#define TRACE_GPU_U16      0
#define TRACE_GPU_INDEX32  1

/* What a bind group entry holds */
#define TRACE_GPU_BIND_BUFFER   0
#define TRACE_GPU_BIND_TEXTURE  1
#define TRACE_GPU_BIND_SAMPLER  2

/* trace_gpu_pass flags */
#define TRACE_GPU_CLEAR        1   /* clear the colour first (otherwise what's there is kept) */
#define TRACE_GPU_CLEAR_DEPTH  2

/* trace_gpu_present flags */
#define TRACE_GPU_ASPECT_4_3   1   /* show the picture at 4:3, like TRACE_PRESENT_ASPECT_4_3 */

#define TRACE_GPU_MAX_VERTEX_BUFFERS 4
#define TRACE_GPU_MAX_ATTRIBUTES     16

/* One vertex attribute: where it is in the vertex, and which @location it feeds in the shader. */
typedef struct {
    int32_t location;
    int32_t format;    /* TRACE_GPU_F32... */
    int32_t offset;    /* bytes from the start of the vertex */
    int32_t slot;      /* which vertex buffer it comes from */
} trace_gpu_attribute_t;

/* One vertex buffer slot. */
typedef struct {
    int32_t stride;      /* bytes from one vertex to the next */
    int32_t per_instance; /* 0: one per vertex, 1: one per instance */
} trace_gpu_vertex_buffer_t;

/* What a render pipeline draws like. Anything left 0 is the plain case: triangles, no culling, opaque, no depth. */
typedef struct {
    int32_t topology;        /* TRACE_GPU_TRIANGLES... */
    int32_t cull;            /* TRACE_GPU_CULL_* */
    int32_t blend;           /* TRACE_GPU_OPAQUE... */
    int32_t depth_test;      /* TRACE_GPU_DEPTH_* (needs a depth texture in the pass) */
    int32_t depth_write;
    int32_t target_format;   /* the format drawn into: TRACE_GPU_BGRA8 for the screen */
    int32_t vertex_buffer_count;
    int32_t attribute_count;
    const trace_gpu_vertex_buffer_t *vertex_buffers;
    const trace_gpu_attribute_t *attributes;
} trace_gpu_pipeline_t;

/* One thing a shader reads: a buffer, a texture or a sampler, at @binding in its @group. */
typedef struct {
    int32_t binding;
    int32_t kind;     /* TRACE_GPU_BIND_* */
    int32_t handle;   /* the buffer, texture or sampler */
    int32_t offset;   /* buffers: where it starts */
    int32_t size;     /* buffers: how much, or 0 for the rest of it */
} trace_gpu_binding_t;

/* ---- asking ---- */

/* 1 when this player has a GPU TRACE can use (the first call starts it, which takes a moment), else 0. */
TRACE_IMPORT(gpu_available) int32_t trace_gpu_available(void);

/* The last thing that went wrong (a shader that wouldn't compile, a call WebGPU refused), for logging. Returns the
 * length written. */
TRACE_IMPORT(gpu_error) int32_t trace_gpu_error(char *buffer, int32_t length);

/* ---- things to draw with ---- */

/* A buffer of size bytes: usage is TRACE_GPU_VERTEX and friends added together. */
TRACE_IMPORT(gpu_buffer) int32_t trace_gpu_buffer(int32_t size, int32_t usage);

/* Puts data into a buffer. */
TRACE_IMPORT(gpu_buffer_write) void trace_gpu_buffer_write(int32_t buffer, int32_t offset, const void *data, int32_t size);

/* Reads a buffer back (what a compute shader worked out). Waits for the GPU, so don't do it every frame if you can
 * help it. Returns the bytes read. */
TRACE_IMPORT(gpu_buffer_read) int32_t trace_gpu_buffer_read(int32_t buffer, int32_t offset, void *out, int32_t size);

/* A texture. usage is TRACE_GPU_SAMPLE and friends added together. */
TRACE_IMPORT(gpu_texture) int32_t trace_gpu_texture(int32_t width, int32_t height, int32_t format, int32_t usage);

/* Puts pixels into part of a texture. bytes_per_row is the source's stride (0 = width x the pixel size). */
TRACE_IMPORT(gpu_texture_write) void trace_gpu_texture_write(int32_t texture, int32_t x, int32_t y, int32_t width,
                                                             int32_t height, const void *data, int32_t bytes_per_row);

/* How a shader reads a texture: TRACE_GPU_NEAREST or LINEAR, and TRACE_GPU_CLAMP, REPEAT or MIRROR. */
TRACE_IMPORT(gpu_sampler) int32_t trace_gpu_sampler(int32_t filter, int32_t address);

/* Compiles WGSL. 0 when it won't compile, and trace_gpu_error() says what's wrong. */
TRACE_IMPORT(gpu_shader) int32_t trace_gpu_shader(const char *wgsl, int32_t length);

/* A render pipeline: one shader module with a vertex and a fragment entry point, and how to draw (desc). */
TRACE_IMPORT(gpu_render_pipeline) int32_t trace_gpu_render_pipeline(int32_t shader, const char *vertex_entry,
                                                                    const char *fragment_entry,
                                                                    const trace_gpu_pipeline_t *desc);

/* A compute pipeline: one shader module and its entry point. */
TRACE_IMPORT(gpu_compute_pipeline) int32_t trace_gpu_compute_pipeline(int32_t shader, const char *entry);

/* What a pipeline's shader reads, as one group (the @group(n) in the shader). */
TRACE_IMPORT(gpu_bind_group) int32_t trace_gpu_bind_group(int32_t pipeline, int32_t group,
                                                          const trace_gpu_binding_t *bindings, int32_t count);

/* Lets a handle go. */
TRACE_IMPORT(gpu_release) void trace_gpu_release(int32_t handle);

/* ---- the picture ---- */

/* The texture the player sees, at this size in device pixels (what trace_on_resize gave you, or smaller). Ask every
 * frame: it is made again when the size changes. 0 when the size is bigger than the frame buffer holds. */
TRACE_IMPORT(gpu_screen) int32_t trace_gpu_screen(int32_t width, int32_t height);

/* ---- drawing ---- */

/* Starts drawing into colour (a texture with TRACE_GPU_RENDER, usually the screen), with depth for the depth test
 * (0 for none). clear_colour is 0xAARRGGBB, used when flags has TRACE_GPU_CLEAR. */
TRACE_IMPORT(gpu_pass) void trace_gpu_pass(int32_t colour, int32_t depth, uint32_t clear_colour, int32_t flags);

/* Starts compute work instead (trace_gpu_pipeline, trace_gpu_bind, then trace_gpu_dispatch). */
TRACE_IMPORT(gpu_compute_pass) void trace_gpu_compute_pass(void);

TRACE_IMPORT(gpu_pipeline) void trace_gpu_pipeline(int32_t pipeline);
TRACE_IMPORT(gpu_bind) void trace_gpu_bind(int32_t group, int32_t bind_group);
TRACE_IMPORT(gpu_vertices) void trace_gpu_vertices(int32_t slot, int32_t buffer, int32_t offset);
TRACE_IMPORT(gpu_indices) void trace_gpu_indices(int32_t buffer, int32_t format, int32_t offset);
TRACE_IMPORT(gpu_draw) void trace_gpu_draw(int32_t vertex_count, int32_t instance_count, int32_t first_vertex,
                                           int32_t first_instance);
TRACE_IMPORT(gpu_draw_indexed) void trace_gpu_draw_indexed(int32_t index_count, int32_t instance_count,
                                                           int32_t first_index, int32_t base_vertex,
                                                           int32_t first_instance);
/* How many workgroups of the compute shader to run. */
TRACE_IMPORT(gpu_dispatch) void trace_gpu_dispatch(int32_t x, int32_t y, int32_t z);

/* Ends the pass started by trace_gpu_pass or trace_gpu_compute_pass. */
TRACE_IMPORT(gpu_end) void trace_gpu_end(void);

/* Sends the work to the GPU and shows the screen texture, in place of trace_present(). flags: TRACE_GPU_ASPECT_4_3. */
TRACE_IMPORT(gpu_present) void trace_gpu_present(int32_t flags);

/* Sends the work to the GPU without showing anything (compute on its own). */
TRACE_IMPORT(gpu_submit) void trace_gpu_submit(void);

/* ---------------------------------------------------------------------------------------------------------------
 * Version 2 (2026-11): mipmaps, better samplers, indirect draws, several colour targets, viewports, GPU timings,
 * 16-bit floats in shaders, render bundles.
 *
 * 🔑 A module that imports any of the calls below won't start on an older TERMinator, so a door only sends such a
 * module when the Query reply says gpu2=1 (and a gpu=1 module otherwise). Everything above this line is unchanged.
 * trace_gpu_features() then says what this player's card can do: test the bit before using an optional part.
 *
 * Also new in version 2, with nothing to import:
 *   - trace_gpu_present() no longer waits for the GPU. The picture is copied out of the card while the module gets
 *     on with the next frame, and shown when it's ready (a frame later). TRACE_GPU_PRESENT_NOW asks for the old way.
 *   - TRACE_GPU_INDIRECT, a buffer usage (an older host ignores it, so a module can't get that far there).
 * --------------------------------------------------------------------------------------------------------------- */

#define TRACE_GPU_INDIRECT       16  /* buffer usage: holds arguments for trace_gpu_draw_indirect */
#define TRACE_GPU_PRESENT_NOW     2  /* trace_gpu_present flag: wait for this frame and show it before returning (a
                                        screenshot, the last frame before quitting). Older hosts always do. */
#define TRACE_GPU_PRESENT_DIRECT  4  /* trace_gpu_present flag (1.1.6): an exclusive game would rather draw straight
                                        into TERMinator's window than have each frame copied out of the card and back
                                        (Windows, Linux on X11; macOS shows it through an IOSurface, fewer copies).
                                        Pass it on every present: until TERMinator has given a place, and whenever it
                                        can't (the layer hidden, another platform), frames go the usual way. Nothing
                                        TERMinator draws can cover such a picture, so only for a module that has the
                                        whole area to itself. */

/* trace_gpu_features() bits */
#define TRACE_GPU_FEATURE_DEPTH_SAMPLE    1   /* a DEPTH32 texture with TRACE_GPU_SAMPLE can be read by a later pass */
#define TRACE_GPU_FEATURE_MIPMAPS         2   /* trace_gpu_texture_mips, _write_mip, _generate_mips */
#define TRACE_GPU_FEATURE_ANISOTROPY      4   /* trace_gpu_sampler_ex with anisotropy above 1 */
#define TRACE_GPU_FEATURE_INDIRECT        8   /* trace_gpu_draw_indirect */
#define TRACE_GPU_FEATURE_FIRST_INSTANCE 16   /* indirect draws may use a first instance other than 0 */
#define TRACE_GPU_FEATURE_TARGETS        32   /* trace_gpu_pass_targets / _render_pipeline_targets (also depth only) */
#define TRACE_GPU_FEATURE_VIEWPORT       64   /* trace_gpu_viewport, trace_gpu_scissor */
#define TRACE_GPU_FEATURE_TIMESTAMPS    128   /* trace_gpu_time_pass / trace_gpu_times: this card can time passes */
#define TRACE_GPU_FEATURE_ASYNC_PRESENT 256   /* trace_gpu_present doesn't wait (see above) */
#define TRACE_GPU_FEATURE_SHADER_F16    512   /* shaders may use f16 (after `enable f16;` at the top of the WGSL):
                                                 16-bit floats, up to twice the speed on many integrated GPUs. Test
                                                 the bit and compile an f16 variant of the shader only then. */

#define TRACE_GPU_MAX_TARGETS   8   /* colour targets in one pass */
#define TRACE_GPU_TIME_SLOTS   32   /* passes that can be timed in one frame */

/* What this TERMinator and this player's card can do: TRACE_GPU_FEATURE_* added together (0: no GPU). */
TRACE_IMPORT(gpu_features) int32_t trace_gpu_features(void);

/* ---- mipmaps: the smaller copies a GPU reads for far surfaces, so a texture doesn't shimmer into noise ---- */

/* trace_gpu_texture with mip levels: levels 0 means the whole chain down to 1 x 1. A shader samples it as usual (the
 * sampler picks the level; see trace_gpu_sampler_ex). Drawing into it (TRACE_GPU_RENDER) draws into level 0. Not
 * for DEPTH32, and a storage texture (TRACE_GPU_STORE) keeps one level. */
TRACE_IMPORT(gpu_texture_mips) int32_t trace_gpu_texture_mips(int32_t width, int32_t height, int32_t format,
                                                              int32_t usage, int32_t levels);

/* trace_gpu_texture_write into one level (level 0 is the full size, each next one half as big, at least 1). For a
 * module that makes its own smaller copies (an atlas whose tiles mustn't bleed into each other, say). */
TRACE_IMPORT(gpu_texture_write_mip) void trace_gpu_texture_write_mip(int32_t texture, int32_t level, int32_t x,
                                                                     int32_t y, int32_t width, int32_t height,
                                                                     const void *data, int32_t bytes_per_row);

/* Makes every level from level 0, on the GPU (each texel the average of the four above it). RGBA8, BGRA8, R8 and
 * RGBA16F; the 32-bit float formats can't be averaged by the card this way, so write their levels yourself. Call it
 * outside a pass, after the writes or the drawing into level 0. */
TRACE_IMPORT(gpu_generate_mips) void trace_gpu_generate_mips(int32_t texture);

/* trace_gpu_sampler with the mip filter (TRACE_GPU_NEAREST: the nearest level, TRACE_GPU_LINEAR: blended between two,
 * i.e. trilinear) and anisotropy (1 = off, up to 16: sharp textures on surfaces seen at a slant, such as a road
 * ahead; it needs TRACE_GPU_LINEAR filtering, and is set to 1 otherwise). */
TRACE_IMPORT(gpu_sampler_ex) int32_t trace_gpu_sampler_ex(int32_t filter, int32_t address, int32_t mip_filter,
                                                          int32_t anisotropy);

/* ---- indirect draws: the GPU says what to draw (a compute shader culling instances, say), not the module ---- */

/* Draws count times, the arguments read from buffer (made with TRACE_GPU_INDIRECT, and TRACE_GPU_STORAGE for a
 * compute shader to write them) from offset (a multiple of 4). Each draw's arguments are u32s:
 *   indexed 0: vertex_count, instance_count, first_vertex, first_instance                       (16 bytes)
 *   indexed 1: index_count, instance_count, first_index, base_vertex (i32), first_instance      (20 bytes)
 * first_instance must be 0 unless TRACE_GPU_FEATURE_FIRST_INSTANCE. A draw whose counts are 0 draws nothing. */
TRACE_IMPORT(gpu_draw_indirect) void trace_gpu_draw_indirect(int32_t buffer, int32_t offset, int32_t count,
                                                             int32_t indexed);

/* ---- several colour targets in one pass (normals and motion beside the colour), or none (depth only) ---- */

/* trace_gpu_render_pipeline drawing into count targets of these formats (TRACE_GPU_RGBA8...; desc->target_format is
 * ignored), each blended as desc->blend says. The fragment entry point writes @location(0) to @location(count - 1).
 * count 0 draws depth only: fragment_entry "" for no fragment shader at all, or one that only discards (cut-out
 * leaves in a shadow map). */
TRACE_IMPORT(gpu_render_pipeline_targets) int32_t trace_gpu_render_pipeline_targets(int32_t shader,
                                                                                    const char *vertex_entry,
                                                                                    const char *fragment_entry,
                                                                                    const trace_gpu_pipeline_t *desc,
                                                                                    const int32_t *target_formats,
                                                                                    int32_t count);

/* trace_gpu_pass into count textures at once (0 to TRACE_GPU_MAX_TARGETS; 0 needs a depth texture). clear_colour and
 * the flags apply to all of them. Their sizes must match. */
TRACE_IMPORT(gpu_pass_targets) void trace_gpu_pass_targets(const int32_t *colours, int32_t count, int32_t depth,
                                                           uint32_t clear_colour, int32_t flags);

/* ---- drawing into part of the target (several shadow cascades in one texture, say). In a render pass; a new pass
 * starts with the whole target. ---- */
TRACE_IMPORT(gpu_viewport) void trace_gpu_viewport(int32_t x, int32_t y, int32_t width, int32_t height);
TRACE_IMPORT(gpu_scissor) void trace_gpu_scissor(int32_t x, int32_t y, int32_t width, int32_t height);

/* ---- timing passes on the GPU (TRACE_GPU_FEATURE_TIMESTAMPS: most cards, not every one) ---- */

/* Times the next pass started (render or compute) into slot (0 .. TRACE_GPU_TIME_SLOTS - 1). Does nothing on a card
 * without timestamps. */
TRACE_IMPORT(gpu_time_pass) void trace_gpu_time_pass(int32_t slot);

/* How long each slot's pass took on the GPU, in milliseconds, in the latest frame shown (so a frame or two behind):
 * out[i] for slot i, -1 where nothing was timed. Returns how many it wrote (up to count), 0 without timestamps. */
TRACE_IMPORT(gpu_times) int32_t trace_gpu_times(float *out_ms, int32_t count);

/* ---- render bundles: draws recorded once and replayed in a pass with one call (what doesn't change from frame to
 * frame: terrain, buildings), which saves the CPU work of issuing each draw every frame ---- */

/* Starts recording a bundle for passes into count colour targets of these formats (TRACE_GPU_RGBA8...; 0 to 8, as
 * trace_gpu_pass_targets) and a TRACE_GPU_DEPTH32 depth texture if depth is 1. Until trace_gpu_bundle_end, the draw
 * calls (trace_gpu_pipeline, _bind, _vertices, _indices, _draw, _draw_indexed, _draw_indirect) are recorded into it
 * instead of the pass. The pipelines used must draw into the same formats. A bundle keeps the buffers and bind
 * groups it uses: write new data into them and the bundle draws that. */
TRACE_IMPORT(gpu_bundle_begin) void trace_gpu_bundle_begin(const int32_t *target_formats, int32_t count,
                                                           int32_t depth);

/* Ends the recording: the bundle (release it with trace_gpu_release), or 0 (trace_gpu_error says why). */
TRACE_IMPORT(gpu_bundle_end) int32_t trace_gpu_bundle_end(void);

/* Replays a bundle in the current render pass, whose targets must match the ones it was recorded for. Afterwards the
 * pass has no pipeline, bind groups or buffers set: set them again before drawing more yourself. */
TRACE_IMPORT(gpu_bundle_run) void trace_gpu_bundle_run(int32_t bundle);

#endif /* TRACE_GPU_H */
