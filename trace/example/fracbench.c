/*
 * fracbench.c -- how fast is a fractal on the player's GPU? A benchmark, and a sketch of what the Fractals door's
 * module could become (its renderer is CPU-only today: about 31 ms a frame at 1920x1112 on 16 threads).
 *
 * Build: make -C trace/example fracbench.wasm
 * Run:   trace/bin/gamesandbox_probe.exe gamesandbox.exe fracbench.wasm -seconds 5 -size 1920x1112 -data "iter=500"
 *
 * The whole Mandelbrot set is worked out in a fragment shader, one pixel per invocation, over two triangles. The
 * door sends "iter=<n>" to set the iteration count and "zoom=<n>" to pick how far in it starts.
 *
 * "cpu=1" runs the same sums on this machine's processor instead, across every core, so the two can be compared on
 * one machine rather than against a number from another one. Both use 32-bit floats, so the work is the same.
 *
 * Precision: this shader uses f32, which WGSL always has. That is good for about a million-times zoom before the
 * pixels go blocky; past that a fractal needs f64 (which WGSL has no version of) or a pair of f32s standing in for
 * one bigger number. So the real door would draw the shallow zooms on the GPU and leave the deep ones to the CPU
 * code it already has.
 */

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <pthread.h>

#include "trace_api.h"
#include "trace_gpu.h"

#define VIEW_STRUCT \
    "struct View { cx : vec2f, cy : vec2f, span : f32, aspect : f32, iterations : f32, width : f32, height : f32 };\n" \
    "@group(0) @binding(0) var<uniform> view : View;\n" \
    "@vertex fn vs(@builtin(vertex_index) index : u32) -> @builtin(position) vec4f {\n" \
    "    var corners = array<vec2f, 3>(vec2f(-1.0, -1.0), vec2f(3.0, -1.0), vec2f(-1.0, 3.0));\n" \
    "    return vec4f(corners[index], 0.0, 1.0);\n" \
    "}\n"

/* The plain version: ordinary 32-bit floats, which run out at about a million times zoom. */
static const char WGSL[] =
    VIEW_STRUCT
    "@fragment fn fs(@builtin(position) at : vec4f) -> @location(0) vec4f {\n"
    "    let size = vec2f(view.width, view.height);\n"
    "    let uv = (at.xy / size - vec2f(0.5, 0.5)) * vec2f(view.span * view.aspect, view.span);\n"
    "    let c = vec2f(view.cx.x, view.cy.x) + vec2f(uv.x, -uv.y);\n"
    "    var z = vec2f(0.0, 0.0);\n"
    "    var i = 0.0;\n"
    "    let limit = view.iterations;\n"
    "    loop {\n"
    "        if (i >= limit || dot(z, z) > 4.0) { break; }\n"
    "        z = vec2f(z.x * z.x - z.y * z.y, 2.0 * z.x * z.y) + c;\n"
    "        i = i + 1.0;\n"
    "    }\n"
    "    if (i >= limit) { return vec4f(0.0, 0.0, 0.0, 1.0); }\n"
    "    let smooth_i = (i - log2(max(log2(dot(z, z)) * 0.5, 1.0))) / limit;\n"
    "    let t = sqrt(smooth_i);\n"
    "    return vec4f(0.5 + 0.5 * cos(6.283 * (t + 0.0)), 0.5 + 0.5 * cos(6.283 * (t + 0.33)),\n"
    "                 0.5 + 0.5 * cos(6.283 * (t + 0.66)), 1.0);\n"
    "}\n";

/*
 * The same fractal in "double float": every number is two f32s (a big part and the small remainder), which together
 * carry about 48 bits of mantissa where one f32 carries 24 and a CPU's double carries 53. That is deep enough for
 * everything the Fractals door can reach today, since it works in doubles. The sums below are the standard
 * Dekker/Knuth ones: each add and multiply keeps the rounding error and carries it in the second float.
 */
