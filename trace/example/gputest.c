/*
 * gputest.c -- a TRACE module that draws on the player's graphics card, as a test and as an example of trace_gpu.h.
 *
 * Build (WSL/Linux, wasi-sdk): make -C trace/example gputest.wasm
 * Run headless:               trace/bin/gamesandbox_probe.exe gamesandbox.exe gputest.wasm -seconds 3 -shot gpu.bmp
 *
 * What it does:
 *   - a spinning triangle with a checkered texture, drawn on the GPU into the screen texture   (render)
 *   - a compute shader that squares 1024 numbers; the answers are read back and checked        (compute)
 *   - tells the door the frame rate and whether the compute answers were right
 *   - no GPU (or an old TERMinator without one): falls back to filling the picture on the CPU, so a door can send
 *     one module to everyone
 */

#include <stdint.h>
#include <string.h>
#include <stdio.h>
#include <math.h>

#include "trace_api.h"
#include "trace_gpu.h"

#define FALLBACK_W 320
#define FALLBACK_H 200

static const char WGSL[] =
    "struct Uniforms { angle : f32, aspect : f32 };\n"
    "@group(0) @binding(0) var<uniform> u : Uniforms;\n"
    "@group(0) @binding(1) var tex : texture_2d<f32>;\n"
    "@group(0) @binding(2) var samp : sampler;\n"
    "struct VertexOut { @builtin(position) position : vec4f, @location(0) uv : vec2f };\n"
    "@vertex fn vs(@location(0) pos : vec2f, @location(1) uv : vec2f) -> VertexOut {\n"
    "    let c = cos(u.angle); let s = sin(u.angle);\n"
    "    let p = vec2f(pos.x * c - pos.y * s, pos.x * s + pos.y * c);\n"
    "    var out : VertexOut;\n"
    "    out.position = vec4f(p.x / u.aspect, p.y, 0.0, 1.0);\n"
    "    out.uv = uv;\n"
    "    return out;\n"
    "}\n"
    "@fragment fn fs(in : VertexOut) -> @location(0) vec4f {\n"
    "    return textureSample(tex, samp, in.uv);\n"
    "}\n"
    "@group(0) @binding(0) var<storage, read_write> numbers : array<f32>;\n"
    "@compute @workgroup_size(64) fn square(@builtin(global_invocation_id) id : vec3u) {\n"
    "    numbers[id.x] = numbers[id.x] * numbers[id.x];\n"
    "}\n";

/* x, y, u, v */
static const float TRIANGLE[] = {
    0.0f,  0.8f, 0.5f, 0.0f,
   -0.8f, -0.6f, 0.0f, 1.0f,
    0.8f, -0.6f, 1.0f, 1.0f,
};

#define COMPUTE_COUNT 1024

static int32_t g_shader, g_pipeline, g_vertices, g_uniforms, g_texture, g_sampler, g_bind;
static int32_t g_width = 640, g_height = 400;
static int     g_gpu;              /* 1 = drawing on the GPU */
static int     g_compute_ok = -1;  /* -1 not tried, 1 right, 0 wrong */
static int32_t g_frames, g_last_report;
static uint32_t g_fallback[FALLBACK_W * FALLBACK_H];

static void log_line(const char *text)
{
    trace_log(text, (int32_t)strlen(text));
}

static void log_gpu_error(const char *what)
{
    char message[256], line[320];
    int32_t n = trace_gpu_error(message, (int32_t)sizeof(message) - 1);
    message[n > 0 ? n : 0] = '\0';
    snprintf(line, sizeof(line), "gputest: %s -- %s", what, message);
    log_line(line);
}

/* One RGBA8 pixel: the bytes go red, green, blue, alpha (not the 0xAARRGGBB a CPU frame uses). */
static uint32_t rgba(uint32_t r, uint32_t g, uint32_t b)
{
    return r | g << 8 | b << 16 | 0xFF000000u;
}

/* The checkered texture the triangle wears. */
static void make_texture(void)
{
    static uint32_t pixels[64 * 64];
    for (int y = 0; y < 64; y++)
        for (int x = 0; x < 64; x++)
            pixels[y * 64 + x] = ((x / 8 + y / 8) & 1) ? rgba(0x22, 0x66, 0xFF) : rgba(0xFF, 0xCC, 0x22);
    g_texture = trace_gpu_texture(64, 64, TRACE_GPU_RGBA8, TRACE_GPU_SAMPLE);
    trace_gpu_texture_write(g_texture, 0, 0, 64, 64, pixels, 64 * 4);
    g_sampler = trace_gpu_sampler(TRACE_GPU_NEAREST, TRACE_GPU_CLAMP);
}

