/*
 * gpu2test.c -- tests (and shows) trace_gpu.h version 2: mipmaps, anisotropic samplers, indirect draws, several colour
 * targets, depth-only pipelines, viewports, mip uploads, pass timings and the present that doesn't wait.
 *
 * Build (WSL/Linux, wasi-sdk): make -C trace/example gpu2test.wasm
 * Run headless:               trace/bin/gamesandbox_probe.exe gamesandbox.exe gpu2test.wasm -seconds 4 -shot g2.bmp
 *
 * Needs a version 2 host (gpu2=1): it imports the new calls, so an older TERMinator won't start it. At start it
 * draws each feature into a small texture, reads the result back with a compute shader and checks it, then logs and
 * tells the door "gpu2test: <check>=ok|FAIL ...". After that it draws a floor in perspective with a mipmapped,
 * anisotropic checkerboard every tick (240 a second, the most the host gives) and reports the frame rate and the GPU
 * time of that pass once a second.
 */

#include <stdint.h>
#include <string.h>
#include <stdio.h>
#include <math.h>

#include "trace_api.h"
#include "trace_gpu.h"

/* The drawing: a triangle over the target, the tests' triangles, the floor */
static const char RENDER_WGSL[] =
    "struct VO { @builtin(position) p : vec4f, @location(0) uv : vec2f };\n"
    "@vertex fn vs_full(@builtin(vertex_index) i : u32) -> VO {\n"
    "    let q = vec2f(f32((i << 1u) & 2u), f32(i & 2u));\n"
    "    var o : VO; o.p = vec4f(q * 2.0 - 1.0, 0.0, 1.0); o.uv = vec2f(q.x, 1.0 - q.y); return o;\n"
    "}\n"
    "@vertex fn vs_tri(@builtin(vertex_index) i : u32) -> @builtin(position) vec4f {\n"
    "    let q = vec2f(f32((i << 1u) & 2u), f32(i & 2u));\n"
    "    return vec4f(q * 2.0 - 1.0, 0.5, 1.0);\n"
    "}\n"
    "struct MO { @location(0) a : vec4f, @location(1) b : vec4f };\n"
    "@fragment fn fs_mrt() -> MO { var o : MO; o.a = vec4f(1.0, 0.0, 0.0, 1.0); o.b = vec4f(0.25, 0.5, 0.75, 1.0); return o; }\n"
    "@fragment fn fs_green() -> @location(0) vec4f { return vec4f(0.0, 1.0, 0.0, 1.0); }\n"
    "struct U { t : f32, aspect : f32, heavy : f32, pad : f32 };\n"
    "@group(0) @binding(0) var<uniform> u : U;\n"
    "@group(0) @binding(1) var tex : texture_2d<f32>;\n"
    "@group(0) @binding(2) var smp : sampler;\n"
    "@fragment fn fs_floor(v : VO) -> @location(0) vec4f {\n"
    "    let y = v.uv.y - 0.55;\n"
    "    let d = 0.25 / max(y, 0.001);\n"
    "    let uv = vec2f((v.uv.x - 0.5) * u.aspect * d, d + u.t);\n"
    "    let c = textureSample(tex, smp, uv * 2.0);\n"
    "    let floor_c = vec4f(c.rgb * exp(-d * 0.05), 1.0);\n"
    "    return select(floor_c, vec4f(0.05, 0.08, 0.16, 1.0), y <= 0.0);\n"
    "}\n";

