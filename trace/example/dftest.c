/*
 * dftest.c -- does this player's graphics driver really do the float-pair arithmetic, or does it optimise it away?
 *
 * "Double float" keeps a number as two f32s: the value, and the rounding error the value lost. Working that error
 * out needs the compiler to leave the arithmetic exactly as written. Shader compilers are allowed to rearrange
 * floating-point maths, and rearranging it makes every error term come out zero -- which silently turns the whole
 * thing back into plain floats. This checks, on the machine it runs on, against answers worked out here in doubles.
 */

#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include "trace_api.h"
#include "trace_gpu.h"

static const char WGSL[] =
    "@group(0) @binding(0) var<storage, read_write> out : array<f32>;\n"
    "fn two_sum(a : f32, b : f32) -> vec2f {\n"
    "    let s = a + b;\n"
    "    let v = s - a;\n"
    "    return vec2f(s, (a - (s - v)) + (b - v));\n"
    "}\n"
    "fn two_product(a : f32, b : f32) -> vec2f {\n"
    "    let p = a * b;\n"
    "    return vec2f(p, fma(a, b, -p));\n"      /* fma keeps the exact error, and can't be reassociated away */
    "}\n"
    "fn two_product_split(a : f32, b : f32) -> vec2f {\n"
    "    let split = 4097.0;\n"                  /* the older way, which needs the compiler to behave */
    "    let ca = split * a; let ahi = ca - (ca - a); let alo = a - ahi;\n"
    "    let cb = split * b; let bhi = cb - (cb - b); let blo = b - bhi;\n"
    "    let p = a * b;\n"
    "    return vec2f(p, ((ahi * bhi - p) + ahi * blo + alo * bhi) + alo * blo);\n"
    "}\n"
    /* Sending a value through its raw bits and back: the same number, but the compiler can no longer see through
       it to rearrange the arithmetic around it. */
    "fn barrier(x : f32) -> f32 { return bitcast<f32>(bitcast<u32>(x)); }\n"
    "fn two_sum_barrier(a : f32, b : f32) -> vec2f {\n"
    "    let s = barrier(a + b);\n"
    "    let v = barrier(s - a);\n"
    "    return vec2f(s, barrier(a - barrier(s - v)) + barrier(b - v));\n"
    "}\n"
    "fn two_product_barrier(a : f32, b : f32) -> vec2f {\n"
    "    let p = barrier(a * b);\n"
    "    return vec2f(p, fma(a, b, -p));\n"
    "}\n"
    "@compute @workgroup_size(1) fn main() {\n"
    /* The values come from the buffer, not from constants: a constant would be worked out by the compiler, in
       higher precision, and the test would pass without proving anything about what the GPU does at run time. */
    "    let a = out[6];\n"
    "    let b = out[7];\n"
    "    let c = out[8];\n"
    "    let s = two_sum(a, b);\n"
    "    out[0] = s.x; out[1] = s.y;\n"
    "    let p = two_product(a, c);\n"
    "    out[2] = p.x; out[3] = p.y;\n"
    "    let q = two_product_split(a, c);\n"
    "    out[4] = q.x; out[5] = q.y;\n"
    "    out[11] = a; out[12] = b; out[13] = c;\n"   /* echo the inputs, to prove they arrived */
    /* Storing a number as two floats and ADDING them in the shader (no error terms computed here). It only helps
       when the first add cancels, which is where the second half is bigger than the result's last bit. If the
       compiler reassociates this to (hi + lo) + d, the second half rounds away and the answer is the poorer one. */
    "    let hi = out[14];\n"
    "    let lo = out[15];\n"
    "    let d = out[16];\n"
    "    out[17] = (hi + d) + lo;\n"
    "    let sb = two_sum_barrier(a, b);\n"
    "    out[9] = sb.y;\n"
    "    let pb = two_product_barrier(a, c);\n"
    "    out[10] = pb.y;\n"
    "}\n";