static const char WGSL_DF[] =
    VIEW_STRUCT
    "fn df(a : f32) -> vec2f { return vec2f(a, 0.0); }\n"
    "fn df_add(a : vec2f, b : vec2f) -> vec2f {\n"
    "    let s = a.x + b.x;\n"
    "    let v = s - a.x;\n"
    "    let e = (a.x - (s - v)) + (b.x - v);\n"
    "    let lo = e + a.y + b.y;\n"
    "    let hi = s + lo;\n"
    "    return vec2f(hi, lo - (hi - s));\n"
    "}\n"
    "fn df_mul(a : vec2f, b : vec2f) -> vec2f {\n"
    "    let split = 4097.0;\n"
    "    let ca = split * a.x; let ahi = ca - (ca - a.x); let alo = a.x - ahi;\n"
    "    let cb = split * b.x; let bhi = cb - (cb - b.x); let blo = b.x - bhi;\n"
    "    let p = a.x * b.x;\n"
    "    let err = ((ahi * bhi - p) + ahi * blo + alo * bhi) + alo * blo;\n"
    "    let lo = err + a.x * b.y + a.y * b.x;\n"
    "    let hi = p + lo;\n"
    "    return vec2f(hi, lo - (hi - p));\n"
    "}\n"
    "fn df_sub(a : vec2f, b : vec2f) -> vec2f { return df_add(a, vec2f(-b.x, -b.y)); }\n"
    "@fragment fn fs(@builtin(position) at : vec4f) -> @location(0) vec4f {\n"
    "    let size = vec2f(view.width, view.height);\n"
    "    let uv = (at.xy / size - vec2f(0.5, 0.5)) * vec2f(view.span * view.aspect, view.span);\n"
    "    let cx = df_add(view.cx, df(uv.x));\n"
    "    let cy = df_add(view.cy, df(-uv.y));\n"
    "    var zx = df(0.0);\n"
    "    var zy = df(0.0);\n"
    "    var i = 0.0;\n"
    "    let limit = view.iterations;\n"
    "    loop {\n"
    "        if (i >= limit || zx.x * zx.x + zy.x * zy.x > 4.0) { break; }\n"
    "        let zx2 = df_mul(zx, zx);\n"
    "        let zy2 = df_mul(zy, zy);\n"
    "        let next = df_add(df_sub(zx2, zy2), cx);\n"
    "        zy = df_add(df_mul(df_mul(zx, zy), df(2.0)), cy);\n"
    "        zx = next;\n"
    "        i = i + 1.0;\n"
    "    }\n"
    "    if (i >= limit) { return vec4f(0.0, 0.0, 0.0, 1.0); }\n"
    "    let t = sqrt(i / limit);\n"
    "    return vec4f(0.5 + 0.5 * cos(6.283 * (t + 0.0)), 0.5 + 0.5 * cos(6.283 * (t + 0.33)),\n"
    "                 0.5 + 0.5 * cos(6.283 * (t + 0.66)), 1.0);\n"
    "}\n";

static int32_t g_pipeline, g_pipeline_df, g_bind_df, g_uniforms, g_bind;
static int     g_precision = 1;    /* 1 = plain floats, 2 = float pairs (deep zoom) */
static int32_t g_width = 1920, g_height = 1112;
#define CENTRE_X (-0.743643887037151)
#define CENTRE_Y (0.13182590420533)

static int32_t g_iterations = 500;
static float   g_span = 3.0f;
static int     g_gpu;
static int32_t g_frames, g_started, g_last_report;
static int      g_use_cpu;          /* "cpu=1": the same fractal on the processor, for comparison */
static uint32_t *g_pixels;
static int32_t  g_pixel_bytes;

/* One band of rows, worked out on one core: the same escape-time loop the shader runs. */
typedef struct {
    int32_t first_row, last_row;
} band_t;