/* The checks: everything read back at once */
static const char CHECK_WGSL[] =
    "@group(0) @binding(0) var<storage, read_write> outv : array<vec4f, 9>;\n"
    "@group(0) @binding(1) var mip_tex : texture_2d<f32>;\n"
    "@group(0) @binding(2) var mrt_b : texture_2d<f32>;\n"
    "@group(0) @binding(3) var ind_tex : texture_2d<f32>;\n"
    "@group(0) @binding(4) var depth_tex : texture_depth_2d;\n"
    "@group(0) @binding(5) var vp_tex : texture_2d<f32>;\n"
    "@group(0) @binding(6) var own_mip : texture_2d<f32>;\n"
    "@group(0) @binding(7) var mrt_a : texture_2d<f32>;\n"
    "@group(0) @binding(8) var bnd_tex : texture_2d<f32>;\n"
    "@compute @workgroup_size(1) fn check() {\n"
    "    outv[0] = textureLoad(mip_tex, vec2i(0, 0), 8);\n"
    "    outv[1] = textureLoad(mip_tex, vec2i(0, 0), 0);\n"
    "    outv[2] = textureLoad(mrt_b, vec2i(32, 32), 0);\n"
    "    outv[3] = textureLoad(ind_tex, vec2i(32, 32), 0);\n"
    "    outv[4] = vec4f(textureLoad(depth_tex, vec2i(32, 32), 0));\n"
    "    outv[5] = vec4f(textureLoad(vp_tex, vec2i(16, 32), 0).rgb, textureLoad(vp_tex, vec2i(48, 32), 0).g);\n"
    "    outv[6] = textureLoad(own_mip, vec2i(1, 1), 1);\n"
    "    outv[7] = textureLoad(mrt_a, vec2i(32, 32), 0);\n"
    "    outv[8] = textureLoad(bnd_tex, vec2i(32, 32), 0);\n"
    "}\n";

/* 16-bit floats (TRACE_GPU_FEATURE_SHADER_F16 only): 1.5 * 2.25 + 0.125 = 3.5, exact in f16 */
static const char F16_WGSL[] =
    "enable f16;\n"
    "@group(0) @binding(0) var<storage, read_write> o : array<f32, 4>;\n"
    "@compute @workgroup_size(1) fn half() {\n"
    "    let a = f16(1.5); let b = f16(2.25);\n"
    "    o[0] = f32(a * b + f16(0.125));\n"
    "}\n";

/* Writes the indirect draws' arguments: one triangle, then an empty draw */
static const char ARGS_WGSL[] =
    "@group(0) @binding(0) var<storage, read_write> args : array<u32, 8>;\n"
    "@compute @workgroup_size(1) fn make_args() {\n"
    "    args[0] = 3u; args[1] = 1u; args[2] = 0u; args[3] = 0u;\n"
    "    args[4] = 0u; args[5] = 0u; args[6] = 0u; args[7] = 0u;\n"
    "}\n";

static int32_t g_width = 1280, g_height = 720;
static int     g_ready;
static int32_t g_features;
static int32_t g_floor_pipe, g_floor_bind, g_uniforms, g_floor_bundle;
static int32_t g_frames, g_last_report, g_start;
static char    g_result[400];

static void log_line(const char *text)
{
    trace_log(text, (int32_t)strlen(text));
}

static void log_gpu_error(const char *what)
{
    char message[256], line[320];
    int32_t n = trace_gpu_error(message, (int32_t)sizeof(message) - 1);
    message[n > 0 ? n : 0] = '\0';
    snprintf(line, sizeof(line), "gpu2test: %s -- %s", what, message);
    log_line(line);
}

static int near(float a, float b)
{
    return fabsf(a - b) < 0.02f;
}

static int32_t pipeline_for(int32_t shader, const char *vs, const char *fs, const int32_t *formats, int32_t count,
                            int depth)
{
    trace_gpu_pipeline_t desc;
    memset(&desc, 0, sizeof(desc));
    desc.topology = TRACE_GPU_TRIANGLES;
    if (depth) {
        desc.depth_test = TRACE_GPU_DEPTH_LESS;
        desc.depth_write = 1;
    }
    return trace_gpu_render_pipeline_targets(shader, vs, fs, &desc, formats, count);
}

static void add_result(const char *name, int ok)
{
    size_t n = strlen(g_result);
    snprintf(g_result + n, sizeof(g_result) - n, " %s=%s", name, ok ? "ok" : "FAIL");
}

