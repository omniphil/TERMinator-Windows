/*
 * scaletest.c -- a tiny TRACE module that logs the optional trace_on_scale export (TERMinator 1.1.6) and each resize,
 * so a run shows the scale arriving before the size it goes with.
 *
 * Build (WSL/Linux, wasi-sdk): make -C trace/example scaletest.wasm
 * Run:  trace/bin/gamesandbox_probe.exe trace/bin/gamesandbox.exe trace/example/scaletest.wasm -scale 250 -size 1600x1000
 */

#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include "trace_api.h"

static uint32_t g_pixels[64 * 64];
static int32_t  g_scale = 100;   /* until the host says otherwise */

static void log_line(const char *text)
{
    trace_log(text, (int32_t)strlen(text));
}

int32_t trace_init(void)
{
    log_line("scaletest: started");
    return 0;
}

void *trace_alloc(int32_t size)
{
    static char pool[4096];
    return size > 0 && size <= (int32_t)sizeof(pool) ? pool : 0;
}

void trace_free(void *ptr) { (void)ptr; }

void trace_on_scale(int32_t percent)
{
    char line[64];
    g_scale = percent;
    snprintf(line, sizeof(line), "scaletest: trace_on_scale %d", (int)percent);
    log_line(line);
}

void trace_on_resize(int32_t width, int32_t height)
{
    char line[96];
    snprintf(line, sizeof(line), "scaletest: trace_on_resize %dx%d (scale %d%%)", (int)width, (int)height, (int)g_scale);
    log_line(line);
}

void trace_on_data(const char *data, int32_t length) { (void)data; (void)length; }

void trace_update(void)
{
    for (int i = 0; i < 64 * 64; i++)
        g_pixels[i] = 0xFF000000u | (uint32_t)(g_scale & 0xFF) << 8;
    trace_present(g_pixels, 64, 64, 0);
}