static void *cpu_band(void *arg)
{
    band_t *band = (band_t *)arg;
    double aspect = (double)g_width / (double)g_height;

    for (int32_t y = band->first_row; y < band->last_row; y++) {
        for (int32_t x = 0; x < g_width; x++) {
            /* prec=2 works in doubles, which is what the Fractals module does today; prec=1 in floats, to match
             * the plain shader */
            double cx = CENTRE_X + ((double)x / g_width - 0.5) * g_span * aspect;
            double cy = CENTRE_Y - ((double)y / g_height - 0.5) * g_span;
            double zx = 0.0, zy = 0.0;
            int32_t i = 0;
            if (g_precision == 2) {
                while (i < g_iterations && zx * zx + zy * zy <= 4.0) {
                    double next = zx * zx - zy * zy + cx;
                    zy = 2.0 * zx * zy + cy;
                    zx = next;
                    i++;
                }
            } else {
                float fx = 0.0f, fy = 0.0f, fcx = (float)cx, fcy = (float)cy;
                while (i < g_iterations && fx * fx + fy * fy <= 4.0f) {
                    float next = fx * fx - fy * fy + fcx;
                    fy = 2.0f * fx * fy + fcy;
                    fx = next;
                    i++;
                }
            }
            g_pixels[(size_t)y * g_width + x] = i >= g_iterations ? 0xFF000000u
                : 0xFF000000u | (uint32_t)((i * 9) & 0xFF) << 16 | (uint32_t)((i * 5) & 0xFF) << 8 | (uint32_t)((i * 3) & 0xFF);
        }
    }
    return NULL;
}

/* Draws one frame on every core, the way the Fractals module does today. */
static void draw_on_cpu(void)
{
    int cores = trace_cpu_count();
    pthread_t threads[64];
    band_t bands[64];
    int32_t need = g_width * g_height * 4;

    if (cores < 1) cores = 1;
    if (cores > 64) cores = 64;
    if (g_pixel_bytes < need) {
        free(g_pixels);
        g_pixels = (uint32_t *)malloc((size_t)need);
        g_pixel_bytes = g_pixels != NULL ? need : 0;
    }
    if (g_pixels == NULL)
        return;
    for (int i = 0; i < cores; i++) {
        bands[i].first_row = (int32_t)((int64_t)g_height * i / cores);
        bands[i].last_row = (int32_t)((int64_t)g_height * (i + 1) / cores);
        if (pthread_create(&threads[i], NULL, cpu_band, &bands[i]) != 0)
            cpu_band(&bands[i]);
    }
    for (int i = 0; i < cores; i++)
        pthread_join(threads[i], NULL);
    trace_present(g_pixels, g_width, g_height, 0);
}

static void log_line(const char *text)
{
    trace_log(text, (int32_t)strlen(text));
}