static void run_checks(int32_t render, int32_t check_shader, int32_t args_shader)
{
    static uint32_t checker[256 * 256];
    static const int32_t RGBA[2] = { TRACE_GPU_RGBA8, TRACE_GPU_RGBA8 };
    float back[9][4];
    int32_t mip_tex, mrt_a, mrt_b, ind_tex, depth_tex, vp_tex, own_mip, out, args, bnd_tex, bundle;
    int32_t p_mrt, p_green, p_depth, p_check, p_args, b_check, b_args;
    int32_t targets[2];
    uint32_t own[4];

    /* a 1-texel red/blue checkerboard: its 1 x 1 level is purple */
    for (int y = 0; y < 256; y++)
        for (int x = 0; x < 256; x++)
            checker[y * 256 + x] = ((x + y) & 1) ? 0xFF0000FFu : 0xFFFF0000u;
    mip_tex = trace_gpu_texture_mips(256, 256, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE, 0);
    trace_gpu_texture_write(mip_tex, 0, 0, 256, 256, checker, 0);
    trace_gpu_generate_mips(mip_tex);

    /* a level written by hand */
    own_mip = trace_gpu_texture_mips(4, 4, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE, 0);
    for (int i = 0; i < 4; i++)
        own[i] = 0xFF1E140Au;   /* r 10, g 20, b 30 */
    trace_gpu_texture_write_mip(own_mip, 1, 0, 0, 2, 2, own, 0);

    mrt_a = trace_gpu_texture(64, 64, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE | TRACE_GPU_RENDER);
    mrt_b = trace_gpu_texture(64, 64, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE | TRACE_GPU_RENDER);
    ind_tex = trace_gpu_texture(64, 64, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE | TRACE_GPU_RENDER);
    vp_tex = trace_gpu_texture(64, 64, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE | TRACE_GPU_RENDER);
    depth_tex = trace_gpu_texture(64, 64, TRACE_GPU_DEPTH32, TRACE_GPU_SAMPLE);
    bnd_tex = trace_gpu_texture(64, 64, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE | TRACE_GPU_RENDER);
    out = trace_gpu_buffer(9 * 16, TRACE_GPU_STORAGE);
    args = trace_gpu_buffer(32, TRACE_GPU_STORAGE | TRACE_GPU_INDIRECT);

    p_mrt = pipeline_for(render, "vs_tri", "fs_mrt", RGBA, 2, 0);
    p_green = pipeline_for(render, "vs_tri", "fs_green", RGBA, 1, 0);
    p_depth = pipeline_for(render, "vs_tri", "", NULL, 0, 1);
    p_check = trace_gpu_compute_pipeline(check_shader, "check");
    p_args = trace_gpu_compute_pipeline(args_shader, "make_args");
    if (!mip_tex || !own_mip || !mrt_a || !mrt_b || !ind_tex || !vp_tex || !depth_tex || !bnd_tex || !out || !args || !p_mrt
        || !p_green || !p_depth || !p_check || !p_args) {
        log_gpu_error("setting up the checks failed");
        add_result("setup", 0);
        return;
    }
    {
        trace_gpu_binding_t b[1] = { { 0, TRACE_GPU_BIND_BUFFER, args, 0, 0 } };
        b_args = trace_gpu_bind_group(p_args, 0, b, 1);
    }
    {
        trace_gpu_binding_t b[9] = {
            { 0, TRACE_GPU_BIND_BUFFER, out, 0, 0 }, { 1, TRACE_GPU_BIND_TEXTURE, mip_tex, 0, 0 },
            { 2, TRACE_GPU_BIND_TEXTURE, mrt_b, 0, 0 }, { 3, TRACE_GPU_BIND_TEXTURE, ind_tex, 0, 0 },
            { 4, TRACE_GPU_BIND_TEXTURE, depth_tex, 0, 0 }, { 5, TRACE_GPU_BIND_TEXTURE, vp_tex, 0, 0 },
            { 6, TRACE_GPU_BIND_TEXTURE, own_mip, 0, 0 }, { 7, TRACE_GPU_BIND_TEXTURE, mrt_a, 0, 0 },
            { 8, TRACE_GPU_BIND_TEXTURE, bnd_tex, 0, 0 },
        };
        b_check = trace_gpu_bind_group(p_check, 0, b, 9);
    }

    /* two targets at once */
    targets[0] = mrt_a;
    targets[1] = mrt_b;
    trace_gpu_pass_targets(targets, 2, 0, 0xFF000000u, TRACE_GPU_CLEAR);
    trace_gpu_pipeline(p_mrt);
    trace_gpu_draw(3, 1, 0, 0);
    trace_gpu_end();

    /* the arguments made on the GPU, then drawn from */
    trace_gpu_compute_pass();
    trace_gpu_pipeline(p_args);
    trace_gpu_bind(0, b_args);
    trace_gpu_dispatch(1, 1, 1);
    trace_gpu_end();
    trace_gpu_pass(ind_tex, 0, 0xFF000000u, TRACE_GPU_CLEAR);
    trace_gpu_pipeline(p_green);
    trace_gpu_draw_indirect(args, 0, 2, 0);
    trace_gpu_end();

    /* depth only */
    targets[0] = 0;
    trace_gpu_pass_targets(targets, 0, depth_tex, 0, TRACE_GPU_CLEAR_DEPTH);
    trace_gpu_pipeline(p_depth);
    trace_gpu_draw(3, 1, 0, 0);
    trace_gpu_end();

    /* the left half only */
    trace_gpu_pass(vp_tex, 0, 0xFF000000u, TRACE_GPU_CLEAR);
    trace_gpu_pipeline(p_green);
    trace_gpu_viewport(0, 0, 32, 64);
    trace_gpu_scissor(0, 0, 32, 64);
    trace_gpu_draw(3, 1, 0, 0);
    trace_gpu_end();

    /* a bundle: the green triangle recorded once, then replayed in a pass */
    trace_gpu_bundle_begin(RGBA, 1, 0);
    trace_gpu_pipeline(p_green);
    trace_gpu_draw(3, 1, 0, 0);
    bundle = trace_gpu_bundle_end();
    if (!bundle)
        log_gpu_error("the bundle wouldn't record");
    trace_gpu_pass(bnd_tex, 0, 0xFF000000u, TRACE_GPU_CLEAR);
    if (bundle)
        trace_gpu_bundle_run(bundle);
    trace_gpu_end();

    trace_gpu_compute_pass();
    trace_gpu_pipeline(p_check);
    trace_gpu_bind(0, b_check);
    trace_gpu_dispatch(1, 1, 1);
    trace_gpu_end();
    trace_gpu_submit();

    if (trace_gpu_buffer_read(out, 0, back, (int32_t)sizeof(back)) != (int32_t)sizeof(back)) {
        log_gpu_error("reading the checks back failed");
        add_result("readback", 0);
        return;
    }
    {
        char line[400];
        snprintf(line, sizeof(line),
                 "gpu2test: mip8 %.3f %.3f %.3f | mip0 %.3f %.3f %.3f | mrt %.3f %.3f %.3f / %.3f | ind %.3f %.3f | "
                 "depth %.3f | vp %.3f / %.3f | own %.3f %.3f %.3f",
                 back[0][0], back[0][1], back[0][2], back[1][0], back[1][1], back[1][2], back[2][0], back[2][1],
                 back[2][2], back[7][0], back[3][0], back[3][1], back[4][0], back[5][1], back[5][3], back[6][0],
                 back[6][1], back[6][2]);
        log_line(line);
    }
    add_result("mips", near(back[0][0], 0.5f) && near(back[0][1], 0.0f) && near(back[0][2], 0.5f)
                       && (near(back[1][0], 1.0f) || near(back[1][2], 1.0f)));
    add_result("targets", near(back[2][0], 0.25f) && near(back[2][1], 0.5f) && near(back[2][2], 0.75f)
                          && near(back[7][0], 1.0f));
    add_result("indirect", near(back[3][0], 0.0f) && near(back[3][1], 1.0f));
    add_result("depth_only", near(back[4][0], 0.5f));
    add_result("viewport", near(back[5][1], 1.0f) && near(back[5][3], 0.0f));
    add_result("write_mip", near(back[6][0], 10.0f / 255) && near(back[6][1], 20.0f / 255)
                            && near(back[6][2], 30.0f / 255));
    add_result("bundle", bundle != 0 && near(back[8][0], 0.0f) && near(back[8][1], 1.0f));

    /* 16-bit floats, where the card has them */
    if (g_features & TRACE_GPU_FEATURE_SHADER_F16) {
        int32_t sh = trace_gpu_shader(F16_WGSL, (int32_t)sizeof(F16_WGSL) - 1);
        int32_t ph = sh ? trace_gpu_compute_pipeline(sh, "half") : 0;
        int32_t ob = trace_gpu_buffer(16, TRACE_GPU_STORAGE);
        float h[4] = { 0, 0, 0, 0 };
        int32_t bh = 0;
        if (ph && ob) {
            trace_gpu_binding_t b[1] = { { 0, TRACE_GPU_BIND_BUFFER, ob, 0, 0 } };
            bh = trace_gpu_bind_group(ph, 0, b, 1);
        }
        if (bh) {
            trace_gpu_compute_pass();
            trace_gpu_pipeline(ph);
            trace_gpu_bind(0, bh);
            trace_gpu_dispatch(1, 1, 1);
            trace_gpu_end();
            trace_gpu_submit();
            trace_gpu_buffer_read(ob, 0, h, 16);
        } else
            log_gpu_error("the f16 shader wouldn't build");
        add_result("f16", bh && h[0] == 3.5f);
    } else {
        size_t n = strlen(g_result);
        snprintf(g_result + n, sizeof(g_result) - n, " f16=none");
    }
}