/* Squares some numbers on the GPU and checks the answers: proves compute shaders and reading back both work. */
static void run_compute(void)
{
    float numbers[COMPUTE_COUNT], back[COMPUTE_COUNT];
    int32_t buffer, pipeline, bind;

    for (int i = 0; i < COMPUTE_COUNT; i++)
        numbers[i] = (float)i;
    buffer = trace_gpu_buffer(sizeof(numbers), TRACE_GPU_STORAGE);
    pipeline = trace_gpu_compute_pipeline(g_shader, "square");
    if (buffer == 0 || pipeline == 0) {
        log_gpu_error("compute setup failed");
        g_compute_ok = 0;
        return;
    }
    trace_gpu_buffer_write(buffer, 0, numbers, (int32_t)sizeof(numbers));
    {
        trace_gpu_binding_t bindings[1] = { { 0, TRACE_GPU_BIND_BUFFER, buffer, 0, 0 } };
        bind = trace_gpu_bind_group(pipeline, 0, bindings, 1);
    }
    trace_gpu_compute_pass();
    trace_gpu_pipeline(pipeline);
    trace_gpu_bind(0, bind);
    trace_gpu_dispatch(COMPUTE_COUNT / 64, 1, 1);
    trace_gpu_end();
    trace_gpu_submit();

    g_compute_ok = trace_gpu_buffer_read(buffer, 0, back, (int32_t)sizeof(back)) == (int32_t)sizeof(back);
    for (int i = 0; g_compute_ok && i < COMPUTE_COUNT; i++)
        if (back[i] != (float)i * (float)i)
            g_compute_ok = 0;
    if (!g_compute_ok)
        log_gpu_error("the compute shader's answers were wrong");
    trace_gpu_release(bind);
    trace_gpu_release(pipeline);
    trace_gpu_release(buffer);
}

int32_t trace_init(void)
{
    trace_set_tick(60);
    if (!trace_gpu_available()) {
        log_gpu_error("no GPU, drawing on the CPU instead");
        return 0;
    }

    g_shader = trace_gpu_shader(WGSL, (int32_t)sizeof(WGSL) - 1);
    if (g_shader == 0) {
        log_gpu_error("the shader wouldn't compile");
        return 0;
    }
    {
        trace_gpu_vertex_buffer_t buffers[1] = { { 4 * (int32_t)sizeof(float), 0 } };
        trace_gpu_attribute_t attributes[2] = {
            { 0, TRACE_GPU_F32X2, 0, 0 },                      /* position */
            { 1, TRACE_GPU_F32X2, 2 * (int32_t)sizeof(float), 0 },  /* texture coordinates */
        };
        trace_gpu_pipeline_t desc;
        memset(&desc, 0, sizeof(desc));
        desc.topology = TRACE_GPU_TRIANGLES;
        desc.target_format = TRACE_GPU_BGRA8;   /* the screen */
        desc.vertex_buffer_count = 1;
        desc.attribute_count = 2;
        desc.vertex_buffers = buffers;
        desc.attributes = attributes;
        g_pipeline = trace_gpu_render_pipeline(g_shader, "vs", "fs", &desc);
    }
    if (g_pipeline == 0) {
        log_gpu_error("the pipeline wouldn't build");
        return 0;
    }
    g_vertices = trace_gpu_buffer((int32_t)sizeof(TRIANGLE), TRACE_GPU_VERTEX);
    trace_gpu_buffer_write(g_vertices, 0, TRIANGLE, (int32_t)sizeof(TRIANGLE));
    g_uniforms = trace_gpu_buffer(16, TRACE_GPU_UNIFORM);
    make_texture();
    {
        trace_gpu_binding_t bindings[3] = {
            { 0, TRACE_GPU_BIND_BUFFER, g_uniforms, 0, 0 },
            { 1, TRACE_GPU_BIND_TEXTURE, g_texture, 0, 0 },
            { 2, TRACE_GPU_BIND_SAMPLER, g_sampler, 0, 0 },
        };
        g_bind = trace_gpu_bind_group(g_pipeline, 0, bindings, 3);
    }
    if (g_bind == 0) {
        log_gpu_error("the bind group wouldn't build");
        return 0;
    }
    run_compute();
    g_gpu = 1;
    log_line("gputest: drawing on the GPU");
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

/* Without a GPU: a moving pattern on the CPU, so the module still shows something. */
static void draw_on_cpu(int32_t now)
{
    for (int y = 0; y < FALLBACK_H; y++)
        for (int x = 0; x < FALLBACK_W; x++)
            g_fallback[y * FALLBACK_W + x] = 0xFF000000u | (uint32_t)(((x + now / 16) & 0xFF) << 16)
                                           | (uint32_t)((y & 0xFF) << 8);
    trace_present(g_fallback, FALLBACK_W, FALLBACK_H, TRACE_PRESENT_ASPECT_4_3);
}

void trace_update(void)
{
    int32_t now = trace_time_ms();
    int32_t screen;
    float uniforms[4];

    if (!g_gpu) {
        draw_on_cpu(now);
        return;
    }

    screen = trace_gpu_screen(g_width, g_height);
    if (screen == 0) {
        log_gpu_error("no screen texture");
        g_gpu = 0;
        return;
    }
    uniforms[0] = (float)now / 500.0f;                     /* the angle */
    uniforms[1] = (float)g_width / (float)g_height;        /* so it doesn't stretch */
    uniforms[2] = uniforms[3] = 0.0f;
    trace_gpu_buffer_write(g_uniforms, 0, uniforms, (int32_t)sizeof(uniforms));

    trace_gpu_pass(screen, 0, 0xFF101828u, TRACE_GPU_CLEAR);
    trace_gpu_pipeline(g_pipeline);
    trace_gpu_bind(0, g_bind);
    trace_gpu_vertices(0, g_vertices, 0);
    trace_gpu_draw(3, 1, 0, 0);
    trace_gpu_end();
    trace_gpu_present(0);
    g_frames++;

    if (now - g_last_report >= 1000 && trace_send_room() >= 64) {
        char message[96];
        int n = snprintf(message, sizeof(message), "gputest %dx%d, %d frames, compute %s",
                         g_width, g_height, g_frames,
                         g_compute_ok == 1 ? "right" : g_compute_ok == 0 ? "WRONG" : "not run");
        trace_send(message, n);
        g_last_report = now;
    }
}