int32_t trace_init(void)
{
    int32_t shader;
    char message[256];

    trace_set_tick(240);   /* the fastest the host allows: this is a benchmark */
    if (!trace_gpu_available()) {
        int32_t n = trace_gpu_error(message, (int32_t)sizeof(message) - 1);
        message[n > 0 ? n : 0] = '\0';
        log_line("fracbench: no GPU here");
        return 0;
    }
    shader = trace_gpu_shader(WGSL, (int32_t)sizeof(WGSL) - 1);
    if (shader == 0) {
        int32_t n = trace_gpu_error(message, (int32_t)sizeof(message) - 1);
        message[n > 0 ? n : 0] = '\0';
        log_line(message);
        return 0;
    }
    {
        trace_gpu_pipeline_t desc;
        memset(&desc, 0, sizeof(desc));
        desc.topology = TRACE_GPU_TRIANGLES;
        desc.target_format = TRACE_GPU_BGRA8;
        g_pipeline = trace_gpu_render_pipeline(shader, "vs", "fs", &desc);
    }
    {
        int32_t shader_df = trace_gpu_shader(WGSL_DF, (int32_t)sizeof(WGSL_DF) - 1);
        trace_gpu_pipeline_t desc;
        memset(&desc, 0, sizeof(desc));
        desc.topology = TRACE_GPU_TRIANGLES;
        desc.target_format = TRACE_GPU_BGRA8;
        if (shader_df != 0) {
            g_pipeline_df = trace_gpu_render_pipeline(shader_df, "vs", "fs", &desc);
            trace_gpu_release(shader_df);
        }
    }
    g_uniforms = trace_gpu_buffer(48, TRACE_GPU_UNIFORM);
    {
        trace_gpu_binding_t bindings[1] = { { 0, TRACE_GPU_BIND_BUFFER, g_uniforms, 0, 0 } };
        g_bind = trace_gpu_bind_group(g_pipeline, 0, bindings, 1);
        if (g_pipeline_df != 0)
            g_bind_df = trace_gpu_bind_group(g_pipeline_df, 0, bindings, 1);
    }
    if (g_pipeline == 0 || g_bind == 0) {
        int32_t n = trace_gpu_error(message, (int32_t)sizeof(message) - 1);
        message[n > 0 ? n : 0] = '\0';
        log_line(message);
        return 0;
    }
    g_gpu = 1;
    trace_gpu_release(shader);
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

/* "iter=<n>" how many iterations, "zoom=<n>" how far in (each step is ten times closer) */
void trace_on_data(const char *data, int32_t length)
{
    char text[64];
    int n = length < (int32_t)sizeof(text) - 1 ? length : (int)sizeof(text) - 1;
    memcpy(text, data, (size_t)n);
    text[n] = '\0';
    if (strstr(text, "prec=") != NULL)
        sscanf(strstr(text, "prec="), "prec=%d", &g_precision);
    if (strstr(text, "cpu=1") != NULL)
        g_use_cpu = 1;
    if (strstr(text, "iter=") != NULL)
        sscanf(strstr(text, "iter="), "iter=%d", &g_iterations);
    if (strstr(text, "zoom=") != NULL) {
        int zoom = 0;
        sscanf(strstr(text, "zoom="), "zoom=%d", &zoom);
        g_span = 3.0f;
        for (int i = 0; i < zoom; i++)
            g_span *= 0.1f;
    }
    g_frames = 0;
    g_started = trace_time_ms();
}

void trace_on_input(int32_t type, int32_t flags, int32_t a, int32_t b, int32_t c)
{
    (void)type; (void)flags; (void)a; (void)b; (void)c;
}

void trace_update(void)
{
    int32_t now = trace_time_ms(), screen;
    float uniforms[12];

    if (g_use_cpu) {
        draw_on_cpu();
        g_frames++;
        if (g_started == 0)
            g_started = now;
        goto report;
    }
    if (!g_gpu)
        return;
    screen = trace_gpu_screen(g_width, g_height);
    if (screen == 0)
        return;
    if (g_started == 0)
        g_started = now;

    /* The centre as a float pair: the big part, then what the big part missed */
    uniforms[0] = (float)CENTRE_X;
    uniforms[1] = (float)(CENTRE_X - (double)(float)CENTRE_X);
    uniforms[2] = (float)CENTRE_Y;
    uniforms[3] = (float)(CENTRE_Y - (double)(float)CENTRE_Y);
    uniforms[4] = g_span;
    uniforms[5] = (float)g_width / (float)g_height;
    uniforms[6] = (float)g_iterations;
    uniforms[7] = (float)g_width;
    uniforms[8] = (float)g_height;
    uniforms[9] = uniforms[10] = uniforms[11] = 0.0f;
    trace_gpu_buffer_write(g_uniforms, 0, uniforms, (int32_t)sizeof(uniforms));

    trace_gpu_pass(screen, 0, 0xFF000000u, TRACE_GPU_CLEAR);
    trace_gpu_pipeline(g_precision == 2 && g_pipeline_df != 0 ? g_pipeline_df : g_pipeline);
    trace_gpu_bind(0, g_precision == 2 && g_pipeline_df != 0 ? g_bind_df : g_bind);
    trace_gpu_draw(3, 1, 0, 0);
    trace_gpu_end();
    trace_gpu_present(0);
    g_frames++;

report:
    if (now - g_last_report >= 1000 && trace_send_room() >= 64) {
        char message[160];
        int32_t elapsed = now - g_started;
        int n = snprintf(message, sizeof(message), "fracbench %s%s %dx%d iter=%d span=%.2g: %d frames in %d ms (%.1f fps, %.1f ms a frame)",
                         g_use_cpu ? "CPU" : "GPU", g_precision == 2 ? " (double)" : " (float)", g_width, g_height, g_iterations, (double)g_span, g_frames, elapsed,
                         elapsed > 0 ? g_frames * 1000.0 / elapsed : 0.0,
                         g_frames > 0 ? (double)elapsed / g_frames : 0.0);
        trace_send(message, n);
        g_last_report = now;
    }
}
