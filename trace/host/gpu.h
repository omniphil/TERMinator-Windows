/*
 * gpu.h -- the GPU service inside the TRACE sandbox host (gpu.c), which a module reaches through trace_gpu.h.
 *
 * gamesandbox.c owns the module and the frame buffer, so it passes the few things gpu.c needs (reading the module's
 * memory safely, publishing a finished frame) here rather than sharing globals. On a build without a GPU back end
 * gpu.c is a stub whose trace_gpu_available() says 0, so a module falls back to the
 * CPU by itself.
 */

#ifndef TRACE_GPU_HOST_H
#define TRACE_GPU_HOST_H

#include <stdbool.h>
#include <stdint.h>

#include <wasm.h>
#include <wasmtime.h>

typedef struct {
    /* The module's memory, bounds-checked: NULL when the module passed a pointer or length that doesn't fit. */
    uint8_t *(*wasm_ptr)(uint32_t offset, uint64_t length);
    /* Stops the module with a message (a pointer out of bounds: the module is broken or hostile). */
    wasm_trap_t *(*trap)(const char *message);
    /* Shows a finished frame: BGRA pixels, src_stride bytes a row, flags as in the engine contract. */
    void (*publish_frame)(const uint8_t *src, int32_t width, int32_t height, int32_t flags, uint32_t src_stride);
    /* The largest frame the buffer holds. */
    void (*capacity)(int32_t *width, int32_t *height);
    /* A line for TERMinator's debug output. */
    void (*log)(const char *text);
    /* Tells TERMinator the module would present straight into its window (TE_OUT_DIRECT). */
    void (*want_direct)(bool on);
} gpu_host_t;

/* Adds the trace_gpu_* host functions to the linker. Nothing starts the GPU until the module asks for it. */
bool gpu_register(const gpu_host_t *host,
                  bool (*define)(const char *module, const char *name, size_t params, size_t results,
                                 wasmtime_func_callback_t cb));

/* Where to present directly (a TE_IN_SURFACE payload, te_surface_t). From the input thread; applied at the next
 * present. */
void gpu_set_surface(const void *payload, size_t length);

/* Lets the GPU go (the module is ending). */
void gpu_stop(void);

/* trace_gpu_present doesn't wait for the card: true while a frame is still on its way to the frame buffer. The host's
 * wait for work calls gpu_poll_frames() every millisecond or so until it isn't, so the last frame a module draws is
 * shown even when the module then goes quiet. */
bool gpu_frames_pending(void);
void gpu_poll_frames(void);

#endif /* TRACE_GPU_HOST_H */