int32_t trace_init(void)
{
    int32_t shader, pipeline, buffer, bind;
    float out[18] = { 0 };
    char message[256], line[400];

    if (!trace_gpu_available()) {
        trace_log("dftest: no GPU", 14);
        trace_quit(2);
    }
    shader = trace_gpu_shader(WGSL, (int32_t)sizeof(WGSL) - 1);
    pipeline = shader ? trace_gpu_compute_pipeline(shader, "main") : 0;
    buffer = trace_gpu_buffer((int32_t)sizeof(out), TRACE_GPU_STORAGE);
    if (!pipeline || !buffer) {
        int32_t n = trace_gpu_error(message, (int32_t)sizeof(message) - 1);
        message[n > 0 ? n : 0] = 0;
        snprintf(line, sizeof(line), "dftest: setup failed -- %s", message);
        trace_log(line, (int32_t)strlen(line));
        trace_quit(1);
    }
    {
        trace_gpu_binding_t bindings[1] = { { 0, TRACE_GPU_BIND_BUFFER, buffer, 0, 0 } };
        bind = trace_gpu_bind_group(pipeline, 0, bindings, 1);
    }
    out[6] = 1.0000001f;    /* a: chosen so a*c and a+b both lose something */
    out[7] = 1.0e-8f;       /* b: too small to fit alongside a in one float */
    out[8] = 3.0000002f;    /* c */
    out[14] = 1.0f;                     /* hi */
    out[15] = 1.0e-8f;                  /* lo: far below hi's last bit */
    out[16] = -0.99999994f;             /* d: cancels hi, so lo can show through */
    trace_gpu_buffer_write(buffer, 0, out, (int32_t)sizeof(out));
    trace_gpu_compute_pass();
    trace_gpu_pipeline(pipeline);
    trace_gpu_bind(0, bind);
    trace_gpu_dispatch(1, 1, 1);
    trace_gpu_end();
    trace_gpu_submit();
    trace_gpu_buffer_read(buffer, 0, out, (int32_t)sizeof(out));

    /* What the same sums give here, in doubles: the error terms must not be zero */
    {
        volatile double a = 1.0000001f, b = 1.0e-8;
        volatile float fs = (float)(a + b);
        double want_sum_err = (a + b) - (double)fs;
        volatile float fa = 1.0000001f, fb = 3.0000002f;
        volatile float fp = fa * fb;
        double want_prod_err = (double)fa * (double)fb - (double)fp;
        snprintf(line, sizeof(line),
                 "dftest: two_sum -> %.9g + %.3e (want %.3e) | fma product -> %.9g + %.3e (want %.3e) | split product err %.3e",
                 (double)out[0], (double)out[1], want_sum_err, (double)out[2], (double)out[3], want_prod_err,
                 (double)out[5]);
        trace_log(line, (int32_t)strlen(line));
        snprintf(line, sizeof(line),
                 "dftest: VERDICT plain sum %s, fma product %s, split product %s | with a bit-level barrier: sum %s (%.3e), product %s (%.3e)",
                 out[1] != 0.0f ? "kept" : "LOST",
                 out[3] != 0.0f ? "kept" : "LOST",
                 out[5] != 0.0f ? "kept" : "LOST",
                 out[9] != 0.0f ? "KEPT" : "LOST", (double)out[9],
                 out[10] != 0.0f ? "KEPT" : "LOST", (double)out[10]);
        trace_log(line, (int32_t)strlen(line));
        {
            volatile float hi = 1.0f, lo = 1.0e-8f, d = -0.99999994f;
            volatile float kept = (hi + d) + lo;        /* what we want: about 7e-8 */
            volatile float lost = (hi + lo) + d;        /* what reassociating gives: about 6e-8 */
            snprintf(line, sizeof(line),
                     "dftest: split-pair STORAGE: shader %.4e | kept-order %.4e | reassociated %.4e -> %s",
                     (double)out[17], (double)kept, (double)lost,
                     out[17] == kept ? "KEPT (the two halves both count)"
                                     : out[17] == lost ? "REASSOCIATED (the second half is lost)" : "neither?");
        }
        trace_log(line, (int32_t)strlen(line));
    }
    trace_quit(0);
    return 0;
}

void *trace_alloc(int32_t size) { static char pool[1024]; return size > 0 && size <= 1024 ? pool : 0; }
void trace_free(void *p) { (void)p; }
void trace_on_resize(int32_t w, int32_t h) { (void)w; (void)h; }
void trace_on_data(const char *d, int32_t n) { (void)d; (void)n; }
void trace_on_input(int32_t t, int32_t f, int32_t a, int32_t b, int32_t c) { (void)t;(void)f;(void)a;(void)b;(void)c; }
void trace_update(void) { }