int32_t trace_init(void)
{
    int32_t render, check_shader, args_shader, floor_tex, sampler;
    char line[160];

    trace_set_tick(240);
    if (!trace_gpu_available()) {
        log_gpu_error("no GPU");
        return 0;
    }
    g_features = trace_gpu_features();
    snprintf(line, sizeof(line), "gpu2test: features 0x%x%s%s", (unsigned)g_features,
             (g_features & TRACE_GPU_FEATURE_TIMESTAMPS) ? " (timestamps)" : " (no timestamps)",
             (g_features & TRACE_GPU_FEATURE_FIRST_INSTANCE) ? " (first instance)" : "");
    if (g_features & TRACE_GPU_FEATURE_SHADER_F16)
        strcat(line, " (f16)");
    log_line(line);

    render = trace_gpu_shader(RENDER_WGSL, (int32_t)sizeof(RENDER_WGSL) - 1);
    check_shader = trace_gpu_shader(CHECK_WGSL, (int32_t)sizeof(CHECK_WGSL) - 1);
    args_shader = trace_gpu_shader(ARGS_WGSL, (int32_t)sizeof(ARGS_WGSL) - 1);
    if (!render || !check_shader || !args_shader) {
        log_gpu_error("a shader wouldn't compile");
        return 0;
    }
    strcpy(g_result, "gpu2test:");
    run_checks(render, check_shader, args_shader);
    log_line(g_result);

    /* the floor: a mipmapped checkerboard through a trilinear, 16x anisotropic sampler */
    {
        static uint32_t px[512 * 512];
        static const int32_t BGRA[1] = { TRACE_GPU_BGRA8 };
        for (int y = 0; y < 512; y++)
            for (int x = 0; x < 512; x++)
                px[y * 512 + x] = ((x / 32 + y / 32) & 1) ? 0xFF203040u : 0xFFE0C080u;
        floor_tex = trace_gpu_texture_mips(512, 512, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE, 0);
        trace_gpu_texture_write(floor_tex, 0, 0, 512, 512, px, 0);
        trace_gpu_generate_mips(floor_tex);
        sampler = trace_gpu_sampler_ex(TRACE_GPU_LINEAR, TRACE_GPU_REPEAT, TRACE_GPU_LINEAR, 16);
        g_uniforms = trace_gpu_buffer(16, TRACE_GPU_UNIFORM);
        g_floor_pipe = pipeline_for(render, "vs_full", "fs_floor", BGRA, 1, 0);
        {
            trace_gpu_binding_t b[3] = {
                { 0, TRACE_GPU_BIND_BUFFER, g_uniforms, 0, 0 }, { 1, TRACE_GPU_BIND_TEXTURE, floor_tex, 0, 0 },
                { 2, TRACE_GPU_BIND_SAMPLER, sampler, 0, 0 },
            };
            g_floor_bind = trace_gpu_bind_group(g_floor_pipe, 0, b, 3);
        }
        if (!floor_tex || !sampler || !g_floor_pipe || !g_floor_bind) {
            log_gpu_error("the floor wouldn't build");
            return 0;
        }
        /* drawn every frame from a bundle (the uniforms it reads change each frame: the bundle sees them) */
        trace_gpu_bundle_begin(BGRA, 1, 0);
        trace_gpu_pipeline(g_floor_pipe);
        trace_gpu_bind(0, g_floor_bind);
        trace_gpu_draw(3, 1, 0, 0);
        g_floor_bundle = trace_gpu_bundle_end();
        if (!g_floor_bundle)
            log_gpu_error("the floor bundle wouldn't record");
    }
    g_ready = 1;
    g_start = trace_time_ms();
    return 0;
}

void *trace_alloc(int32_t size)
{
    static char pool[8192];
    return size > 0 && size <= (int32_t)sizeof(pool) ? pool : 0;
}

void trace_free(void *ptr) { (void)ptr; }

void trace_on_resize(int32_t width, int32_t height)
{
    if (width > 0 && height > 0) {
        g_width = width;
        g_height = height;
    }
}

void trace_on_data(const char *data, int32_t length) { (void)data; (void)length; }
void trace_on_input(int32_t type, int32_t flags, int32_t a, int32_t b, int32_t c)
{
    (void)type; (void)flags; (void)a; (void)b; (void)c;
}

void trace_update(void)
{
    int32_t now = trace_time_ms(), screen;
    float u[4];

    if (!g_ready)
        return;
    screen = trace_gpu_screen(g_width, g_height);
    if (screen == 0)
        return;
    u[0] = (float)(now - g_start) / 4000.0f;
    u[1] = (float)g_width / (float)g_height;
    u[2] = u[3] = 0.0f;
    trace_gpu_buffer_write(g_uniforms, 0, u, (int32_t)sizeof(u));
    trace_gpu_time_pass(0);
    trace_gpu_pass(screen, 0, 0xFF000000u, TRACE_GPU_CLEAR);
    if (g_floor_bundle)
        trace_gpu_bundle_run(g_floor_bundle);
    else {
        trace_gpu_pipeline(g_floor_pipe);
        trace_gpu_bind(0, g_floor_bind);
        trace_gpu_draw(3, 1, 0, 0);
    }
    trace_gpu_end();
    /* the first one the old way, as a test; then straight into the window where the probe (-direct) offers one */
    trace_gpu_present(g_frames == 0 ? TRACE_GPU_PRESENT_NOW : TRACE_GPU_PRESENT_DIRECT);
    g_frames++;

    if (now - g_last_report >= 1000 && trace_send_room() >= 512) {
        float ms[1] = { -1.0f };
        char message[512];
        int n;
        trace_gpu_times(ms, 1);
        n = snprintf(message, sizeof(message), "%s | %dx%d %d frames, floor pass %.3f ms", g_result, g_width,
                     g_height, g_frames, ms[0]);
        trace_send(message, n);
        log_line(message);
        g_last_report = now;
    }
}
