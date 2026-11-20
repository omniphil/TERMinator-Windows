/*
 * gpu.c -- the GPU for TRACE modules: the host side of trace_gpu.h.
 *
 * A door's module draws on the player's graphics card through WebGPU (wgpu-native, the engine Firefox uses). WebGPU
 * is the right layer for code from a BBS: it checks every call, compiles the module's WGSL itself, and never lets the
 * module near the driver or another program's memory. Everything here stays in the sandbox process: the module hands
 * over handles (plain int32 ids) and pointers into its own memory, which are bounds-checked before use; the finished
 * picture is copied into the frame buffer TERMinator already shows, so the app didn't have to change.
 *
 * What a module can do is in trace/include/trace_gpu.h: buffers, textures, samplers, WGSL shaders, render and compute
 * pipelines with automatic bind-group layouts, one render or compute pass at a time, and present. Version 2 added
 * mipmaps (generated here with a small shader), samplers with a mip filter and anisotropy, indirect draws, several
 * colour targets (or none), viewports and scissors, pass timings, and a present that doesn't wait: the picture is
 * copied into one of FRAME_SLOTS buffers and shown when the card is done (collect_frames), while the module goes on.
 *
 * Deliberately left out for now: multisampling, texture arrays, 3D textures. They can be added without changing
 * what's here.
 *
 * Windows, Linux and macOS, on the same wgpu-native release (Direct3D 12 / Vulkan / Metal underneath). The library
 * is never a hard dependency: Windows delay-loads wgpu_native.dll and checks with LoadLibrary first, and the POSIX
 * builds dlopen libwgpu_native.so / .dylib and look its functions up by name (WGPU_FUNCTIONS below). Either way a
 * TERMinator shipped without the library simply has no GPU, and a module falls back to drawing on the processor.
 * A build with no back end at all (TRACE_GPU undefined) keeps the stub at the bottom of this file, which answers 0.
 */

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "gpu.h"
#include "engine_contract.h"

#ifdef TRACE_GPU

#ifdef _WIN32
#include <windows.h>
#else
#include <dlfcn.h>
#include <pthread.h>
#include <time.h>
#endif

#include "webgpu.h"
#include "wgpu.h"

/* ---------------------------------------------------------------------------------------------------------------
 * The few things that differ between the platforms: a lock, a millisecond clock, and getting at the library.
 * --------------------------------------------------------------------------------------------------------------- */

#ifdef _WIN32

typedef CRITICAL_SECTION gpu_lock_t;
#define GPU_LOCK_INIT(l)    InitializeCriticalSection(l)
#define GPU_LOCK(l)         EnterCriticalSection(l)
#define GPU_UNLOCK(l)       LeaveCriticalSection(l)
#define WGPU_LIBRARY_NAME   "wgpu_native.dll"

static uint64_t now_ms(void) { return (uint64_t)GetTickCount64(); }

/* wgpu_native.dll is delay-loaded: without it, calling any wgpu function would kill the process */
static bool gpu_library_load(void) { return LoadLibraryA(WGPU_LIBRARY_NAME) != NULL; }

#else   /* POSIX: the same idea through dlopen, since there is no delay loading */

typedef pthread_mutex_t gpu_lock_t;
#define GPU_LOCK_INIT(l)    pthread_mutex_init(l, NULL)
#define GPU_LOCK(l)         pthread_mutex_lock(l)
#define GPU_UNLOCK(l)       pthread_mutex_unlock(l)
#ifdef __APPLE__
#define WGPU_LIBRARY_NAME   "libwgpu_native.dylib"
/* 🚨 dyld only substitutes an LC_RPATH for a path that literally starts with "@rpath/". A LEAF name is looked up in
 * DYLD_LIBRARY_PATH, DYLD_FALLBACK_LIBRARY_PATH (~/lib:/usr/local/lib:/usr/lib) and the working directory -- none of
 * which is Contents/Frameworks, and the DYLD_* variables are stripped anyway under the hardened runtime and the App
 * Sandbox the helper runs in. So the leaf name that works on Linux (where dlopen honours the caller's DT_RUNPATH,
 * $ORIGIN) silently fails here, and every module quietly falls back to the CPU while the app still says gpu=1. */
#define WGPU_LIBRARY_PATH   "@rpath/libwgpu_native.dylib"
#else
#define WGPU_LIBRARY_NAME   "libwgpu_native.so"
/* Linux: dlopen takes the leaf name through the caller's RUNPATH ($ORIGIN), i.e. beside the host. */
#define WGPU_LIBRARY_PATH   WGPU_LIBRARY_NAME
#endif

static uint64_t now_ms(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000u + (uint64_t)(t.tv_nsec / 1000000);
}

/*
 * Every wgpu function this file calls. The library is opened by hand rather than linked against, so that a
 * TERMinator installed without it still starts: a missing NEEDED library stops the whole process before main,
 * which would take TRACE down with it -- the very thing Windows' /DELAYLOAD avoids. Each name becomes a pointer
 * of the header's own type, which is then #defined to it, so every call below reads as it does on Windows.
 * It is looked up beside the host first (the copy we ship), then wherever the system keeps its libraries.
 */
#define WGPU_FUNCTIONS(X) \
    X(wgpuCreateInstance) X(wgpuInstanceRelease) X(wgpuInstanceProcessEvents) X(wgpuInstanceRequestAdapter) \
    X(wgpuAdapterRequestDevice) X(wgpuAdapterRelease) X(wgpuAdapterGetInfo) X(wgpuAdapterInfoFreeMembers) \
    X(wgpuDeviceRelease) X(wgpuDeviceGetQueue) X(wgpuDevicePoll) X(wgpuDevicePushErrorScope) \
    X(wgpuDevicePopErrorScope) X(wgpuDeviceCreateBuffer) X(wgpuDeviceCreateTexture) X(wgpuDeviceCreateSampler) \
    X(wgpuDeviceCreateShaderModule) X(wgpuDeviceCreateRenderPipeline) X(wgpuDeviceCreateComputePipeline) \
    X(wgpuDeviceCreateBindGroup) X(wgpuDeviceCreateCommandEncoder) \
    X(wgpuQueueRelease) X(wgpuQueueSubmit) X(wgpuQueueWriteBuffer) X(wgpuQueueWriteTexture) \
    X(wgpuBufferRelease) X(wgpuBufferMapAsync) X(wgpuBufferGetConstMappedRange) X(wgpuBufferUnmap) \
    X(wgpuTextureRelease) X(wgpuTextureCreateView) X(wgpuTextureViewRelease) X(wgpuSamplerRelease) \
    X(wgpuShaderModuleRelease) X(wgpuRenderPipelineRelease) X(wgpuRenderPipelineGetBindGroupLayout) \
    X(wgpuComputePipelineRelease) X(wgpuComputePipelineGetBindGroupLayout) \
    X(wgpuBindGroupRelease) X(wgpuBindGroupLayoutRelease) \
    X(wgpuCommandEncoderRelease) X(wgpuCommandEncoderFinish) X(wgpuCommandEncoderBeginRenderPass) \
    X(wgpuCommandEncoderBeginComputePass) X(wgpuCommandEncoderCopyBufferToBuffer) \
    X(wgpuCommandEncoderCopyTextureToBuffer) X(wgpuCommandBufferRelease) \
    X(wgpuRenderPassEncoderEnd) X(wgpuRenderPassEncoderRelease) X(wgpuRenderPassEncoderSetPipeline) \
    X(wgpuRenderPassEncoderSetBindGroup) X(wgpuRenderPassEncoderSetVertexBuffer) \
    X(wgpuRenderPassEncoderSetIndexBuffer) X(wgpuRenderPassEncoderDraw) X(wgpuRenderPassEncoderDrawIndexed) \
    X(wgpuComputePassEncoderEnd) X(wgpuComputePassEncoderRelease) X(wgpuComputePassEncoderSetPipeline) \
    X(wgpuComputePassEncoderSetBindGroup) X(wgpuComputePassEncoderDispatchWorkgroups) \
    X(wgpuSetLogCallback) X(wgpuSetLogLevel) \
    X(wgpuAdapterHasFeature) X(wgpuDeviceCreateQuerySet) X(wgpuQuerySetRelease) X(wgpuCommandEncoderResolveQuerySet) \
    X(wgpuRenderPassEncoderDrawIndirect) X(wgpuRenderPassEncoderDrawIndexedIndirect) \
    X(wgpuRenderPassEncoderMultiDrawIndirect) X(wgpuRenderPassEncoderMultiDrawIndexedIndirect) \
    X(wgpuRenderPassEncoderSetViewport) X(wgpuRenderPassEncoderSetScissorRect) X(wgpuQueueGetTimestampPeriod) \
    X(wgpuQueueSubmitForIndex) \
    X(wgpuDeviceCreateRenderBundleEncoder) X(wgpuRenderBundleEncoderSetPipeline) \
    X(wgpuRenderBundleEncoderSetBindGroup) X(wgpuRenderBundleEncoderSetVertexBuffer) \
    X(wgpuRenderBundleEncoderSetIndexBuffer) X(wgpuRenderBundleEncoderDraw) X(wgpuRenderBundleEncoderDrawIndexed) \
    X(wgpuRenderBundleEncoderDrawIndirect) X(wgpuRenderBundleEncoderDrawIndexedIndirect) \
    X(wgpuRenderBundleEncoderFinish) X(wgpuRenderBundleEncoderRelease) X(wgpuRenderBundleRelease) \
    X(wgpuRenderPassEncoderExecuteBundles) \
    X(wgpuInstanceCreateSurface) X(wgpuSurfaceGetCapabilities) X(wgpuSurfaceCapabilitiesFreeMembers) \
    X(wgpuSurfaceConfigure) X(wgpuSurfaceGetCurrentTexture) X(wgpuSurfacePresent) X(wgpuSurfaceRelease) \
    X(wgpuSurfaceUnconfigure)

#define WGPU_DECLARE(name) static __typeof__(name) *p_##name;
WGPU_FUNCTIONS(WGPU_DECLARE)
#undef WGPU_DECLARE

static bool gpu_library_load(void)
{
    void *lib = dlopen(WGPU_LIBRARY_PATH, RTLD_NOW | RTLD_LOCAL);
    if (lib == NULL)
        return false;
#define WGPU_RESOLVE(name)                                  \
    p_##name = (__typeof__(name) *)dlsym(lib, #name);       \
    if (p_##name == NULL)                                   \
        return false;
    WGPU_FUNCTIONS(WGPU_RESOLVE)
#undef WGPU_RESOLVE
    return true;
}

/* From here on every call goes through the pointer of the same name */
#define wgpuCreateInstance                       p_wgpuCreateInstance
#define wgpuInstanceRelease                      p_wgpuInstanceRelease
#define wgpuInstanceProcessEvents                p_wgpuInstanceProcessEvents
#define wgpuInstanceRequestAdapter               p_wgpuInstanceRequestAdapter
#define wgpuAdapterRequestDevice                 p_wgpuAdapterRequestDevice
#define wgpuAdapterRelease                       p_wgpuAdapterRelease
#define wgpuAdapterGetInfo                       p_wgpuAdapterGetInfo
#define wgpuAdapterInfoFreeMembers               p_wgpuAdapterInfoFreeMembers
#define wgpuDeviceRelease                        p_wgpuDeviceRelease
#define wgpuDeviceGetQueue                       p_wgpuDeviceGetQueue
#define wgpuDevicePoll                           p_wgpuDevicePoll
#define wgpuDevicePushErrorScope                 p_wgpuDevicePushErrorScope
#define wgpuDevicePopErrorScope                  p_wgpuDevicePopErrorScope
#define wgpuDeviceCreateBuffer                   p_wgpuDeviceCreateBuffer
#define wgpuDeviceCreateTexture                  p_wgpuDeviceCreateTexture
#define wgpuDeviceCreateSampler                  p_wgpuDeviceCreateSampler
#define wgpuDeviceCreateShaderModule             p_wgpuDeviceCreateShaderModule
#define wgpuDeviceCreateRenderPipeline           p_wgpuDeviceCreateRenderPipeline
#define wgpuDeviceCreateComputePipeline          p_wgpuDeviceCreateComputePipeline
#define wgpuDeviceCreateBindGroup                p_wgpuDeviceCreateBindGroup
#define wgpuDeviceCreateCommandEncoder           p_wgpuDeviceCreateCommandEncoder
#define wgpuQueueRelease                         p_wgpuQueueRelease
#define wgpuQueueSubmit                          p_wgpuQueueSubmit
#define wgpuQueueWriteBuffer                     p_wgpuQueueWriteBuffer
#define wgpuQueueWriteTexture                    p_wgpuQueueWriteTexture
#define wgpuBufferRelease                        p_wgpuBufferRelease
#define wgpuBufferMapAsync                       p_wgpuBufferMapAsync
#define wgpuBufferGetConstMappedRange            p_wgpuBufferGetConstMappedRange
#define wgpuBufferUnmap                          p_wgpuBufferUnmap
#define wgpuTextureRelease                       p_wgpuTextureRelease
#define wgpuTextureCreateView                    p_wgpuTextureCreateView
#define wgpuTextureViewRelease                   p_wgpuTextureViewRelease
#define wgpuSamplerRelease                       p_wgpuSamplerRelease
#define wgpuShaderModuleRelease                  p_wgpuShaderModuleRelease
#define wgpuRenderPipelineRelease                p_wgpuRenderPipelineRelease
#define wgpuRenderPipelineGetBindGroupLayout     p_wgpuRenderPipelineGetBindGroupLayout
#define wgpuComputePipelineRelease               p_wgpuComputePipelineRelease
#define wgpuComputePipelineGetBindGroupLayout    p_wgpuComputePipelineGetBindGroupLayout
#define wgpuBindGroupRelease                     p_wgpuBindGroupRelease
#define wgpuBindGroupLayoutRelease               p_wgpuBindGroupLayoutRelease
#define wgpuCommandEncoderRelease                p_wgpuCommandEncoderRelease
#define wgpuCommandEncoderFinish                 p_wgpuCommandEncoderFinish
#define wgpuCommandEncoderBeginRenderPass        p_wgpuCommandEncoderBeginRenderPass
#define wgpuCommandEncoderBeginComputePass       p_wgpuCommandEncoderBeginComputePass
#define wgpuCommandEncoderCopyBufferToBuffer     p_wgpuCommandEncoderCopyBufferToBuffer
#define wgpuCommandEncoderCopyTextureToBuffer    p_wgpuCommandEncoderCopyTextureToBuffer
#define wgpuCommandBufferRelease                 p_wgpuCommandBufferRelease
#define wgpuRenderPassEncoderEnd                 p_wgpuRenderPassEncoderEnd
#define wgpuRenderPassEncoderRelease             p_wgpuRenderPassEncoderRelease
#define wgpuRenderPassEncoderSetPipeline         p_wgpuRenderPassEncoderSetPipeline
#define wgpuRenderPassEncoderSetBindGroup        p_wgpuRenderPassEncoderSetBindGroup
#define wgpuRenderPassEncoderSetVertexBuffer     p_wgpuRenderPassEncoderSetVertexBuffer
#define wgpuRenderPassEncoderSetIndexBuffer      p_wgpuRenderPassEncoderSetIndexBuffer
#define wgpuRenderPassEncoderDraw                p_wgpuRenderPassEncoderDraw
#define wgpuRenderPassEncoderDrawIndexed         p_wgpuRenderPassEncoderDrawIndexed
#define wgpuComputePassEncoderEnd                p_wgpuComputePassEncoderEnd
#define wgpuComputePassEncoderRelease            p_wgpuComputePassEncoderRelease
#define wgpuComputePassEncoderSetPipeline        p_wgpuComputePassEncoderSetPipeline
#define wgpuComputePassEncoderSetBindGroup       p_wgpuComputePassEncoderSetBindGroup
#define wgpuComputePassEncoderDispatchWorkgroups p_wgpuComputePassEncoderDispatchWorkgroups
#define wgpuSetLogCallback                       p_wgpuSetLogCallback
#define wgpuSetLogLevel                          p_wgpuSetLogLevel
#define wgpuAdapterHasFeature                    p_wgpuAdapterHasFeature
#define wgpuDeviceCreateQuerySet                 p_wgpuDeviceCreateQuerySet
#define wgpuQuerySetRelease                      p_wgpuQuerySetRelease
#define wgpuCommandEncoderResolveQuerySet        p_wgpuCommandEncoderResolveQuerySet
#define wgpuRenderPassEncoderDrawIndirect        p_wgpuRenderPassEncoderDrawIndirect
#define wgpuRenderPassEncoderDrawIndexedIndirect p_wgpuRenderPassEncoderDrawIndexedIndirect
#define wgpuRenderPassEncoderMultiDrawIndirect   p_wgpuRenderPassEncoderMultiDrawIndirect
#define wgpuRenderPassEncoderMultiDrawIndexedIndirect p_wgpuRenderPassEncoderMultiDrawIndexedIndirect
#define wgpuRenderPassEncoderSetViewport         p_wgpuRenderPassEncoderSetViewport
#define wgpuRenderPassEncoderSetScissorRect      p_wgpuRenderPassEncoderSetScissorRect
#define wgpuQueueGetTimestampPeriod              p_wgpuQueueGetTimestampPeriod
#define wgpuQueueSubmitForIndex                  p_wgpuQueueSubmitForIndex
#define wgpuDeviceCreateRenderBundleEncoder      p_wgpuDeviceCreateRenderBundleEncoder
#define wgpuRenderBundleEncoderSetPipeline       p_wgpuRenderBundleEncoderSetPipeline
#define wgpuRenderBundleEncoderSetBindGroup      p_wgpuRenderBundleEncoderSetBindGroup
#define wgpuRenderBundleEncoderSetVertexBuffer   p_wgpuRenderBundleEncoderSetVertexBuffer
#define wgpuRenderBundleEncoderSetIndexBuffer    p_wgpuRenderBundleEncoderSetIndexBuffer
#define wgpuRenderBundleEncoderDraw              p_wgpuRenderBundleEncoderDraw
#define wgpuRenderBundleEncoderDrawIndexed       p_wgpuRenderBundleEncoderDrawIndexed
#define wgpuRenderBundleEncoderDrawIndirect      p_wgpuRenderBundleEncoderDrawIndirect
#define wgpuRenderBundleEncoderDrawIndexedIndirect p_wgpuRenderBundleEncoderDrawIndexedIndirect
#define wgpuRenderBundleEncoderFinish            p_wgpuRenderBundleEncoderFinish
#define wgpuRenderBundleEncoderRelease           p_wgpuRenderBundleEncoderRelease
#define wgpuRenderBundleRelease                  p_wgpuRenderBundleRelease
#define wgpuRenderPassEncoderExecuteBundles      p_wgpuRenderPassEncoderExecuteBundles
#define wgpuInstanceCreateSurface                p_wgpuInstanceCreateSurface
#define wgpuSurfaceGetCapabilities               p_wgpuSurfaceGetCapabilities
#define wgpuSurfaceCapabilitiesFreeMembers       p_wgpuSurfaceCapabilitiesFreeMembers
#define wgpuSurfaceConfigure                     p_wgpuSurfaceConfigure
#define wgpuSurfaceGetCurrentTexture             p_wgpuSurfaceGetCurrentTexture
#define wgpuSurfacePresent                       p_wgpuSurfacePresent
#define wgpuSurfaceRelease                       p_wgpuSurfaceRelease
#define wgpuSurfaceUnconfigure                   p_wgpuSurfaceUnconfigure

#endif  /* _WIN32 */

#define MAX_HANDLES      4096
#define MAX_SHADER_BYTES (1 << 20)          /* 1 MB of WGSL is a very large shader */
#define MAX_TEXTURE_DIM  8192
#define MAX_BUFFER_BYTES (256 * 1024 * 1024)
#define MAX_TOTAL_BYTES  (512 * 1024 * 1024) /* everything the module has on the GPU at once */
#define WAIT_MS          5000                /* the longest we wait for the GPU on any one call */
/* The same ceilings the module API states (trace_gpu.h) */
#define TRACE_GPU_HOST_MAX_VB       4
#define TRACE_GPU_HOST_MAX_ATTR     16
#define TRACE_GPU_HOST_MAX_BINDINGS 16
#define TRACE_GPU_HOST_MAX_TARGETS  8
#define TIME_SLOTS       32                  /* TRACE_GPU_TIME_SLOTS: two queries each, begin and end */
#define FRAME_SLOTS      2                   /* frames on their way out of the card at once */

/* trace_gpu_features bits (trace_gpu_h) */
#define FEATURE_DEPTH_SAMPLE    1
#define FEATURE_MIPMAPS         2
#define FEATURE_ANISOTROPY      4
#define FEATURE_INDIRECT        8
#define FEATURE_FIRST_INSTANCE 16
#define FEATURE_TARGETS        32
#define FEATURE_VIEWPORT       64
#define FEATURE_TIMESTAMPS    128
#define FEATURE_ASYNC_PRESENT 256
#define FEATURE_SHADER_F16    512

enum {
    H_NONE = 0, H_BUFFER, H_TEXTURE, H_SAMPLER, H_SHADER, H_RENDER_PIPELINE, H_COMPUTE_PIPELINE, H_BIND_GROUP,
    H_RENDER_BUNDLE
};

typedef struct {
    int      type;
    void    *ptr;            /* the WGPU object */
    WGPUTextureView view;    /* textures: the view shaders use (every level) */
    WGPUTextureView rt_view; /* textures with mip levels: level 0 alone, which is what a pass draws into */
    int32_t  width, height, format, mips;
    uint64_t bytes;          /* what it costs against MAX_TOTAL_BYTES */
} object_t;

static const gpu_host_t *H;

static gpu_lock_t       g_lock;
static bool             g_lock_ready;
static int              g_state;          /* 0 not tried, 1 ready, -1 no GPU */
static char             g_error[512];

static WGPUInstance g_instance;
static WGPUAdapter  g_adapter;
static WGPUDevice   g_device;
static WGPUQueue    g_queue;

static object_t g_objects[MAX_HANDLES];
static uint64_t g_total_bytes;

/* The picture: a texture the module draws into, copied to the frame buffer by present. Each frame goes out through
 * one of these: present copies the screen into a slot's buffer and asks for it to be mapped; collect_frames shows the
 * newest one that's ready. A slot is free again once shown (or passed over for a newer one). */
typedef struct {
    WGPUBuffer pixels;       /* the picture, rows padded to 256 bytes */
    uint64_t   pixel_bytes;
    WGPUBuffer times;        /* that frame's pass timings, when there were any */
    uint32_t   times_used;   /* which timing slots that frame wrote */
    int32_t    width, height, flags;
    uint32_t   stride;
    uint64_t   seq;          /* frames are numbered as presented */
    WGPUSubmissionIndex submission;   /* the queue submission that copies it out, to wait for just that */
    int        state;        /* 0 free, 1 on its way, 2 ready */
    int        maps_left;    /* map callbacks still to come */
    bool       pixels_mapped, times_mapped;
} frame_slot_t;

static int32_t      g_screen;
static WGPUSubmissionIndex g_last_submission;
static frame_slot_t g_frames[FRAME_SLOTS];
static int          g_frame_next;
static uint64_t     g_frame_seq, g_shown_seq;

/* What this card can do beyond the base (asked for when the device is made) */
static bool g_has_timestamps, g_has_first_instance;

/* Pass timings: a query set of begin/end pairs, resolved at present into the frame's slot */
static WGPUQuerySet g_queries;
static WGPUBuffer   g_query_resolve;
static uint32_t     g_times_used;          /* this frame's slots so far */
static int32_t      g_time_next = -1;      /* the slot the next pass is timed into */
static float        g_times_ms[TIME_SLOTS];
static uint32_t     g_times_valid;
static float        g_timestamp_period = 1.0f;

/* trace_gpu_generate_mips: one shader, a pipeline per format it can average */
static WGPUShaderModule   g_mip_shader;
static WGPURenderPipeline g_mip_pipelines[8];

/* What is being recorded right now */
static WGPUCommandEncoder     g_encoder;
static WGPURenderPassEncoder  g_render_pass;
static WGPUComputePassEncoder g_compute_pass;
static WGPURenderBundleEncoder g_bundle;      /* between gpu_bundle_begin and _end: draws are recorded here */
static bool                    g_has_f16;     /* the device has shader-f16 (trace_gpu_features) */

/* ---------------------------------------------------------------------------------------------------------------
 * Small helpers
 * --------------------------------------------------------------------------------------------------------------- */

static WGPUStringView str(const char *s)
{
    WGPUStringView v;
    v.data = s;
    v.length = s != NULL ? strlen(s) : 0;
    return v;
}

static void set_error(const char *what, WGPUStringView message)
{
    size_t len = message.length;
    if (len >= sizeof(g_error) - 64)
        len = sizeof(g_error) - 64;
    snprintf(g_error, sizeof(g_error), "%s: %.*s", what, (int)len, message.data ? message.data : "");
    if (H && H->log)
        H->log(g_error);
}

static void set_error_text(const char *text)
{
    snprintf(g_error, sizeof(g_error), "%s", text);
    if (H && H->log)
        H->log(g_error);
}

/* Reads the int32 at field n of a struct the module passed (its memory is little-endian 32-bit, like ours). */
static int32_t field(const uint8_t *base, int n)
{
    int32_t v;
    memcpy(&v, base + (size_t)n * 4, 4);
    return v;
}

static object_t *get(int32_t handle, int type)
{
    if (handle <= 0 || handle >= MAX_HANDLES || g_objects[handle].type != type)
        return NULL;
    return &g_objects[handle];
}

static int32_t new_handle(int type, void *ptr, uint64_t bytes)
{
    for (int32_t i = 1; i < MAX_HANDLES; i++) {
        if (g_objects[i].type == H_NONE) {
            memset(&g_objects[i], 0, sizeof(g_objects[i]));
            g_objects[i].type = type;
            g_objects[i].ptr = ptr;
            g_objects[i].bytes = bytes;
            g_total_bytes += bytes;
            return i;
        }
    }
    set_error_text("too many GPU objects at once");
    return 0;
}

static void drop(int32_t handle)
{
    object_t *o = handle > 0 && handle < MAX_HANDLES ? &g_objects[handle] : NULL;
    if (o == NULL || o->type == H_NONE)
        return;
    if (o->view)
        wgpuTextureViewRelease(o->view);
    if (o->rt_view)
        wgpuTextureViewRelease(o->rt_view);
    switch (o->type) {
    case H_BUFFER:           wgpuBufferRelease((WGPUBuffer)o->ptr); break;
    case H_TEXTURE:          wgpuTextureRelease((WGPUTexture)o->ptr); break;
    case H_SAMPLER:          wgpuSamplerRelease((WGPUSampler)o->ptr); break;
    case H_SHADER:           wgpuShaderModuleRelease((WGPUShaderModule)o->ptr); break;
    case H_RENDER_PIPELINE:  wgpuRenderPipelineRelease((WGPURenderPipeline)o->ptr); break;
    case H_COMPUTE_PIPELINE: wgpuComputePipelineRelease((WGPUComputePipeline)o->ptr); break;
    case H_BIND_GROUP:       wgpuBindGroupRelease((WGPUBindGroup)o->ptr); break;
    case H_RENDER_BUNDLE:    wgpuRenderBundleRelease((WGPURenderBundle)o->ptr); break;
    default: break;
    }
    g_total_bytes -= o->bytes < g_total_bytes ? o->bytes : g_total_bytes;
    memset(o, 0, sizeof(*o));
}

/* Runs the GPU's work queue until done is set, or we give up. WebGPU answers are callbacks, not return values. */
static bool wait_for(const volatile bool *done)
{
    uint64_t deadline = now_ms() + WAIT_MS;
    while (!*done) {
        wgpuDevicePoll(g_device, true, NULL);
        wgpuInstanceProcessEvents(g_instance);
        if (now_ms() > deadline) {
            set_error_text("the GPU stopped answering");
            return false;
        }
    }
    return true;
}

/* ---------------------------------------------------------------------------------------------------------------
 * Starting the GPU (only when a module asks for it)
 * --------------------------------------------------------------------------------------------------------------- */

typedef struct {
    volatile bool done;
    void *result;
} request_t;

/* Set when a buffer we asked for is ready to read (below). */
typedef struct {
    volatile bool done;
    bool failed;
} scope_t;

static void on_map(WGPUMapAsyncStatus status, WGPUStringView message, void *userdata1, void *userdata2);


static void on_adapter(WGPURequestAdapterStatus status, WGPUAdapter adapter, WGPUStringView message,
                       void *userdata1, void *userdata2)
{
    request_t *r = (request_t *)userdata1;
    (void)userdata2;
    if (status != WGPURequestAdapterStatus_Success)
        set_error("no graphics adapter", message);
    r->result = adapter;
    r->done = true;
}

static void on_device(WGPURequestDeviceStatus status, WGPUDevice device, WGPUStringView message,
                      void *userdata1, void *userdata2)
{
    request_t *r = (request_t *)userdata1;
    (void)userdata2;
    if (status != WGPURequestDeviceStatus_Success)
        set_error("no graphics device", message);
    r->result = device;
    r->done = true;
}

/* WebGPU tells us here when it refuses something the module asked for; the module reads it with trace_gpu_error(). */
static void on_uncaptured_error(WGPUDevice const *device, WGPUErrorType type, WGPUStringView message,
                                void *userdata1, void *userdata2)
{
    (void)device; (void)type; (void)userdata1; (void)userdata2;
    set_error("GPU", message);
}

static void on_device_lost(WGPUDevice const *device, WGPUDeviceLostReason reason, WGPUStringView message,
                           void *userdata1, void *userdata2)
{
    (void)device; (void)reason; (void)userdata1; (void)userdata2;
    set_error("the GPU went away", message);
    g_state = -1;
}

/* wgpu's own log: this is where the detailed reason for a refused shader or call comes from. */
static void on_wgpu_log(WGPULogLevel level, WGPUStringView message, void *userdata)
{
    char line[600];
    (void)userdata;
    if (level > WGPULogLevel_Warn || message.data == NULL)
        return;
    snprintf(line, sizeof(line), "TRACE GPU: %.*s",
             (int)(message.length < 500 ? message.length : 500), message.data);
    if (H && H->log)
        H->log(line);
    if (level == WGPULogLevel_Error)
        snprintf(g_error, sizeof(g_error), "%.*s",
                 (int)(message.length < sizeof(g_error) - 1 ? message.length : sizeof(g_error) - 1), message.data);
}

static void error_scope_begin(void);
static bool error_scope_end(const char *what);

static bool gpu_start(void)
{
    request_t request;
    WGPURequestAdapterOptions options;
    WGPURequestAdapterCallbackInfo adapter_cb;
    WGPURequestDeviceCallbackInfo device_cb;
    WGPUDeviceDescriptor device_desc;

    if (g_state != 0)
        return g_state == 1;
    g_state = -1;   /* until it works */

    /* The library is loaded by hand, never linked against: without it there is simply no GPU (top of this file) */
    if (!gpu_library_load()) {
        set_error_text("this TERMinator has no GPU support installed (" WGPU_LIBRARY_NAME ")");
        return false;
    }

    wgpuSetLogCallback(on_wgpu_log, NULL);
    wgpuSetLogLevel(WGPULogLevel_Warn);
    {
        static WGPUInstanceExtras extras;
        static WGPUInstanceDescriptor idesc;
        const char *want = getenv("TRACE_GPU_BACKEND");   /* vulkan, dx12, metal: for testing and diagnosis */
        bool extra = false;
        memset(&extras, 0, sizeof(extras));
        extras.chain.sType = (WGPUSType)WGPUSType_InstanceExtras;
        if (want != NULL && want[0] != '\0') {
            extras.backends = strcmp(want, "vulkan") == 0 ? WGPUInstanceBackend_Vulkan
                            : strcmp(want, "dx12") == 0 ? WGPUInstanceBackend_DX12
                            : strcmp(want, "metal") == 0 ? WGPUInstanceBackend_Metal : 0;
            extra = extras.backends != 0;
        }
#ifdef _WIN32
        {
            /* D3D12 compiles shaders with DXC when dxcompiler.dll (1.8.2502 or later) is beside gamesandbox.exe:
             * 16-bit floats in shaders (shader-f16) need it there, and it compiles faster than FXC. Without it,
             * FXC. (Vulkan, which wgpu prefers where the driver has it, needs neither.) */
            static char dxc[MAX_PATH + 32];
            DWORD n = GetModuleFileNameA(NULL, dxc, MAX_PATH);
            char *slash = n > 0 && n < MAX_PATH ? strrchr(dxc, '\\') : NULL;
            if (slash != NULL) {
                strcpy(slash + 1, "dxcompiler.dll");
                if (GetFileAttributesA(dxc) != INVALID_FILE_ATTRIBUTES) {
                    extras.dx12ShaderCompiler = WGPUDx12Compiler_Dxc;
                    extras.dxcPath = str(dxc);
                    extras.dxcMaxShaderModel = WGPUDxcMaxShaderModel_V6_5;
                    extra = true;
                }
            }
        }
#endif
        memset(&idesc, 0, sizeof(idesc));
        idesc.nextInChain = &extras.chain;
        g_instance = extra ? wgpuCreateInstance(&idesc) : NULL;
        if (g_instance == NULL)
            g_instance = wgpuCreateInstance(NULL);
    }
    if (g_instance == NULL) {
        set_error_text("WebGPU wouldn't start");
        return false;
    }

    memset(&options, 0, sizeof(options));
    options.powerPreference = WGPUPowerPreference_HighPerformance;
    memset(&adapter_cb, 0, sizeof(adapter_cb));
    adapter_cb.mode = WGPUCallbackMode_AllowProcessEvents;
    adapter_cb.callback = on_adapter;
    adapter_cb.userdata1 = &request;
    request.done = false;
    request.result = NULL;
    wgpuInstanceRequestAdapter(g_instance, &options, adapter_cb);
    for (uint64_t deadline = now_ms() + WAIT_MS; !request.done && now_ms() < deadline; )
        wgpuInstanceProcessEvents(g_instance);
    g_adapter = (WGPUAdapter)request.result;
    if (g_adapter == NULL) {
        if (g_error[0] == '\0')
            set_error_text("there is no graphics card here that WebGPU can use");
        return false;
    }

    memset(&device_desc, 0, sizeof(device_desc));
    device_desc.label = str("TRACE module");
    device_desc.uncapturedErrorCallbackInfo.callback = on_uncaptured_error;
    device_desc.deviceLostCallbackInfo.mode = WGPUCallbackMode_AllowProcessEvents;
    device_desc.deviceLostCallbackInfo.callback = on_device_lost;
    {
        /* The optional parts a module can ask about (trace_gpu_features), when this card has them */
        static WGPUFeatureName wanted[3];
        size_t n = 0;
        g_has_timestamps = wgpuAdapterHasFeature(g_adapter, WGPUFeatureName_TimestampQuery) != 0;
        g_has_first_instance = wgpuAdapterHasFeature(g_adapter, WGPUFeatureName_IndirectFirstInstance) != 0;
        g_has_f16 = wgpuAdapterHasFeature(g_adapter, WGPUFeatureName_ShaderF16) != 0;
        if (g_has_f16)
            wanted[n++] = WGPUFeatureName_ShaderF16;
        if (g_has_timestamps)
            wanted[n++] = WGPUFeatureName_TimestampQuery;
        if (g_has_first_instance)
            wanted[n++] = WGPUFeatureName_IndirectFirstInstance;
        device_desc.requiredFeatureCount = n;
        device_desc.requiredFeatures = n > 0 ? wanted : NULL;
    }
    memset(&device_cb, 0, sizeof(device_cb));
    device_cb.mode = WGPUCallbackMode_AllowProcessEvents;
    device_cb.callback = on_device;
    device_cb.userdata1 = &request;
    request.done = false;
    request.result = NULL;
    wgpuAdapterRequestDevice(g_adapter, &device_desc, device_cb);
    for (uint64_t deadline = now_ms() + WAIT_MS; !request.done && now_ms() < deadline; )
        wgpuInstanceProcessEvents(g_instance);
    g_device = (WGPUDevice)request.result;
    if (g_device == NULL) {
        if (g_error[0] == '\0')
            set_error_text("the graphics card wouldn't open a device");
        return false;
    }
    g_queue = wgpuDeviceGetQueue(g_device);

    if (g_has_timestamps) {
        /* Pass timings: the queries, and a buffer they're resolved into (copied from there into a frame's slot) */
        WGPUQuerySetDescriptor qdesc;
        WGPUBufferDescriptor bdesc;
        memset(&qdesc, 0, sizeof(qdesc));
        qdesc.type = WGPUQueryType_Timestamp;
        qdesc.count = TIME_SLOTS * 2;
        memset(&bdesc, 0, sizeof(bdesc));
        bdesc.size = TIME_SLOTS * 256;      /* each slot's own 256-byte cell: a resolve must start on one */
        bdesc.usage = WGPUBufferUsage_QueryResolve | WGPUBufferUsage_CopySrc;
        error_scope_begin();
        g_queries = wgpuDeviceCreateQuerySet(g_device, &qdesc);
        g_query_resolve = wgpuDeviceCreateBuffer(g_device, &bdesc);
        if (!error_scope_end("timestamp queries") || g_queries == NULL || g_query_resolve == NULL) {
            if (g_queries)
                wgpuQuerySetRelease(g_queries);
            if (g_query_resolve)
                wgpuBufferRelease(g_query_resolve);
            g_queries = NULL;
            g_query_resolve = NULL;
            g_has_timestamps = false;
        } else {
            g_timestamp_period = wgpuQueueGetTimestampPeriod(g_queue);
            if (!(g_timestamp_period > 0.0f))
                g_timestamp_period = 1.0f;
        }
    }

    {
        /* Which card and back end the player is on, and whether it is a card at all */
        WGPUAdapterInfo info;
        char line[256];
        memset(&info, 0, sizeof(info));
        if (wgpuAdapterGetInfo(g_adapter, &info) == WGPUStatus_Success) {
            bool software = info.adapterType == WGPUAdapterType_CPU;
            const char *api = info.backendType == WGPUBackendType_D3D12 ? "D3D12"
                            : info.backendType == WGPUBackendType_Vulkan ? "Vulkan"
                            : info.backendType == WGPUBackendType_Metal ? "Metal"
                            : info.backendType == WGPUBackendType_OpenGL ? "OpenGL"
                            : info.backendType == WGPUBackendType_D3D11 ? "D3D11" : "other";
            snprintf(line, sizeof(line), "TRACE GPU: %.*s (%.*s) on %s%s",
                     (int)info.device.length, info.device.data ? info.device.data : "",
                     (int)info.description.length, info.description.data ? info.description.data : "", api,
                     software ? " -- software rendering, not a graphics card" : "");
            if (H && H->log)
                H->log(line);
            wgpuAdapterInfoFreeMembers(info);
            if (software) {
                /* A machine with no usable card can offer a software renderer instead (Windows' WARP, Mesa's
                 * llvmpipe, a virtual machine, a remote desktop). It would be slower than the module's own CPU code
                 * and would waste a
                 * copy of every frame, so we say there is no GPU and let the module draw the way it always did. */
                set_error_text("only software rendering here, so the module draws on the processor");
                wgpuAdapterRelease(g_adapter);
                g_adapter = NULL;
                return false;
            }
        }
    }
    g_error[0] = '\0';
    g_state = 1;
    return true;
}

/* Every call below runs with the lock held and the GPU started. */
static bool enter(void)
{
    GPU_LOCK(&g_lock);
    if (gpu_start())
        return true;
    GPU_UNLOCK(&g_lock);
    return false;
}

static void leave(void)
{
    GPU_UNLOCK(&g_lock);
}

/* Anything the module asked WebGPU to make can fail; this catches the reason instead of losing it. */
static void error_scope_begin(void)
{
    wgpuDevicePushErrorScope(g_device, WGPUErrorFilter_Validation);
}

static void on_error_scope(WGPUPopErrorScopeStatus status, WGPUErrorType type, WGPUStringView message,
                           void *userdata1, void *userdata2)
{
    scope_t *s = (scope_t *)userdata1;
    (void)status; (void)userdata2;
    if (type != WGPUErrorType_NoError) {
        s->failed = true;
        set_error("GPU", message);
    }
    s->done = true;
}

/* True when what was just made is good. */
static bool error_scope_end(const char *what)
{
    scope_t scope;
    WGPUPopErrorScopeCallbackInfo info;
    memset(&info, 0, sizeof(info));
    info.mode = WGPUCallbackMode_AllowProcessEvents;
    info.callback = on_error_scope;
    info.userdata1 = &scope;
    scope.done = false;
    scope.failed = false;
    wgpuDevicePopErrorScope(g_device, info);
    if (!wait_for(&scope.done))
        return false;
    if (scope.failed && H && H->log) {
        char line[600];
        snprintf(line, sizeof(line), "TRACE GPU: %s failed -- %s", what, g_error);
        H->log(line);
    }
    return !scope.failed;
}

/* ---------------------------------------------------------------------------------------------------------------
 * Formats and other small translations
 * --------------------------------------------------------------------------------------------------------------- */

static WGPUTextureFormat texture_format(int32_t format)
{
    switch (format) {
    case 0:  return WGPUTextureFormat_RGBA8Unorm;
    case 1:  return WGPUTextureFormat_BGRA8Unorm;
    case 2:  return WGPUTextureFormat_R8Unorm;
    case 3:  return WGPUTextureFormat_R32Float;
    case 4:  return WGPUTextureFormat_RGBA16Float;
    case 5:  return WGPUTextureFormat_RGBA32Float;
    case 6:  return WGPUTextureFormat_Depth32Float;
    default: return WGPUTextureFormat_Undefined;
    }
}

static int32_t format_bytes(int32_t format)
{
    switch (format) {
    case 2:  return 1;
    case 3:  return 4;
    case 4:  return 8;
    case 5:  return 16;
    case 6:  return 4;
    default: return 4;
    }
}

static WGPUVertexFormat vertex_format(int32_t format)
{
    switch (format) {
    case 0:  return WGPUVertexFormat_Float32;
    case 1:  return WGPUVertexFormat_Float32x2;
    case 2:  return WGPUVertexFormat_Float32x3;
    case 3:  return WGPUVertexFormat_Float32x4;
    case 4:  return WGPUVertexFormat_Unorm8x4;
    case 5:  return WGPUVertexFormat_Uint32;
    default: return WGPUVertexFormat_Float32;
    }
}

static WGPUCompareFunction depth_compare(int32_t test)
{
    switch (test) {
    case 1:  return WGPUCompareFunction_Less;
    case 2:  return WGPUCompareFunction_LessEqual;
    case 3:  return WGPUCompareFunction_Greater;
    default: return WGPUCompareFunction_Always;
    }
}

/* ---------------------------------------------------------------------------------------------------------------
 * The host functions a module calls (trace_gpu.h). All arguments are i32, as the module sees them.
 * --------------------------------------------------------------------------------------------------------------- */

#define HOST_FN(name) \
    static wasm_trap_t *name(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs, \
                             wasmtime_val_t *results, size_t nresults)
#define UNUSED_ARGS (void)env; (void)caller; (void)nargs; (void)results; (void)nresults

HOST_FN(host_gpu_available)
{
    UNUSED_ARGS; (void)args;
    GPU_LOCK(&g_lock);
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = gpu_start() ? 1 : 0;
    GPU_UNLOCK(&g_lock);
    return NULL;
}

HOST_FN(host_gpu_error)
{
    uint32_t ptr = (uint32_t)args[0].of.i32;
    int32_t max = args[1].of.i32;
    uint8_t *out;
    size_t len;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (max <= 0)
        return NULL;
    GPU_LOCK(&g_lock);
    len = strlen(g_error);
    if (len > (size_t)max)
        len = (size_t)max;
    out = H->wasm_ptr(ptr, len);
    if (out == NULL) {
        GPU_UNLOCK(&g_lock);
        return H->trap("gpu_error: buffer out of bounds");
    }
    memcpy(out, g_error, len);
    results[0].of.i32 = (int32_t)len;
    GPU_UNLOCK(&g_lock);
    return NULL;
}

HOST_FN(host_gpu_buffer)
{
    int32_t size = args[0].of.i32, usage = args[1].of.i32;
    WGPUBufferDescriptor desc;
    WGPUBuffer buffer;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    if (size <= 0 || size > MAX_BUFFER_BYTES || g_total_bytes + (uint64_t)size > MAX_TOTAL_BYTES) {
        set_error_text("buffer too big");
        leave();
        return NULL;
    }
    memset(&desc, 0, sizeof(desc));
    desc.size = (uint64_t)size;
    desc.usage = WGPUBufferUsage_CopyDst | WGPUBufferUsage_CopySrc
        | ((usage & 1) ? WGPUBufferUsage_Vertex : 0)
        | ((usage & 2) ? WGPUBufferUsage_Index : 0)
        | ((usage & 4) ? WGPUBufferUsage_Uniform : 0)
        | ((usage & 8) ? WGPUBufferUsage_Storage : 0)
        | ((usage & 16) ? WGPUBufferUsage_Indirect : 0);
    error_scope_begin();
    buffer = wgpuDeviceCreateBuffer(g_device, &desc);
    if (!error_scope_end("buffer") || buffer == NULL) {
        if (buffer)
            wgpuBufferRelease(buffer);
        leave();
        return NULL;
    }
    results[0].of.i32 = new_handle(H_BUFFER, buffer, (uint64_t)size);
    if (results[0].of.i32 == 0)
        wgpuBufferRelease(buffer);
    leave();
    return NULL;
}

HOST_FN(host_gpu_buffer_write)
{
    int32_t handle = args[0].of.i32, offset = args[1].of.i32, size = args[3].of.i32;
    uint32_t ptr = (uint32_t)args[2].of.i32;
    const uint8_t *src;
    object_t *o;
    UNUSED_ARGS;

    if (size <= 0 || offset < 0)
        return NULL;
    src = H->wasm_ptr(ptr, (uint64_t)size);
    if (src == NULL)
        return H->trap("gpu_buffer_write: data out of bounds");
    if (!enter())
        return NULL;
    o = get(handle, H_BUFFER);
    if (o != NULL)
        wgpuQueueWriteBuffer(g_queue, (WGPUBuffer)o->ptr, (uint64_t)offset, src, (size_t)size);
    else
        set_error_text("gpu_buffer_write: not a buffer");
    leave();
    return NULL;
}

HOST_FN(host_gpu_buffer_read)
{
    int32_t handle = args[0].of.i32, offset = args[1].of.i32, size = args[3].of.i32;
    uint32_t ptr = (uint32_t)args[2].of.i32;
    uint8_t *out;
    object_t *o;
    WGPUBufferDescriptor desc;
    WGPUBuffer staging;
    WGPUCommandEncoder encoder;
    WGPUCommandBuffer commands;
    WGPUBufferMapCallbackInfo map;
    scope_t done;
    const void *mapped;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (size <= 0 || offset < 0)
        return NULL;
    out = H->wasm_ptr(ptr, (uint64_t)size);
    if (out == NULL)
        return H->trap("gpu_buffer_read: buffer out of bounds");
    if (!enter())
        return NULL;
    o = get(handle, H_BUFFER);
    if (o == NULL) {
        set_error_text("gpu_buffer_read: not a buffer");
        leave();
        return NULL;
    }

    /* A buffer a shader writes can't be read by us directly: copy it into one that can, then map that */
    memset(&desc, 0, sizeof(desc));
    desc.size = (uint64_t)((size + 3) & ~3);
    desc.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_CopyDst;
    error_scope_begin();
    staging = wgpuDeviceCreateBuffer(g_device, &desc);
    if (!error_scope_end("read buffer") || staging == NULL) {
        leave();
        return NULL;
    }
    encoder = wgpuDeviceCreateCommandEncoder(g_device, NULL);
    wgpuCommandEncoderCopyBufferToBuffer(encoder, (WGPUBuffer)o->ptr, (uint64_t)offset, staging, 0, desc.size);
    commands = wgpuCommandEncoderFinish(encoder, NULL);
    wgpuQueueSubmit(g_queue, 1, &commands);
    wgpuCommandBufferRelease(commands);
    wgpuCommandEncoderRelease(encoder);

    memset(&map, 0, sizeof(map));
    map.mode = WGPUCallbackMode_AllowProcessEvents;
    map.callback = on_map;
    map.userdata1 = &done;
    done.done = false;
    done.failed = false;
    wgpuBufferMapAsync(staging, WGPUMapMode_Read, 0, (size_t)desc.size, map);
    if (wait_for(&done.done) && !done.failed) {
        mapped = wgpuBufferGetConstMappedRange(staging, 0, (size_t)desc.size);
        if (mapped != NULL) {
            memcpy(out, mapped, (size_t)size);
            results[0].of.i32 = size;
        }
        wgpuBufferUnmap(staging);
    }
    wgpuBufferRelease(staging);
    leave();
    return NULL;
}

static void on_map(WGPUMapAsyncStatus status, WGPUStringView message, void *userdata1, void *userdata2)
{
    scope_t *s = (scope_t *)userdata1;
    (void)userdata2;
    if (status != WGPUMapAsyncStatus_Success) {
        s->failed = true;
        set_error("reading from the GPU", message);
    }
    s->done = true;
}

/* How many levels a full chain has for this size (down to 1 x 1). */
static int32_t full_mips(int32_t width, int32_t height)
{
    int32_t n = 1, m = width > height ? width : height;
    while (m > 1) {
        m >>= 1;
        n++;
    }
    return n;
}

/* Makes a texture and its view; used by gpu_texture, gpu_texture_mips and the screen. */
static int32_t make_texture(int32_t width, int32_t height, int32_t format, WGPUTextureUsage usage, int32_t mips)
{
    WGPUTextureDescriptor desc;
    WGPUTexture texture;
    WGPUTextureView view;
    int32_t handle;
    uint64_t bytes = (uint64_t)width * height * format_bytes(format);

    if (mips > 1)
        bytes += bytes / 3;   /* the smaller levels add a third */

    if (width <= 0 || height <= 0 || width > MAX_TEXTURE_DIM || height > MAX_TEXTURE_DIM
        || texture_format(format) == WGPUTextureFormat_Undefined || g_total_bytes + bytes > MAX_TOTAL_BYTES) {
        set_error_text("texture too big, or not a format TRACE knows");
        return 0;
    }
    memset(&desc, 0, sizeof(desc));
    desc.dimension = WGPUTextureDimension_2D;
    desc.size.width = (uint32_t)width;
    desc.size.height = (uint32_t)height;
    desc.size.depthOrArrayLayers = 1;
    desc.format = texture_format(format);
    desc.mipLevelCount = (uint32_t)(mips > 1 ? mips : 1);
    desc.sampleCount = 1;
    desc.usage = usage;
    error_scope_begin();
    texture = wgpuDeviceCreateTexture(g_device, &desc);
    if (!error_scope_end("texture") || texture == NULL) {
        if (texture)
            wgpuTextureRelease(texture);
        return 0;
    }
    view = wgpuTextureCreateView(texture, NULL);
    handle = new_handle(H_TEXTURE, texture, bytes);
    if (handle == 0) {
        wgpuTextureViewRelease(view);
        wgpuTextureRelease(texture);
        return 0;
    }
    g_objects[handle].view = view;
    g_objects[handle].width = width;
    g_objects[handle].height = height;
    g_objects[handle].format = format;
    g_objects[handle].mips = mips > 1 ? mips : 1;
    return handle;
}

/* The view a pass draws into: the texture itself, or its level 0 when it has more (made the first time). */
static WGPUTextureView attachment_view(object_t *o)
{
    if (o->mips <= 1)
        return o->view;
    if (o->rt_view == NULL) {
        WGPUTextureViewDescriptor vd;
        memset(&vd, 0, sizeof(vd));
        vd.format = texture_format(o->format);
        vd.dimension = WGPUTextureViewDimension_2D;
        vd.baseMipLevel = 0;
        vd.mipLevelCount = 1;
        vd.baseArrayLayer = 0;
        vd.arrayLayerCount = 1;
        vd.aspect = WGPUTextureAspect_All;
        o->rt_view = wgpuTextureCreateView((WGPUTexture)o->ptr, &vd);
    }
    return o->rt_view;
}

/* The usage flags for a module's texture (TRACE_GPU_SAMPLE and friends) */
static WGPUTextureUsage texture_usage(int32_t format, int32_t usage)
{
    WGPUTextureUsage flags = WGPUTextureUsage_CopyDst | WGPUTextureUsage_CopySrc
        | ((usage & 1) ? WGPUTextureUsage_TextureBinding : 0)
        | ((usage & 2) ? WGPUTextureUsage_RenderAttachment : 0)
        | ((usage & 4) ? WGPUTextureUsage_StorageBinding : 0);
    if (format == 6)                                 /* a depth buffer: drawn into, and (asked for with
                                                        TRACE_GPU_SAMPLE) read in a later pass as texture_depth_2d */
        flags = WGPUTextureUsage_RenderAttachment | ((usage & 1) ? WGPUTextureUsage_TextureBinding : 0);
    return flags;
}

HOST_FN(host_gpu_texture)
{
    int32_t width = args[0].of.i32, height = args[1].of.i32, format = args[2].of.i32, usage = args[3].of.i32;
    WGPUTextureUsage flags;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    flags = texture_usage(format, usage);
    results[0].of.i32 = make_texture(width, height, format, flags, 1);
    leave();
    return NULL;
}

/* Formats trace_gpu_generate_mips can average (filterable and drawn into) */
static bool mip_generatable(int32_t format)
{
    return format == 0 || format == 1 || format == 2 || format == 4;
}

HOST_FN(host_gpu_texture_mips)
{
    int32_t width = args[0].of.i32, height = args[1].of.i32, format = args[2].of.i32, usage = args[3].of.i32;
    int32_t levels = args[4].of.i32, full;
    WGPUTextureUsage flags;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    if (format == 6 || width <= 0 || height <= 0) {
        set_error_text("gpu_texture_mips: not for a depth buffer");
        leave();
        return NULL;
    }
    full = full_mips(width, height);
    if (levels <= 0 || levels > full)
        levels = full;
    if (usage & 4)
        levels = 1;                                  /* a storage texture is bound one level at a time */
    flags = texture_usage(format, usage);
    if (levels > 1 && mip_generatable(format))
        flags |= WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_TextureBinding;   /* for generate_mips */
    results[0].of.i32 = make_texture(width, height, format, flags, levels);
    leave();
    return NULL;
}

/* Puts pixels into one level of a texture (gpu_texture_write and gpu_texture_write_mip). */
static wasm_trap_t *texture_write(int32_t handle, int32_t level, int32_t x, int32_t y, int32_t width, int32_t height,
                                  uint32_t ptr, int32_t stride)
{
    const uint8_t *src;
    object_t *o;
    WGPUTexelCopyTextureInfo dst;
    WGPUTexelCopyBufferLayout layout;
    WGPUExtent3D size;
    int32_t lw, lh;

    if (!enter())
        return NULL;
    o = get(handle, H_TEXTURE);
    if (o == NULL || level < 0 || level >= o->mips) {
        set_error_text("gpu_texture_write: not a texture, or no such level");
        leave();
        return NULL;
    }
    lw = o->width >> level;
    lh = o->height >> level;
    if (lw < 1)
        lw = 1;
    if (lh < 1)
        lh = 1;
    if (width <= 0 || height <= 0 || x < 0 || y < 0 || x + width > lw || y + height > lh) {
        set_error_text("gpu_texture_write: outside the texture");
        leave();
        return NULL;
    }
    if (stride <= 0)
        stride = width * format_bytes(o->format);
    src = H->wasm_ptr(ptr, (uint64_t)stride * height);
    if (src == NULL) {
        leave();
        return H->trap("gpu_texture_write: pixels out of bounds");
    }
    memset(&dst, 0, sizeof(dst));
    dst.texture = (WGPUTexture)o->ptr;
    dst.mipLevel = (uint32_t)level;
    dst.origin.x = (uint32_t)x;
    dst.origin.y = (uint32_t)y;
    dst.aspect = WGPUTextureAspect_All;
    memset(&layout, 0, sizeof(layout));
    layout.bytesPerRow = (uint32_t)stride;
    layout.rowsPerImage = (uint32_t)height;
    size.width = (uint32_t)width;
    size.height = (uint32_t)height;
    size.depthOrArrayLayers = 1;
    wgpuQueueWriteTexture(g_queue, &dst, src, (size_t)stride * height, &layout, &size);
    leave();
    return NULL;
}

HOST_FN(host_gpu_texture_write)
{
    UNUSED_ARGS;
    return texture_write(args[0].of.i32, 0, args[1].of.i32, args[2].of.i32, args[3].of.i32, args[4].of.i32,
                         (uint32_t)args[5].of.i32, args[6].of.i32);
}

HOST_FN(host_gpu_texture_write_mip)
{
    UNUSED_ARGS;
    return texture_write(args[0].of.i32, args[1].of.i32, args[2].of.i32, args[3].of.i32, args[4].of.i32,
                         args[5].of.i32, (uint32_t)args[6].of.i32, args[7].of.i32);
}

/* The shader trace_gpu_generate_mips draws each level with: a triangle over the target, each texel the average of the
 * 2 x 2 above it (clamped at the edge, so odd sizes work too). textureLoad, so no sampler is needed. */
static const char MIP_WGSL[] =
    "@group(0) @binding(0) var src : texture_2d<f32>;\n"
    "@vertex fn vs(@builtin(vertex_index) i : u32) -> @builtin(position) vec4f {\n"
    "    let p = vec2f(f32((i << 1u) & 2u), f32(i & 2u));\n"
    "    return vec4f(p * 2.0 - 1.0, 0.0, 1.0);\n"
    "}\n"
    "@fragment fn fs(@builtin(position) pos : vec4f) -> @location(0) vec4f {\n"
    "    let d = vec2i(textureDimensions(src)) - vec2i(1, 1);\n"
    "    let b = vec2i(pos.xy) * 2;\n"
    "    let a = textureLoad(src, min(b, d), 0) + textureLoad(src, min(b + vec2i(1, 0), d), 0)\n"
    "          + textureLoad(src, min(b + vec2i(0, 1), d), 0) + textureLoad(src, min(b + vec2i(1, 1), d), 0);\n"
    "    return a * 0.25;\n"
    "}\n";

static WGPURenderPipeline mip_pipeline(int32_t format)
{
    WGPURenderPipelineDescriptor desc;
    WGPUFragmentState fragment;
    WGPUColorTargetState target;

    if (format < 0 || format >= 8)
        return NULL;
    if (g_mip_pipelines[format])
        return g_mip_pipelines[format];
    if (g_mip_shader == NULL) {
        WGPUShaderSourceWGSL source;
        WGPUShaderModuleDescriptor sdesc;
        memset(&source, 0, sizeof(source));
        source.chain.sType = WGPUSType_ShaderSourceWGSL;
        source.code = str(MIP_WGSL);
        memset(&sdesc, 0, sizeof(sdesc));
        sdesc.nextInChain = &source.chain;
        error_scope_begin();
        g_mip_shader = wgpuDeviceCreateShaderModule(g_device, &sdesc);
        if (!error_scope_end("mipmap shader")) {
            if (g_mip_shader)
                wgpuShaderModuleRelease(g_mip_shader);
            g_mip_shader = NULL;
            return NULL;
        }
    }
    memset(&target, 0, sizeof(target));
    target.format = texture_format(format);
    target.writeMask = WGPUColorWriteMask_All;
    memset(&fragment, 0, sizeof(fragment));
    fragment.module = g_mip_shader;
    fragment.entryPoint = str("fs");
    fragment.targetCount = 1;
    fragment.targets = &target;
    memset(&desc, 0, sizeof(desc));
    desc.vertex.module = g_mip_shader;
    desc.vertex.entryPoint = str("vs");
    desc.primitive.topology = WGPUPrimitiveTopology_TriangleList;
    desc.primitive.frontFace = WGPUFrontFace_CCW;
    desc.primitive.cullMode = WGPUCullMode_None;
    desc.multisample.count = 1;
    desc.multisample.mask = 0xFFFFFFFF;
    desc.fragment = &fragment;
    error_scope_begin();
    g_mip_pipelines[format] = wgpuDeviceCreateRenderPipeline(g_device, &desc);
    if (!error_scope_end("mipmap pipeline")) {
        if (g_mip_pipelines[format])
            wgpuRenderPipelineRelease(g_mip_pipelines[format]);
        g_mip_pipelines[format] = NULL;
    }
    return g_mip_pipelines[format];
}

static void end_pass(void);
static void ensure_encoder(void);

/* One view of a single level, for reading it or drawing into it */
static WGPUTextureView level_view(object_t *o, int32_t level)
{
    WGPUTextureViewDescriptor vd;
    memset(&vd, 0, sizeof(vd));
    vd.format = texture_format(o->format);
    vd.dimension = WGPUTextureViewDimension_2D;
    vd.baseMipLevel = (uint32_t)level;
    vd.mipLevelCount = 1;
    vd.baseArrayLayer = 0;
    vd.arrayLayerCount = 1;
    vd.aspect = WGPUTextureAspect_All;
    return wgpuTextureCreateView((WGPUTexture)o->ptr, &vd);
}

HOST_FN(host_gpu_generate_mips)
{
    int32_t handle = args[0].of.i32;
    object_t *o;
    WGPURenderPipeline pipeline;
    WGPUBindGroupLayout layout;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    o = get(handle, H_TEXTURE);
    if (o == NULL || o->mips <= 1 || !mip_generatable(o->format)) {
        set_error_text("gpu_generate_mips: not a texture with levels, in RGBA8, BGRA8, R8 or RGBA16F");
        leave();
        return NULL;
    }
    pipeline = mip_pipeline(o->format);
    if (pipeline == NULL) {
        leave();
        return NULL;
    }
    end_pass();
    ensure_encoder();
    layout = wgpuRenderPipelineGetBindGroupLayout(pipeline, 0);
    for (int32_t level = 1; level < o->mips; level++) {
        WGPUTextureView src = level_view(o, level - 1), dst = level_view(o, level);
        WGPUBindGroupEntry entry;
        WGPUBindGroupDescriptor bdesc;
        WGPUBindGroup group;
        WGPURenderPassColorAttachment attachment;
        WGPURenderPassDescriptor pdesc;
        WGPURenderPassEncoder pass;

        memset(&entry, 0, sizeof(entry));
        entry.binding = 0;
        entry.textureView = src;
        memset(&bdesc, 0, sizeof(bdesc));
        bdesc.layout = layout;
        bdesc.entryCount = 1;
        bdesc.entries = &entry;
        group = wgpuDeviceCreateBindGroup(g_device, &bdesc);

        memset(&attachment, 0, sizeof(attachment));
        attachment.view = dst;
        attachment.depthSlice = WGPU_DEPTH_SLICE_UNDEFINED;
        attachment.loadOp = WGPULoadOp_Clear;
        attachment.storeOp = WGPUStoreOp_Store;
        memset(&pdesc, 0, sizeof(pdesc));
        pdesc.colorAttachmentCount = 1;
        pdesc.colorAttachments = &attachment;
        pass = wgpuCommandEncoderBeginRenderPass(g_encoder, &pdesc);
        wgpuRenderPassEncoderSetPipeline(pass, pipeline);
        wgpuRenderPassEncoderSetBindGroup(pass, 0, group, 0, NULL);
        wgpuRenderPassEncoderDraw(pass, 3, 1, 0, 0);
        wgpuRenderPassEncoderEnd(pass);
        wgpuRenderPassEncoderRelease(pass);
        /* the encoder keeps what it uses alive until the work is done */
        wgpuBindGroupRelease(group);
        wgpuTextureViewRelease(src);
        wgpuTextureViewRelease(dst);
    }
    if (layout)
        wgpuBindGroupLayoutRelease(layout);
    leave();
    return NULL;
}

/* A sampler: gpu_sampler (one level, as version 1 always had) and gpu_sampler_ex (mip filter, anisotropy). */
static int32_t make_sampler(int32_t filter, int32_t address, int32_t mip_filter, float lod_max, int32_t anisotropy)
{
    WGPUSamplerDescriptor desc;
    WGPUSampler sampler;
    WGPUAddressMode mode = address == 1 ? WGPUAddressMode_Repeat
                         : address == 2 ? WGPUAddressMode_MirrorRepeat : WGPUAddressMode_ClampToEdge;
    int32_t handle = 0;

    if (anisotropy < 1 || filter != 1 || mip_filter != 1)
        anisotropy = 1;                              /* WebGPU allows it only with linear filtering throughout */
    if (anisotropy > 16)
        anisotropy = 16;
    memset(&desc, 0, sizeof(desc));
    desc.addressModeU = desc.addressModeV = desc.addressModeW = mode;
    desc.magFilter = desc.minFilter = filter == 1 ? WGPUFilterMode_Linear : WGPUFilterMode_Nearest;
    desc.mipmapFilter = mip_filter == 1 ? WGPUMipmapFilterMode_Linear : WGPUMipmapFilterMode_Nearest;
    desc.lodMaxClamp = lod_max;
    desc.maxAnisotropy = (uint16_t)anisotropy;
    error_scope_begin();
    sampler = wgpuDeviceCreateSampler(g_device, &desc);
    if (error_scope_end("sampler") && sampler != NULL)
        handle = new_handle(H_SAMPLER, sampler, 0);
    if (handle == 0 && sampler != NULL)
        wgpuSamplerRelease(sampler);
    return handle;
}

HOST_FN(host_gpu_sampler)
{
    UNUSED_ARGS;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    results[0].of.i32 = make_sampler(args[0].of.i32, args[1].of.i32, 0, 1.0f, 1);
    leave();
    return NULL;
}

HOST_FN(host_gpu_sampler_ex)
{
    UNUSED_ARGS;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    results[0].of.i32 = make_sampler(args[0].of.i32, args[1].of.i32, args[2].of.i32, 32.0f, args[3].of.i32);
    leave();
    return NULL;
}

HOST_FN(host_gpu_shader)
{
    uint32_t ptr = (uint32_t)args[0].of.i32;
    int32_t length = args[1].of.i32;
    const uint8_t *src;
    char *wgsl;
    WGPUShaderSourceWGSL source;
    WGPUShaderModuleDescriptor desc;
    WGPUShaderModule module;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (length <= 0 || length > MAX_SHADER_BYTES)
        return NULL;
    src = H->wasm_ptr(ptr, (uint64_t)length);
    if (src == NULL)
        return H->trap("gpu_shader: source out of bounds");
    if (!enter())
        return NULL;
    wgsl = (char *)malloc((size_t)length + 1);
    if (wgsl == NULL) {
        leave();
        return NULL;
    }
    memcpy(wgsl, src, (size_t)length);
    wgsl[length] = '\0';

    memset(&source, 0, sizeof(source));
    source.chain.sType = WGPUSType_ShaderSourceWGSL;
    source.code = str(wgsl);
    memset(&desc, 0, sizeof(desc));
    desc.nextInChain = &source.chain;
    error_scope_begin();
    module = wgpuDeviceCreateShaderModule(g_device, &desc);
    if (error_scope_end("shader") && module != NULL) {
        results[0].of.i32 = new_handle(H_SHADER, module, 0);
    } else if (module != NULL) {
        /* The line and reason have already gone to the log (on_wgpu_log). Asking this module for its compilation
         * info would not add to that and made wgpu panic when the WGSL failed to parse at all. */
        wgpuShaderModuleRelease(module);
    }
    free(wgsl);
    leave();
    return NULL;
}

/* gpu_render_pipeline (one target, desc's target_format) and gpu_render_pipeline_targets (formats[0..count), where
 * count may be 0: depth only). */
static wasm_trap_t *render_pipeline(const wasmtime_val_t *args, wasmtime_val_t *results, bool explicit_targets,
                                    const int32_t *formats, int32_t count)
{
    int32_t shader = args[0].of.i32;
    uint32_t vs_ptr = (uint32_t)args[1].of.i32, fs_ptr = (uint32_t)args[2].of.i32, desc_ptr = (uint32_t)args[3].of.i32;
    const uint8_t *desc_mem, *vs, *fs;
    object_t *module;
    WGPURenderPipelineDescriptor desc;
    WGPUVertexState vertex;
    WGPUFragmentState fragment;
    WGPUColorTargetState targets[TRACE_GPU_HOST_MAX_TARGETS];
    WGPUBlendState blend;
    WGPUDepthStencilState depth;
    WGPUVertexBufferLayout layouts[TRACE_GPU_HOST_MAX_VB];
    WGPUVertexAttribute attributes[TRACE_GPU_HOST_MAX_ATTR];
    int32_t topology, cull, blend_mode, depth_test, depth_write, target_format, vb_count, attr_count;
    uint32_t vb_ptr, attr_ptr;
    WGPURenderPipeline pipeline;
    bool no_fragment;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    desc_mem = H->wasm_ptr(desc_ptr, 40);
    vs = H->wasm_ptr(vs_ptr, 1);
    fs = H->wasm_ptr(fs_ptr, 1);
    if (desc_mem == NULL || vs == NULL || fs == NULL)
        return H->trap("gpu_render_pipeline: description out of bounds");

    topology = field(desc_mem, 0);
    cull = field(desc_mem, 1);
    blend_mode = field(desc_mem, 2);
    depth_test = field(desc_mem, 3);
    depth_write = field(desc_mem, 4);
    target_format = field(desc_mem, 5);
    vb_count = field(desc_mem, 6);
    attr_count = field(desc_mem, 7);
    vb_ptr = (uint32_t)field(desc_mem, 8);
    attr_ptr = (uint32_t)field(desc_mem, 9);
    if (vb_count < 0 || vb_count > TRACE_GPU_HOST_MAX_VB || attr_count < 0 || attr_count > TRACE_GPU_HOST_MAX_ATTR)
        return H->trap("gpu_render_pipeline: too many vertex buffers or attributes");

    if (!enter())
        return NULL;
    module = get(shader, H_SHADER);
    if (module == NULL) {
        set_error_text("gpu_render_pipeline: not a shader");
        leave();
        return NULL;
    }

    memset(layouts, 0, sizeof(layouts));
    memset(attributes, 0, sizeof(attributes));
    {
        const uint8_t *vb_mem = vb_count > 0 ? H->wasm_ptr(vb_ptr, (uint64_t)vb_count * 8) : NULL;
        const uint8_t *attr_mem = attr_count > 0 ? H->wasm_ptr(attr_ptr, (uint64_t)attr_count * 16) : NULL;
        if ((vb_count > 0 && vb_mem == NULL) || (attr_count > 0 && attr_mem == NULL)) {
            leave();
            return H->trap("gpu_render_pipeline: vertex layout out of bounds");
        }
        /* The attributes are given per slot, so each buffer layout points at its own run of them */
        int written = 0;
        for (int32_t slot = 0; slot < vb_count; slot++) {
            layouts[slot].arrayStride = (uint64_t)(uint32_t)field(vb_mem, slot * 2);
            layouts[slot].stepMode = field(vb_mem, slot * 2 + 1) ? WGPUVertexStepMode_Instance : WGPUVertexStepMode_Vertex;
            layouts[slot].attributes = &attributes[written];
            for (int32_t a = 0; a < attr_count; a++) {
                if (field(attr_mem, a * 4 + 3) != slot)
                    continue;
                attributes[written].shaderLocation = (uint32_t)field(attr_mem, a * 4);
                attributes[written].format = vertex_format(field(attr_mem, a * 4 + 1));
                attributes[written].offset = (uint64_t)(uint32_t)field(attr_mem, a * 4 + 2);
                written++;
            }
            layouts[slot].attributeCount = (size_t)(&attributes[written] - layouts[slot].attributes);
        }
    }

    memset(&vertex, 0, sizeof(vertex));
    vertex.module = (WGPUShaderModule)module->ptr;
    vertex.entryPoint = str((const char *)vs);
    vertex.bufferCount = (size_t)vb_count;
    vertex.buffers = vb_count > 0 ? layouts : NULL;

    memset(&blend, 0, sizeof(blend));
    blend.color.operation = blend.alpha.operation = WGPUBlendOperation_Add;
    if (blend_mode == 1) {
        blend.color.srcFactor = WGPUBlendFactor_SrcAlpha;
        blend.color.dstFactor = WGPUBlendFactor_OneMinusSrcAlpha;
        blend.alpha.srcFactor = WGPUBlendFactor_One;
        blend.alpha.dstFactor = WGPUBlendFactor_OneMinusSrcAlpha;
    } else {
        blend.color.srcFactor = blend.alpha.srcFactor = WGPUBlendFactor_One;
        blend.color.dstFactor = blend.alpha.dstFactor = blend_mode == 2 ? WGPUBlendFactor_One : WGPUBlendFactor_Zero;
    }
    if (!explicit_targets) {
        formats = &target_format;
        count = 1;
    }
    memset(targets, 0, sizeof(targets));
    for (int32_t i = 0; i < count; i++) {
        targets[i].format = texture_format(formats[i]);
        targets[i].writeMask = WGPUColorWriteMask_All;
        targets[i].blend = blend_mode != 0 ? &blend : NULL;
    }

    /* Depth only with no fragment shader at all: no targets and an empty entry point */
    no_fragment = count == 0 && ((const char *)fs)[0] == '\0';
    memset(&fragment, 0, sizeof(fragment));
    fragment.module = (WGPUShaderModule)module->ptr;
    fragment.entryPoint = str((const char *)fs);
    fragment.targetCount = (size_t)count;
    fragment.targets = count > 0 ? targets : NULL;

    memset(&depth, 0, sizeof(depth));
    depth.format = WGPUTextureFormat_Depth32Float;
    depth.depthWriteEnabled = depth_write ? WGPUOptionalBool_True : WGPUOptionalBool_False;
    depth.depthCompare = depth_compare(depth_test);
    depth.stencilFront.compare = depth.stencilBack.compare = WGPUCompareFunction_Always;

    memset(&desc, 0, sizeof(desc));
    desc.layout = NULL;   /* worked out from the shader */
    desc.vertex = vertex;
    desc.primitive.topology = topology == 1 ? WGPUPrimitiveTopology_TriangleStrip
                            : topology == 2 ? WGPUPrimitiveTopology_LineList
                            : topology == 3 ? WGPUPrimitiveTopology_PointList
                                            : WGPUPrimitiveTopology_TriangleList;
    if (desc.primitive.topology == WGPUPrimitiveTopology_TriangleStrip)
        desc.primitive.stripIndexFormat = WGPUIndexFormat_Undefined;
    desc.primitive.frontFace = WGPUFrontFace_CCW;
    desc.primitive.cullMode = cull == 1 ? WGPUCullMode_Back : cull == 2 ? WGPUCullMode_Front : WGPUCullMode_None;
    desc.multisample.count = 1;
    desc.multisample.mask = 0xFFFFFFFF;
    desc.fragment = no_fragment ? NULL : &fragment;
    desc.depthStencil = depth_test != 0 || count == 0 ? &depth : NULL;

    error_scope_begin();
    pipeline = wgpuDeviceCreateRenderPipeline(g_device, &desc);
    if (error_scope_end("render pipeline") && pipeline != NULL)
        results[0].of.i32 = new_handle(H_RENDER_PIPELINE, pipeline, 0);
    else if (pipeline != NULL)
        wgpuRenderPipelineRelease(pipeline);
    leave();
    return NULL;
}

HOST_FN(host_gpu_render_pipeline)
{
    UNUSED_ARGS;
    return render_pipeline(args, results, false, NULL, 0);
}

HOST_FN(host_gpu_render_pipeline_targets)
{
    uint32_t formats_ptr = (uint32_t)args[4].of.i32;
    int32_t count = args[5].of.i32, formats[TRACE_GPU_HOST_MAX_TARGETS];
    const uint8_t *mem = NULL;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (count < 0 || count > TRACE_GPU_HOST_MAX_TARGETS)
        return H->trap("gpu_render_pipeline_targets: 0 to 8 targets");
    if (count > 0 && (mem = H->wasm_ptr(formats_ptr, (uint64_t)count * 4)) == NULL)
        return H->trap("gpu_render_pipeline_targets: formats out of bounds");
    for (int32_t i = 0; i < count; i++)
        formats[i] = field(mem, i);
    return render_pipeline(args, results, true, formats, count);
}

HOST_FN(host_gpu_compute_pipeline)
{
    int32_t shader = args[0].of.i32;
    uint32_t entry_ptr = (uint32_t)args[1].of.i32;
    const uint8_t *entry;
    object_t *module;
    WGPUComputePipelineDescriptor desc;
    WGPUComputePipeline pipeline;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    entry = H->wasm_ptr(entry_ptr, 1);
    if (entry == NULL)
        return H->trap("gpu_compute_pipeline: entry point out of bounds");
    if (!enter())
        return NULL;
    module = get(shader, H_SHADER);
    if (module == NULL) {
        set_error_text("gpu_compute_pipeline: not a shader");
        leave();
        return NULL;
    }
    memset(&desc, 0, sizeof(desc));
    desc.compute.module = (WGPUShaderModule)module->ptr;
    desc.compute.entryPoint = str((const char *)entry);
    error_scope_begin();
    pipeline = wgpuDeviceCreateComputePipeline(g_device, &desc);
    if (error_scope_end("compute pipeline") && pipeline != NULL)
        results[0].of.i32 = new_handle(H_COMPUTE_PIPELINE, pipeline, 0);
    else if (pipeline != NULL)
        wgpuComputePipelineRelease(pipeline);
    leave();
    return NULL;
}

HOST_FN(host_gpu_bind_group)
{
    int32_t pipeline_handle = args[0].of.i32, group = args[1].of.i32, count = args[3].of.i32;
    uint32_t entries_ptr = (uint32_t)args[2].of.i32;
    const uint8_t *entries_mem;
    object_t *pipeline;
    WGPUBindGroupEntry entries[TRACE_GPU_HOST_MAX_BINDINGS];
    WGPUBindGroupLayout layout;
    WGPUBindGroupDescriptor desc;
    WGPUBindGroup group_object;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (count <= 0 || count > TRACE_GPU_HOST_MAX_BINDINGS || group < 0 || group > 3)
        return NULL;
    entries_mem = H->wasm_ptr(entries_ptr, (uint64_t)count * 20);
    if (entries_mem == NULL)
        return H->trap("gpu_bind_group: bindings out of bounds");
    if (!enter())
        return NULL;
    pipeline = get(pipeline_handle, H_RENDER_PIPELINE);
    if (pipeline == NULL)
        pipeline = get(pipeline_handle, H_COMPUTE_PIPELINE);
    if (pipeline == NULL) {
        set_error_text("gpu_bind_group: not a pipeline");
        leave();
        return NULL;
    }

    memset(entries, 0, sizeof(entries));
    for (int32_t i = 0; i < count; i++) {
        int32_t binding = field(entries_mem, i * 5);
        int32_t kind = field(entries_mem, i * 5 + 1);
        int32_t handle = field(entries_mem, i * 5 + 2);
        int32_t offset = field(entries_mem, i * 5 + 3);
        int32_t size = field(entries_mem, i * 5 + 4);
        object_t *o;
        entries[i].binding = (uint32_t)binding;
        if (kind == 0) {
            o = get(handle, H_BUFFER);
            if (o == NULL) {
                set_error_text("gpu_bind_group: not a buffer");
                leave();
                return NULL;
            }
            entries[i].buffer = (WGPUBuffer)o->ptr;
            entries[i].offset = (uint64_t)(uint32_t)offset;
            entries[i].size = size > 0 ? (uint64_t)size : o->bytes - (uint64_t)(uint32_t)offset;
        } else if (kind == 1) {
            o = get(handle, H_TEXTURE);
            if (o == NULL) {
                set_error_text("gpu_bind_group: not a texture");
                leave();
                return NULL;
            }
            entries[i].textureView = o->view;
        } else {
            o = get(handle, H_SAMPLER);
            if (o == NULL) {
                set_error_text("gpu_bind_group: not a sampler");
                leave();
                return NULL;
            }
            entries[i].sampler = (WGPUSampler)o->ptr;
        }
    }

    layout = pipeline->type == H_RENDER_PIPELINE
        ? wgpuRenderPipelineGetBindGroupLayout((WGPURenderPipeline)pipeline->ptr, (uint32_t)group)
        : wgpuComputePipelineGetBindGroupLayout((WGPUComputePipeline)pipeline->ptr, (uint32_t)group);
    memset(&desc, 0, sizeof(desc));
    desc.layout = layout;
    desc.entryCount = (size_t)count;
    desc.entries = entries;
    error_scope_begin();
    group_object = wgpuDeviceCreateBindGroup(g_device, &desc);
    if (error_scope_end("bind group") && group_object != NULL)
        results[0].of.i32 = new_handle(H_BIND_GROUP, group_object, 0);
    else if (group_object != NULL)
        wgpuBindGroupRelease(group_object);
    if (layout)
        wgpuBindGroupLayoutRelease(layout);
    leave();
    return NULL;
}

HOST_FN(host_gpu_release)
{
    int32_t handle = args[0].of.i32;
    UNUSED_ARGS;
    GPU_LOCK(&g_lock);
    if (g_state == 1 && handle != g_screen)
        drop(handle);
    GPU_UNLOCK(&g_lock);
    return NULL;
}

HOST_FN(host_gpu_screen)
{
    int32_t width = args[0].of.i32, height = args[1].of.i32, cap_w = 0, cap_h = 0;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    H->capacity(&cap_w, &cap_h);
    if (width <= 0 || height <= 0 || width > cap_w || height > cap_h) {
        set_error_text("gpu_screen: bigger than the frame buffer holds");
        leave();
        return NULL;
    }
    if (g_screen != 0 && (g_objects[g_screen].width != width || g_objects[g_screen].height != height)) {
        int32_t old = g_screen;
        g_screen = 0;
        drop(old);
    }
    if (g_screen == 0)
        g_screen = make_texture(width, height, 1 /* BGRA8 */,
                                WGPUTextureUsage_RenderAttachment | WGPUTextureUsage_CopySrc
                                | WGPUTextureUsage_TextureBinding, 1);
    results[0].of.i32 = g_screen;
    leave();
    return NULL;
}

/* Everything drawn goes into one command encoder, made when the first pass starts. */
static void ensure_encoder(void)
{
    if (g_encoder == NULL)
        g_encoder = wgpuDeviceCreateCommandEncoder(g_device, NULL);
}

static void end_pass(void)
{
    if (g_render_pass) {
        wgpuRenderPassEncoderEnd(g_render_pass);
        wgpuRenderPassEncoderRelease(g_render_pass);
        g_render_pass = NULL;
    }
    if (g_compute_pass) {
        wgpuComputePassEncoderEnd(g_compute_pass);
        wgpuComputePassEncoderRelease(g_compute_pass);
        g_compute_pass = NULL;
    }
}

/* The timestamp writes for the pass about to start, when the module asked for it to be timed (gpu_time_pass). */
static WGPUPassTimestampWrites *pass_timing(WGPUPassTimestampWrites *writes)
{
    int32_t slot = g_time_next;
    g_time_next = -1;
    if (!g_has_timestamps || slot < 0 || slot >= TIME_SLOTS)
        return NULL;
    memset(writes, 0, sizeof(*writes));
    writes->querySet = g_queries;
    writes->beginningOfPassWriteIndex = (uint32_t)slot * 2;
    writes->endOfPassWriteIndex = (uint32_t)slot * 2 + 1;
    g_times_used |= 1u << slot;
    return writes;
}

/* Starts a render pass into count colour textures (0 when there's depth) and depth (or NULL). */
static void begin_render_pass(object_t **colours, int32_t count, object_t *depth, uint32_t clear, int32_t flags)
{
    WGPURenderPassColorAttachment attachments[TRACE_GPU_HOST_MAX_TARGETS];
    WGPURenderPassDepthStencilAttachment depth_attachment;
    WGPURenderPassDescriptor desc;
    WGPUPassTimestampWrites writes;

    ensure_encoder();
    memset(attachments, 0, sizeof(attachments));
    for (int32_t i = 0; i < count; i++) {
        attachments[i].view = attachment_view(colours[i]);
        attachments[i].depthSlice = WGPU_DEPTH_SLICE_UNDEFINED;
        attachments[i].loadOp = (flags & 1) ? WGPULoadOp_Clear : WGPULoadOp_Load;
        attachments[i].storeOp = WGPUStoreOp_Store;
        attachments[i].clearValue.r = ((clear >> 16) & 0xFF) / 255.0;
        attachments[i].clearValue.g = ((clear >> 8) & 0xFF) / 255.0;
        attachments[i].clearValue.b = (clear & 0xFF) / 255.0;
        attachments[i].clearValue.a = ((clear >> 24) & 0xFF) / 255.0;
    }

    memset(&desc, 0, sizeof(desc));
    desc.colorAttachmentCount = (size_t)count;
    desc.colorAttachments = count > 0 ? attachments : NULL;
    if (depth != NULL) {
        memset(&depth_attachment, 0, sizeof(depth_attachment));
        depth_attachment.view = depth->view;
        depth_attachment.depthLoadOp = (flags & 2) ? WGPULoadOp_Clear : WGPULoadOp_Load;
        depth_attachment.depthStoreOp = WGPUStoreOp_Store;
        depth_attachment.depthClearValue = 1.0f;
        desc.depthStencilAttachment = &depth_attachment;
    }
    desc.timestampWrites = pass_timing(&writes);
    g_render_pass = wgpuCommandEncoderBeginRenderPass(g_encoder, &desc);
}

HOST_FN(host_gpu_pass)
{
    int32_t colour_handle = args[0].of.i32, depth_handle = args[1].of.i32, flags = args[3].of.i32;
    uint32_t clear = (uint32_t)args[2].of.i32;
    object_t *colour, *depth;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    end_pass();
    colour = get(colour_handle, H_TEXTURE);
    depth = depth_handle != 0 ? get(depth_handle, H_TEXTURE) : NULL;
    if (colour == NULL) {
        set_error_text("gpu_pass: not a texture to draw into");
        leave();
        return NULL;
    }
    begin_render_pass(&colour, 1, depth, clear, flags);
    leave();
    return NULL;
}

HOST_FN(host_gpu_pass_targets)
{
    uint32_t colours_ptr = (uint32_t)args[0].of.i32, clear = (uint32_t)args[3].of.i32;
    int32_t count = args[1].of.i32, depth_handle = args[2].of.i32, flags = args[4].of.i32;
    const uint8_t *mem = NULL;
    object_t *colours[TRACE_GPU_HOST_MAX_TARGETS], *depth;
    UNUSED_ARGS;

    if (count < 0 || count > TRACE_GPU_HOST_MAX_TARGETS)
        return H->trap("gpu_pass_targets: 0 to 8 targets");
    if (count > 0 && (mem = H->wasm_ptr(colours_ptr, (uint64_t)count * 4)) == NULL)
        return H->trap("gpu_pass_targets: targets out of bounds");
    if (!enter())
        return NULL;
    end_pass();
    for (int32_t i = 0; i < count; i++) {
        colours[i] = get(field(mem, i), H_TEXTURE);
        if (colours[i] == NULL) {
            set_error_text("gpu_pass_targets: not a texture to draw into");
            leave();
            return NULL;
        }
    }
    depth = depth_handle != 0 ? get(depth_handle, H_TEXTURE) : NULL;
    if (count == 0 && depth == NULL) {
        set_error_text("gpu_pass_targets: no targets and no depth");
        leave();
        return NULL;
    }
    begin_render_pass(colours, count, depth, clear, flags);
    leave();
    return NULL;
}

HOST_FN(host_gpu_compute_pass)
{
    WGPUComputePassDescriptor desc;
    WGPUPassTimestampWrites writes;
    UNUSED_ARGS; (void)args;
    if (!enter())
        return NULL;
    end_pass();
    ensure_encoder();
    memset(&desc, 0, sizeof(desc));
    desc.timestampWrites = pass_timing(&writes);
    g_compute_pass = wgpuCommandEncoderBeginComputePass(g_encoder, &desc);
    leave();
    return NULL;
}

HOST_FN(host_gpu_viewport)
{
    UNUSED_ARGS;
    if (!enter())
        return NULL;
    if (g_render_pass && args[2].of.i32 > 0 && args[3].of.i32 > 0)
        wgpuRenderPassEncoderSetViewport(g_render_pass, (float)args[0].of.i32, (float)args[1].of.i32,
                                         (float)args[2].of.i32, (float)args[3].of.i32, 0.0f, 1.0f);
    else
        set_error_text("gpu_viewport: not in a render pass, or an empty rectangle");
    leave();
    return NULL;
}

HOST_FN(host_gpu_scissor)
{
    UNUSED_ARGS;
    if (!enter())
        return NULL;
    if (g_render_pass && args[0].of.i32 >= 0 && args[1].of.i32 >= 0 && args[2].of.i32 >= 0 && args[3].of.i32 >= 0)
        wgpuRenderPassEncoderSetScissorRect(g_render_pass, (uint32_t)args[0].of.i32, (uint32_t)args[1].of.i32,
                                            (uint32_t)args[2].of.i32, (uint32_t)args[3].of.i32);
    else
        set_error_text("gpu_scissor: not in a render pass, or a negative rectangle");
    leave();
    return NULL;
}

HOST_FN(host_gpu_draw_indirect)
{
    int32_t handle = args[0].of.i32, offset = args[1].of.i32, count = args[2].of.i32, indexed = args[3].of.i32;
    uint64_t stride = indexed ? 20 : 16;
    object_t *o;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    o = get(handle, H_BUFFER);
    if ((!g_render_pass && !g_bundle) || o == NULL || offset < 0 || (offset & 3) != 0 || count <= 0
        || (uint64_t)offset + stride * (uint64_t)count > o->bytes) {
        set_error_text("gpu_draw_indirect: no pass, not a buffer, or the draws don't fit in it");
        leave();
        return NULL;
    }
    if (g_bundle) {
        /* (a bundle has no multi-draw: one indirect draw each) */
        for (int32_t i = 0; i < count; i++) {
            if (indexed)
                wgpuRenderBundleEncoderDrawIndexedIndirect(g_bundle, (WGPUBuffer)o->ptr, (uint64_t)offset + stride * i);
            else
                wgpuRenderBundleEncoderDrawIndirect(g_bundle, (WGPUBuffer)o->ptr, (uint64_t)offset + stride * i);
        }
    } else if (count == 1 && indexed)
        wgpuRenderPassEncoderDrawIndexedIndirect(g_render_pass, (WGPUBuffer)o->ptr, (uint64_t)offset);
    else if (count == 1)
        wgpuRenderPassEncoderDrawIndirect(g_render_pass, (WGPUBuffer)o->ptr, (uint64_t)offset);
    else if (indexed)
        wgpuRenderPassEncoderMultiDrawIndexedIndirect(g_render_pass, (WGPUBuffer)o->ptr, (uint64_t)offset,
                                                      (uint32_t)count);
    else
        wgpuRenderPassEncoderMultiDrawIndirect(g_render_pass, (WGPUBuffer)o->ptr, (uint64_t)offset, (uint32_t)count);
    leave();
    return NULL;
}

/* Starts recording a bundle for passes into these colour formats (TRACE_GPU_RGBA8...; 0 to 8) with or without a
 * DEPTH32 depth texture. The draw calls that follow (pipeline, bind, vertices, indices, draw...) go into it. */
HOST_FN(host_gpu_bundle_begin)
{
    uint32_t formats_ptr = (uint32_t)args[0].of.i32;
    int32_t count = args[1].of.i32, depth = args[2].of.i32;
    const uint8_t *mem = NULL;
    WGPUTextureFormat formats[TRACE_GPU_HOST_MAX_TARGETS];
    WGPURenderBundleEncoderDescriptor desc;
    UNUSED_ARGS;

    if (count < 0 || count > TRACE_GPU_HOST_MAX_TARGETS)
        return H->trap("gpu_bundle_begin: 0 to 8 targets");
    if (count > 0 && (mem = H->wasm_ptr(formats_ptr, (uint64_t)count * 4)) == NULL)
        return H->trap("gpu_bundle_begin: formats out of bounds");
    if (!enter())
        return NULL;
    if (g_bundle) {
        set_error_text("gpu_bundle_begin: a bundle is already being recorded");
        leave();
        return NULL;
    }
    for (int32_t i = 0; i < count; i++) {
        formats[i] = texture_format(field(mem, i));
        if (formats[i] == WGPUTextureFormat_Undefined || formats[i] == WGPUTextureFormat_Depth32Float) {
            set_error_text("gpu_bundle_begin: not a colour format");
            leave();
            return NULL;
        }
    }
    if (count == 0 && !depth) {
        set_error_text("gpu_bundle_begin: no targets and no depth");
        leave();
        return NULL;
    }
    memset(&desc, 0, sizeof(desc));
    desc.colorFormatCount = (size_t)count;
    desc.colorFormats = count > 0 ? formats : NULL;
    desc.depthStencilFormat = depth ? WGPUTextureFormat_Depth32Float : WGPUTextureFormat_Undefined;
    desc.sampleCount = 1;
    g_bundle = wgpuDeviceCreateRenderBundleEncoder(g_device, &desc);
    if (g_bundle == NULL)
        set_error_text("gpu_bundle_begin: no bundle");
    leave();
    return NULL;
}

/* Ends the recording: the bundle's handle (0 if it failed; gpu_error says why). Release it with gpu_release. */
HOST_FN(host_gpu_bundle_end)
{
    WGPURenderBundle bundle;
    UNUSED_ARGS; (void)args;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    if (!g_bundle) {
        set_error_text("gpu_bundle_end: no bundle being recorded");
        leave();
        return NULL;
    }
    error_scope_begin();
    bundle = wgpuRenderBundleEncoderFinish(g_bundle, NULL);
    wgpuRenderBundleEncoderRelease(g_bundle);
    g_bundle = NULL;
    if (!error_scope_end("gpu_bundle_end") || bundle == NULL) {
        if (bundle)
            wgpuRenderBundleRelease(bundle);
    } else
        results[0].of.i32 = new_handle(H_RENDER_BUNDLE, bundle, 0);
    leave();
    return NULL;
}

/* Replays a bundle in the render pass. Afterwards the pass has no pipeline, bind groups or buffers set. */
HOST_FN(host_gpu_bundle_run)
{
    int32_t handle = args[0].of.i32;
    object_t *o;
    WGPURenderBundle bundle;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    o = get(handle, H_RENDER_BUNDLE);
    if (!g_render_pass || o == NULL)
        set_error_text("gpu_bundle_run: no render pass, or not a bundle");
    else {
        bundle = (WGPURenderBundle)o->ptr;
        wgpuRenderPassEncoderExecuteBundles(g_render_pass, 1, &bundle);
    }
    leave();
    return NULL;
}

HOST_FN(host_gpu_time_pass)
{
    UNUSED_ARGS;
    if (!enter())
        return NULL;
    g_time_next = args[0].of.i32;
    leave();
    return NULL;
}

HOST_FN(host_gpu_times)
{
    uint32_t ptr = (uint32_t)args[0].of.i32;
    int32_t count = args[1].of.i32;
    uint8_t *out;
    UNUSED_ARGS;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (count <= 0)
        return NULL;
    if (count > TIME_SLOTS)
        count = TIME_SLOTS;
    out = H->wasm_ptr(ptr, (uint64_t)count * 4);
    if (out == NULL)
        return H->trap("gpu_times: buffer out of bounds");
    if (!enter())
        return NULL;
    if (g_has_timestamps) {
        for (int32_t i = 0; i < count; i++) {
            float v = (g_times_valid & (1u << i)) ? g_times_ms[i] : -1.0f;
            memcpy(out + (size_t)i * 4, &v, 4);
        }
        results[0].of.i32 = count;
    }
    leave();
    return NULL;
}

HOST_FN(host_gpu_features)
{
    UNUSED_ARGS; (void)args;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!enter())
        return NULL;
    results[0].of.i32 = FEATURE_DEPTH_SAMPLE | FEATURE_MIPMAPS | FEATURE_ANISOTROPY | FEATURE_INDIRECT
        | FEATURE_TARGETS | FEATURE_VIEWPORT | FEATURE_ASYNC_PRESENT
        | (g_has_first_instance ? FEATURE_FIRST_INSTANCE : 0) | (g_has_timestamps ? FEATURE_TIMESTAMPS : 0)
        | (g_has_f16 ? FEATURE_SHADER_F16 : 0);
    leave();
    return NULL;
}

HOST_FN(host_gpu_pipeline)
{
    int32_t handle = args[0].of.i32;
    object_t *o;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    if (g_bundle && (o = get(handle, H_RENDER_PIPELINE)) != NULL)
        wgpuRenderBundleEncoderSetPipeline(g_bundle, (WGPURenderPipeline)o->ptr);
    else if (g_render_pass && (o = get(handle, H_RENDER_PIPELINE)) != NULL)
        wgpuRenderPassEncoderSetPipeline(g_render_pass, (WGPURenderPipeline)o->ptr);
    else if (g_compute_pass && (o = get(handle, H_COMPUTE_PIPELINE)) != NULL)
        wgpuComputePassEncoderSetPipeline(g_compute_pass, (WGPUComputePipeline)o->ptr);
    else
        set_error_text("gpu_pipeline: no pass, or the wrong kind of pipeline");
    leave();
    return NULL;
}

HOST_FN(host_gpu_bind)
{
    int32_t group = args[0].of.i32, handle = args[1].of.i32;
    object_t *o;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    o = get(handle, H_BIND_GROUP);
    if (o == NULL || group < 0 || group > 3)
        set_error_text("gpu_bind: not a bind group");
    else if (g_bundle)
        wgpuRenderBundleEncoderSetBindGroup(g_bundle, (uint32_t)group, (WGPUBindGroup)o->ptr, 0, NULL);
    else if (g_render_pass)
        wgpuRenderPassEncoderSetBindGroup(g_render_pass, (uint32_t)group, (WGPUBindGroup)o->ptr, 0, NULL);
    else if (g_compute_pass)
        wgpuComputePassEncoderSetBindGroup(g_compute_pass, (uint32_t)group, (WGPUBindGroup)o->ptr, 0, NULL);
    leave();
    return NULL;
}

HOST_FN(host_gpu_vertices)
{
    int32_t slot = args[0].of.i32, handle = args[1].of.i32, offset = args[2].of.i32;
    object_t *o;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    o = get(handle, H_BUFFER);
    if (g_bundle && o != NULL && slot >= 0 && slot < TRACE_GPU_HOST_MAX_VB && offset >= 0)
        wgpuRenderBundleEncoderSetVertexBuffer(g_bundle, (uint32_t)slot, (WGPUBuffer)o->ptr, (uint64_t)offset,
                                               o->bytes - (uint64_t)offset);
    else if (g_render_pass && o != NULL && slot >= 0 && slot < TRACE_GPU_HOST_MAX_VB && offset >= 0)
        wgpuRenderPassEncoderSetVertexBuffer(g_render_pass, (uint32_t)slot, (WGPUBuffer)o->ptr,
                                             (uint64_t)offset, o->bytes - (uint64_t)offset);
    else
        set_error_text("gpu_vertices: no pass, or not a buffer");
    leave();
    return NULL;
}

HOST_FN(host_gpu_indices)
{
    int32_t handle = args[0].of.i32, format = args[1].of.i32, offset = args[2].of.i32;
    object_t *o;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    o = get(handle, H_BUFFER);
    if (g_bundle && o != NULL && offset >= 0)
        wgpuRenderBundleEncoderSetIndexBuffer(g_bundle, (WGPUBuffer)o->ptr,
                                              format == 1 ? WGPUIndexFormat_Uint32 : WGPUIndexFormat_Uint16,
                                              (uint64_t)offset, o->bytes - (uint64_t)offset);
    else if (g_render_pass && o != NULL && offset >= 0)
        wgpuRenderPassEncoderSetIndexBuffer(g_render_pass, (WGPUBuffer)o->ptr,
                                            format == 1 ? WGPUIndexFormat_Uint32 : WGPUIndexFormat_Uint16,
                                            (uint64_t)offset, o->bytes - (uint64_t)offset);
    else
        set_error_text("gpu_indices: no pass, or not a buffer");
    leave();
    return NULL;
}

HOST_FN(host_gpu_draw)
{
    UNUSED_ARGS;
    if (!enter())
        return NULL;
    if (g_bundle)
        wgpuRenderBundleEncoderDraw(g_bundle, (uint32_t)args[0].of.i32, (uint32_t)args[1].of.i32,
                                    (uint32_t)args[2].of.i32, (uint32_t)args[3].of.i32);
    else if (g_render_pass)
        wgpuRenderPassEncoderDraw(g_render_pass, (uint32_t)args[0].of.i32, (uint32_t)args[1].of.i32,
                                  (uint32_t)args[2].of.i32, (uint32_t)args[3].of.i32);
    leave();
    return NULL;
}

HOST_FN(host_gpu_draw_indexed)
{
    UNUSED_ARGS;
    if (!enter())
        return NULL;
    if (g_bundle)
        wgpuRenderBundleEncoderDrawIndexed(g_bundle, (uint32_t)args[0].of.i32, (uint32_t)args[1].of.i32,
                                           (uint32_t)args[2].of.i32, args[3].of.i32, (uint32_t)args[4].of.i32);
    else if (g_render_pass)
        wgpuRenderPassEncoderDrawIndexed(g_render_pass, (uint32_t)args[0].of.i32, (uint32_t)args[1].of.i32,
                                         (uint32_t)args[2].of.i32, args[3].of.i32, (uint32_t)args[4].of.i32);
    leave();
    return NULL;
}

HOST_FN(host_gpu_dispatch)
{
    UNUSED_ARGS;
    if (!enter())
        return NULL;
    if (g_compute_pass)
        wgpuComputePassEncoderDispatchWorkgroups(g_compute_pass, (uint32_t)args[0].of.i32,
                                                 (uint32_t)args[1].of.i32, (uint32_t)args[2].of.i32);
    else
        set_error_text("gpu_dispatch: not in a compute pass");
    leave();
    return NULL;
}

HOST_FN(host_gpu_end)
{
    UNUSED_ARGS; (void)args;
    if (!enter())
        return NULL;
    end_pass();
    leave();
    return NULL;
}

/* Sends everything recorded so far to the GPU. */
static void submit(void)
{
    WGPUCommandBuffer commands;

    end_pass();
    if (g_encoder == NULL)
        return;
    commands = wgpuCommandEncoderFinish(g_encoder, NULL);
    g_last_submission = wgpuQueueSubmitForIndex(g_queue, 1, &commands);
    wgpuCommandBufferRelease(commands);
    wgpuCommandEncoderRelease(g_encoder);
    g_encoder = NULL;
}

HOST_FN(host_gpu_submit)
{
    UNUSED_ARGS; (void)args;
    if (!enter())
        return NULL;
    submit();
    leave();
    return NULL;
}

/* A frame's buffer (pixels, userdata2 0, or timings, 1) can be read now, or couldn't be mapped. */
static void on_frame_map(WGPUMapAsyncStatus status, WGPUStringView message, void *userdata1, void *userdata2)
{
    frame_slot_t *f = (frame_slot_t *)userdata1;
    bool ok = status == WGPUMapAsyncStatus_Success;
    if (!ok && status != WGPUMapAsyncStatus_Aborted)
        set_error("reading the picture from the GPU", message);
    if (userdata2 == NULL)
        f->pixels_mapped = ok;
    else
        f->times_mapped = ok;
    if (--f->maps_left <= 0)
        f->state = 2;
}

/* Done with a ready frame: shows it (when show and it's newer than what's up), keeps its timings, frees the slot. */
static void finish_frame(frame_slot_t *f, bool show)
{
    if (f->pixels_mapped) {
        if (show && f->seq > g_shown_seq) {
            const uint8_t *mapped = (const uint8_t *)wgpuBufferGetConstMappedRange(f->pixels, 0,
                                                                                  (size_t)f->stride * f->height);
            if (mapped != NULL) {
                H->publish_frame(mapped, f->width, f->height, f->flags & 1, f->stride);
                g_shown_seq = f->seq;
            }
        }
        wgpuBufferUnmap(f->pixels);
    }
    if (f->times_mapped) {
        const uint64_t *t = (const uint64_t *)wgpuBufferGetConstMappedRange(f->times, 0, TIME_SLOTS * 2 * 8);
        if (t != NULL && show) {
            g_times_valid = 0;
            for (int i = 0; i < TIME_SLOTS; i++) {
                if (!(f->times_used & (1u << i)) || t[i * 2 + 1] < t[i * 2])
                    continue;
                g_times_ms[i] = (float)((double)(t[i * 2 + 1] - t[i * 2]) * g_timestamp_period / 1.0e6);
                g_times_valid |= 1u << i;
            }
        }
        wgpuBufferUnmap(f->times);
    }
    f->pixels_mapped = f->times_mapped = false;
    f->state = 0;
}

/* Shows the newest frame the card has finished (without waiting for any), and frees the slots of older ones. */
static void collect_frames(void)
{
    frame_slot_t *newest = NULL;
    wgpuDevicePoll(g_device, false, NULL);
    wgpuInstanceProcessEvents(g_instance);
    for (int i = 0; i < FRAME_SLOTS; i++)
        if (g_frames[i].state == 2 && (newest == NULL || g_frames[i].seq > newest->seq))
            newest = &g_frames[i];
    for (int i = 0; i < FRAME_SLOTS; i++)
        if (g_frames[i].state == 2 && &g_frames[i] != newest)
            finish_frame(&g_frames[i], false);
    if (newest != NULL)
        finish_frame(newest, true);
}

/* Waits until a frame on its way is ready (or the GPU stops answering), then collects. Only for that frame's own
 * submission: waiting for everything would finish the frame after it too, which would then be shown in its place. */
static void wait_frame(frame_slot_t *f)
{
    uint64_t deadline = now_ms() + WAIT_MS;
    while (f->state == 1) {
        wgpuDevicePoll(g_device, true, &f->submission);
        wgpuInstanceProcessEvents(g_instance);
        if (now_ms() > deadline) {
            set_error_text("the GPU stopped answering");
            break;
        }
    }
    collect_frames();
}

/* A slot's buffers: big enough for this picture, and a timings buffer when the card can time passes. */
static bool frame_buffers(frame_slot_t *f, uint64_t needed)
{
    WGPUBufferDescriptor desc;
    if (f->pixels == NULL || f->pixel_bytes < needed) {
        if (f->pixels)
            wgpuBufferRelease(f->pixels);
        memset(&desc, 0, sizeof(desc));
        desc.size = needed;
        desc.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_CopyDst;
        f->pixels = wgpuDeviceCreateBuffer(g_device, &desc);
        f->pixel_bytes = f->pixels ? needed : 0;
        if (f->pixels == NULL)
            return false;
    }
    if (g_has_timestamps && f->times == NULL) {
        memset(&desc, 0, sizeof(desc));
        desc.size = TIME_SLOTS * 2 * 8;
        desc.usage = WGPUBufferUsage_MapRead | WGPUBufferUsage_CopyDst;
        f->times = wgpuDeviceCreateBuffer(g_device, &desc);
    }
    return true;
}

/* ---------------------------------------------------------------------------------------------------------------
 * Direct present (TRACE_GPU_PRESENT_DIRECT, 1.1.6): an exclusive module draws straight into TERMinator's window
 * instead of copying each frame out of the card into the frame buffer (which TERMinator then puts back on the card).
 * The module asks (want_direct: TE_OUT_DIRECT); TERMinator answers with its window and the picture's rectangle
 * (TE_IN_SURFACE, any time it changes). We make a child window of ours there -- disabled, so the mouse goes through
 * to TERMinator's window and the keyboard never leaves it -- and a swapchain on it, and each frame is scaled into it.
 * Windows (HWND) and X11; anything else (macOS, Wayland, a probe) never sends a surface, so the frame buffer goes on.
 * --------------------------------------------------------------------------------------------------------------- */

#define PRESENT_DIRECT 4                      /* TRACE_GPU_PRESENT_DIRECT */

static gpu_lock_t   g_dt_lock;                /* the pending surface, set from the input thread */
static bool         g_dt_lock_ready;
static te_surface_t g_dt_want;                /* what TERMinator last said */
static uint32_t     g_dt_want_serial, g_dt_have_serial;
static te_surface_t g_dt_have;                /* what our window is now */
static bool         g_dt_asked;               /* want_direct sent */
static WGPUSurface  g_dt_surface;
static WGPUTextureFormat g_dt_format;
static uint32_t     g_dt_w, g_dt_h;           /* configured size */
static bool         g_dt_configured;
static WGPURenderPipeline g_dt_pipeline;
static WGPUTextureFormat  g_dt_pipeline_format;
static WGPUSampler  g_dt_sampler;
static WGPUShaderModule g_dt_shader;

static const char DIRECT_WGSL[] =
    "@group(0) @binding(0) var src : texture_2d<f32>;\n"
    "@group(0) @binding(1) var smp : sampler;\n"
    "struct VO { @builtin(position) p : vec4f, @location(0) uv : vec2f };\n"
    "@vertex fn vs(@builtin(vertex_index) i : u32) -> VO {\n"
    "    let q = vec2f(f32((i << 1u) & 2u), f32(i & 2u));\n"
    "    var o : VO; o.p = vec4f(q * 2.0 - 1.0, 0.0, 1.0); o.uv = vec2f(q.x, 1.0 - q.y); return o;\n"
    "}\n"
    "@fragment fn fs(v : VO) -> @location(0) vec4f { return vec4f(textureSampleLevel(src, smp, v.uv, 0.0).rgb, 1.0); }\n";

void gpu_set_surface(const void *payload, size_t length)
{
    te_surface_t s;
    if (!g_dt_lock_ready)
        return;
    memset(&s, 0, sizeof(s));
    memcpy(&s, payload, length < sizeof(s) ? length : sizeof(s));
    GPU_LOCK(&g_dt_lock);
    g_dt_want = s;
    g_dt_want_serial++;
    GPU_UNLOCK(&g_dt_lock);
}

#ifdef _WIN32
/* Our child window lives on a thread of its own with a message loop: a window whose parent is in another process
 * shares that process's input queue, so it must answer messages promptly whatever the module is doing. */
#define WM_DT_CREATE  (WM_APP + 1)
#define WM_DT_DESTROY (WM_APP + 2)
static HANDLE g_dt_thread, g_dt_done;
static DWORD  g_dt_tid;
static HWND   g_dt_hwnd;
static char   g_dt_dpi_note[200];   /* what dt_main found about DPI, logged once by dt_window_make (that thread logs) */
static bool   g_dt_dpi_logged;

/* After making the child window: does it have TERMinator's DPI, and did it land on the rectangle we were given?
 * (Both in device pixels. A mismatch is what an unaware process looks like at 125%-250%: offset, oversized, blurry.) */
static void dt_dpi_check(HWND parent, const te_surface_t *s, bool ctx_set)
{
    typedef UINT (WINAPI *dpi_t)(HWND);
    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    dpi_t dpi_for = user32 ? (dpi_t)(void *)GetProcAddress(user32, "GetDpiForWindow") : NULL;
    UINT mine = 0, theirs = 0;
    RECT r;
    int x = 0, y = 0, w = 0, h = 0;
    bool ok;
    if (GetWindowRect(g_dt_hwnd, &r)) {
        MapWindowPoints(NULL, parent, (POINT *)&r, 2);
        x = r.left; y = r.top; w = r.right - r.left; h = r.bottom - r.top;
    }
    if (dpi_for) {
        mine = dpi_for(g_dt_hwnd);
        theirs = dpi_for(parent);
    }
    ok = ctx_set && mine == theirs && x == s->x && y == s->y && w == (int)s->width && h == (int)s->height;
    snprintf(g_dt_dpi_note, sizeof(g_dt_dpi_note),
             "TRACE GPU: direct window %s: dpi %u (TERMinator's %u), DPI context %s, at %d,%d %dx%d (asked %d,%d %ux%u)",
             ok ? "ok" : "DPI MISMATCH", mine, theirs, ctx_set ? "copied" : "NOT copied", x, y, w, h,
             s->x, s->y, s->width, s->height);
}

static LRESULT CALLBACK dt_proc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    if (msg == WM_ERASEBKGND)
        return 1;
    if (msg == WM_NCHITTEST)
        return HTTRANSPARENT;
    return DefWindowProcW(hwnd, msg, wp, lp);
}

static DWORD WINAPI dt_main(void *param)
{
    MSG msg;
    (void)param;
    PeekMessageW(&msg, NULL, 0, 0, PM_NOREMOVE);    /* the queue exists before we say we're ready */
    SetEvent(g_dt_done);
    while (GetMessageW(&msg, NULL, 0, 0) > 0) {
        if (msg.hwnd == NULL && msg.message == WM_DT_CREATE) {
            HWND parent = (HWND)msg.lParam;
            const te_surface_t *s = (const te_surface_t *)msg.wParam;
            WNDCLASSW wc;
            /* the same DPI awareness as TERMinator's window, so the rectangle means the same pixels to both */
            typedef void *(WINAPI *get_ctx_t)(HWND);
            typedef void *(WINAPI *set_ctx_t)(void *);
            HMODULE user32 = GetModuleHandleW(L"user32.dll");
            get_ctx_t get_ctx = user32 ? (get_ctx_t)(void *)GetProcAddress(user32, "GetWindowDpiAwarenessContext") : NULL;
            set_ctx_t set_ctx = user32 ? (set_ctx_t)(void *)GetProcAddress(user32, "SetThreadDpiAwarenessContext") : NULL;
            bool ctx_set = false;
            if (get_ctx && set_ctx) {
                void *want = get_ctx(parent);
                ctx_set = want != NULL && set_ctx(want) != NULL;   /* (returns the old context, NULL if refused) */
            }
            memset(&wc, 0, sizeof(wc));
            wc.lpfnWndProc = dt_proc;
            wc.hInstance = GetModuleHandleW(NULL);
            wc.lpszClassName = L"TRACEDirect";
            RegisterClassW(&wc);                        /* (fails harmlessly the second time) */
            g_dt_hwnd = CreateWindowExW(WS_EX_NOACTIVATE, L"TRACEDirect", L"", WS_CHILD | WS_DISABLED | WS_CLIPSIBLINGS,
                                        s->x, s->y, s->width, s->height, parent, NULL, wc.hInstance, NULL);
            if (g_dt_hwnd) {
                SetWindowPos(g_dt_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                if (!g_dt_dpi_logged)
                    dt_dpi_check(parent, s, ctx_set);
            }
            SetEvent(g_dt_done);
            continue;
        }
        if (msg.hwnd == NULL && msg.message == WM_DT_DESTROY) {
            if (g_dt_hwnd)
                DestroyWindow(g_dt_hwnd);
            g_dt_hwnd = NULL;
            SetEvent(g_dt_done);
            continue;
        }
        DispatchMessageW(&msg);
    }
    return 0;
}

static bool dt_window_make(const te_surface_t *s)
{
    if (!g_dt_thread) {
        g_dt_done = CreateEventW(NULL, FALSE, FALSE, NULL);
        g_dt_thread = CreateThread(NULL, 0, dt_main, NULL, 0, &g_dt_tid);
        if (!g_dt_thread || WaitForSingleObject(g_dt_done, 2000) != WAIT_OBJECT_0)
            return false;
    }
    PostThreadMessageW(g_dt_tid, WM_DT_CREATE, (WPARAM)s, (LPARAM)(UINT_PTR)s->handle);
    if (WaitForSingleObject(g_dt_done, 2000) != WAIT_OBJECT_0 || g_dt_hwnd == NULL)
        return false;
    if (!g_dt_dpi_logged && g_dt_dpi_note[0]) {
        g_dt_dpi_logged = true;
        if (H && H->log)
            H->log(g_dt_dpi_note);
    }
    return true;
}

static void dt_window_place(const te_surface_t *s)
{
    if (g_dt_hwnd)
        SetWindowPos(g_dt_hwnd, HWND_TOP, s->x, s->y, s->width, s->height,
                     SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS | (s->width > 0 ? SWP_SHOWWINDOW : SWP_HIDEWINDOW));
}

static void dt_window_drop(void)
{
    if (g_dt_thread && g_dt_hwnd) {
        PostThreadMessageW(g_dt_tid, WM_DT_DESTROY, 0, 0);
        WaitForSingleObject(g_dt_done, 2000);
    }
}

static WGPUSurface dt_surface_make(void)
{
    WGPUSurfaceSourceWindowsHWND src;
    WGPUSurfaceDescriptor desc;
    memset(&src, 0, sizeof(src));
    src.chain.sType = WGPUSType_SurfaceSourceWindowsHWND;
    src.hinstance = GetModuleHandleW(NULL);
    src.hwnd = g_dt_hwnd;
    memset(&desc, 0, sizeof(desc));
    desc.nextInChain = &src.chain;
    return wgpuInstanceCreateSurface(g_instance, &desc);
}

#define DT_KIND TE_SURFACE_HWND

#elif defined(__linux__)
/* X11 through libX11, opened by hand like the wgpu library (a Linux without X still runs, without this). Our window
 * selects no events, so the pointer's go on up to TERMinator's window; it never takes the focus. Wayland: TERMinator
 * sends no surface (Avalonia runs on X11, or XWayland). */
typedef struct _XDisplay XDisplay;
static void *g_x11;
static XDisplay *g_dt_dpy;
static unsigned long g_dt_xwin;
static XDisplay *(*p_XOpenDisplay)(const char *);
static int (*p_XInitThreads)(void);
static unsigned long (*p_XCreateSimpleWindow)(XDisplay *, unsigned long, int, int, unsigned, unsigned, unsigned,
                                              unsigned long, unsigned long);
static int (*p_XMapRaised)(XDisplay *, unsigned long);
static int (*p_XUnmapWindow)(XDisplay *, unsigned long);
static int (*p_XMoveResizeWindow)(XDisplay *, unsigned long, int, int, unsigned, unsigned);
static int (*p_XDestroyWindow)(XDisplay *, unsigned long);
static int (*p_XFlush)(XDisplay *);

static bool dt_x11_load(void)
{
    if (g_x11)
        return true;
    g_x11 = dlopen("libX11.so.6", RTLD_NOW | RTLD_LOCAL);
    if (!g_x11)
        return false;
    *(void **)&p_XOpenDisplay = dlsym(g_x11, "XOpenDisplay");
    *(void **)&p_XInitThreads = dlsym(g_x11, "XInitThreads");
    *(void **)&p_XCreateSimpleWindow = dlsym(g_x11, "XCreateSimpleWindow");
    *(void **)&p_XMapRaised = dlsym(g_x11, "XMapRaised");
    *(void **)&p_XUnmapWindow = dlsym(g_x11, "XUnmapWindow");
    *(void **)&p_XMoveResizeWindow = dlsym(g_x11, "XMoveResizeWindow");
    *(void **)&p_XDestroyWindow = dlsym(g_x11, "XDestroyWindow");
    *(void **)&p_XFlush = dlsym(g_x11, "XFlush");
    if (!p_XOpenDisplay || !p_XInitThreads || !p_XCreateSimpleWindow || !p_XMapRaised || !p_XUnmapWindow
        || !p_XMoveResizeWindow || !p_XDestroyWindow || !p_XFlush) {
        dlclose(g_x11);
        g_x11 = NULL;
        return false;
    }
    p_XInitThreads();     /* (the Vulkan driver may talk to the display from its own threads) */
    return true;
}

static bool dt_window_make(const te_surface_t *s)
{
    if (!dt_x11_load())
        return false;
    if (!g_dt_dpy)
        g_dt_dpy = p_XOpenDisplay(NULL);
    if (!g_dt_dpy)
        return false;
    g_dt_xwin = p_XCreateSimpleWindow(g_dt_dpy, (unsigned long)s->handle, s->x, s->y,
                                      (unsigned)(s->width > 0 ? s->width : 1), (unsigned)(s->height > 0 ? s->height : 1),
                                      0, 0, 0);
    if (!g_dt_xwin)
        return false;
    p_XMapRaised(g_dt_dpy, g_dt_xwin);
    p_XFlush(g_dt_dpy);
    return true;
}

static void dt_window_place(const te_surface_t *s)
{
    if (!g_dt_dpy || !g_dt_xwin)
        return;
    if (s->width > 0 && s->height > 0) {
        p_XMoveResizeWindow(g_dt_dpy, g_dt_xwin, s->x, s->y, (unsigned)s->width, (unsigned)s->height);
        p_XMapRaised(g_dt_dpy, g_dt_xwin);
    } else
        p_XUnmapWindow(g_dt_dpy, g_dt_xwin);
    p_XFlush(g_dt_dpy);
}

static void dt_window_drop(void)
{
    if (g_dt_dpy && g_dt_xwin) {
        p_XDestroyWindow(g_dt_dpy, g_dt_xwin);
        p_XFlush(g_dt_dpy);
    }
    g_dt_xwin = 0;
}

static WGPUSurface dt_surface_make(void)
{
    WGPUSurfaceSourceXlibWindow src;
    WGPUSurfaceDescriptor desc;
    memset(&src, 0, sizeof(src));
    src.chain.sType = WGPUSType_SurfaceSourceXlibWindow;
    src.display = g_dt_dpy;
    src.window = g_dt_xwin;
    memset(&desc, 0, sizeof(desc));
    desc.nextInChain = &src.chain;
    return wgpuInstanceCreateSurface(g_instance, &desc);
}

#define DT_KIND TE_SURFACE_X11

#else   /* macOS: no surface from TERMinator (it shows these frames through an IOSurface of its own) */
static bool dt_window_make(const te_surface_t *s) { (void)s; return false; }
static void dt_window_place(const te_surface_t *s) { (void)s; }
static void dt_window_drop(void) { }
static WGPUSurface dt_surface_make(void) { return NULL; }
#define DT_KIND 0xFFFFFFFFu
#endif

static void dt_surface_drop(void)
{
    if (g_dt_surface) {
        if (g_dt_configured)
            wgpuSurfaceUnconfigure(g_dt_surface);
        wgpuSurfaceRelease(g_dt_surface);
    }
    g_dt_surface = NULL;
    g_dt_configured = false;
}

static void dt_drop_all(void)
{
    dt_surface_drop();
    dt_window_drop();
    memset(&g_dt_have, 0, sizeof(g_dt_have));
    if (g_dt_pipeline)
        wgpuRenderPipelineRelease(g_dt_pipeline);
    if (g_dt_shader)
        wgpuShaderModuleRelease(g_dt_shader);
    if (g_dt_sampler)
        wgpuSamplerRelease(g_dt_sampler);
    g_dt_pipeline = NULL;
    g_dt_shader = NULL;
    g_dt_sampler = NULL;
}

/* (Re)configures the swapchain at w x h: a plain (not sRGB) format, so the module's values reach the screen as they
 * do through the frame buffer; mailbox where there is one, so a hidden window never holds the module up. */
static bool dt_configure(uint32_t w, uint32_t h)
{
    WGPUSurfaceCapabilities caps;
    WGPUSurfaceConfiguration cfg;
    WGPUPresentMode mode = WGPUPresentMode_Fifo;
    WGPUTextureFormat format = WGPUTextureFormat_Undefined;

    memset(&caps, 0, sizeof(caps));
    if (wgpuSurfaceGetCapabilities(g_dt_surface, g_adapter, &caps) != WGPUStatus_Success)
        return false;
    for (size_t i = 0; i < caps.formatCount && format == WGPUTextureFormat_Undefined; i++)
        if (caps.formats[i] == WGPUTextureFormat_BGRA8Unorm || caps.formats[i] == WGPUTextureFormat_RGBA8Unorm)
            format = caps.formats[i];
    for (size_t i = 0; i < caps.presentModeCount; i++)
        if (caps.presentModes[i] == WGPUPresentMode_Mailbox)
            mode = WGPUPresentMode_Mailbox;
    if (mode != WGPUPresentMode_Mailbox)
        for (size_t i = 0; i < caps.presentModeCount; i++)
            if (caps.presentModes[i] == WGPUPresentMode_Immediate)
                mode = WGPUPresentMode_Immediate;
    wgpuSurfaceCapabilitiesFreeMembers(caps);
    if (format == WGPUTextureFormat_Undefined)
        return false;
    memset(&cfg, 0, sizeof(cfg));
    cfg.device = g_device;
    cfg.format = format;
    cfg.usage = WGPUTextureUsage_RenderAttachment;
    cfg.width = w;
    cfg.height = h;
    cfg.alphaMode = WGPUCompositeAlphaMode_Auto;
    cfg.presentMode = mode;
    error_scope_begin();
    wgpuSurfaceConfigure(g_dt_surface, &cfg);
    if (!error_scope_end("direct present: the swapchain"))
        return false;
    g_dt_format = format;
    g_dt_w = w;
    g_dt_h = h;
    g_dt_configured = true;
    return true;
}

static WGPURenderPipeline dt_pipeline(void)
{
    WGPURenderPipelineDescriptor desc;
    WGPUFragmentState fragment;
    WGPUColorTargetState target;

    if (g_dt_pipeline && g_dt_pipeline_format == g_dt_format)
        return g_dt_pipeline;
    if (g_dt_pipeline)
        wgpuRenderPipelineRelease(g_dt_pipeline);
    g_dt_pipeline = NULL;
    if (!g_dt_shader) {
        WGPUShaderSourceWGSL source;
        WGPUShaderModuleDescriptor sdesc;
        memset(&source, 0, sizeof(source));
        source.chain.sType = WGPUSType_ShaderSourceWGSL;
        source.code = str(DIRECT_WGSL);
        memset(&sdesc, 0, sizeof(sdesc));
        sdesc.nextInChain = &source.chain;
        g_dt_shader = wgpuDeviceCreateShaderModule(g_device, &sdesc);
    }
    if (!g_dt_sampler) {
        WGPUSamplerDescriptor sd;
        memset(&sd, 0, sizeof(sd));
        sd.addressModeU = sd.addressModeV = sd.addressModeW = WGPUAddressMode_ClampToEdge;
        sd.magFilter = sd.minFilter = WGPUFilterMode_Linear;
        sd.mipmapFilter = WGPUMipmapFilterMode_Nearest;
        sd.lodMaxClamp = 1.0f;
        sd.maxAnisotropy = 1;
        g_dt_sampler = wgpuDeviceCreateSampler(g_device, &sd);
    }
    if (!g_dt_shader || !g_dt_sampler)
        return NULL;
    memset(&target, 0, sizeof(target));
    target.format = g_dt_format;
    target.writeMask = WGPUColorWriteMask_All;
    memset(&fragment, 0, sizeof(fragment));
    fragment.module = g_dt_shader;
    fragment.entryPoint = str("fs");
    fragment.targetCount = 1;
    fragment.targets = &target;
    memset(&desc, 0, sizeof(desc));
    desc.vertex.module = g_dt_shader;
    desc.vertex.entryPoint = str("vs");
    desc.primitive.topology = WGPUPrimitiveTopology_TriangleList;
    desc.primitive.frontFace = WGPUFrontFace_CCW;
    desc.primitive.cullMode = WGPUCullMode_None;
    desc.multisample.count = 1;
    desc.multisample.mask = 0xFFFFFFFF;
    desc.fragment = &fragment;
    error_scope_begin();
    g_dt_pipeline = wgpuDeviceCreateRenderPipeline(g_device, &desc);
    if (!error_scope_end("direct present: the blit")) {
        if (g_dt_pipeline)
            wgpuRenderPipelineRelease(g_dt_pipeline);
        g_dt_pipeline = NULL;
    }
    g_dt_pipeline_format = g_dt_format;
    return g_dt_pipeline;
}

/* Brings our window and swapchain to what TERMinator last said. True when there's somewhere to present. */
static bool dt_update(void)
{
    te_surface_t want;
    uint32_t serial;

    if (!g_dt_lock_ready)
        return false;
    GPU_LOCK(&g_dt_lock);
    want = g_dt_want;
    serial = g_dt_want_serial;
    GPU_UNLOCK(&g_dt_lock);
    if (serial != g_dt_have_serial) {
        g_dt_have_serial = serial;
        if (want.kind != DT_KIND || want.handle == 0) {
            if (g_dt_have.kind != 0)
                dt_drop_all();
        } else if (g_dt_have.kind == 0 || g_dt_have.handle != want.handle) {
            char line[160];
            if (g_dt_have.kind != 0)
                dt_drop_all();
            if (dt_window_make(&want) && (g_dt_surface = dt_surface_make()) != NULL) {
                g_dt_have = want;
                snprintf(line, sizeof(line), "TRACE GPU: presenting straight into the window (%dx%d)", want.width,
                         want.height);
            } else {
                dt_drop_all();
                snprintf(line, sizeof(line), "TRACE GPU: can't present into the window; through the frame buffer");
            }
            if (H && H->log)
                H->log(line);
        } else {
            dt_window_place(&want);
            g_dt_have = want;
        }
    }
    if (g_dt_have.kind == 0 || g_dt_surface == NULL || g_dt_have.width <= 0 || g_dt_have.height <= 0)
        return false;
    if (!g_dt_configured || g_dt_w != (uint32_t)g_dt_have.width || g_dt_h != (uint32_t)g_dt_have.height) {
        if (g_dt_configured)
            wgpuSurfaceUnconfigure(g_dt_surface);
        g_dt_configured = false;
        if (!dt_configure((uint32_t)g_dt_have.width, (uint32_t)g_dt_have.height))
            return false;
    }
    return dt_pipeline() != NULL;
}

/* Scales the screen texture into the swapchain's next image (in g_encoder, before the submit). Returns the texture
 * to present after the submit, or NULL (then the frame goes through the frame buffer as before). */
static WGPUTexture dt_draw(object_t *screen)
{
    WGPUSurfaceTexture st;
    WGPUTextureView dst;
    WGPUBindGroupLayout layout;
    WGPUBindGroupEntry entries[2];
    WGPUBindGroupDescriptor bdesc;
    WGPUBindGroup group;
    WGPURenderPassColorAttachment attachment;
    WGPURenderPassDescriptor pdesc;
    WGPURenderPassEncoder pass;

    memset(&st, 0, sizeof(st));
    wgpuSurfaceGetCurrentTexture(g_dt_surface, &st);
    if (st.status != WGPUSurfaceGetCurrentTextureStatus_SuccessOptimal
        && st.status != WGPUSurfaceGetCurrentTextureStatus_SuccessSuboptimal) {
        if (st.texture)
            wgpuTextureRelease(st.texture);
        if (st.status == WGPUSurfaceGetCurrentTextureStatus_Outdated
            || st.status == WGPUSurfaceGetCurrentTextureStatus_Lost)
            g_dt_configured = false;      /* configured again next frame */
        return NULL;
    }
    dst = wgpuTextureCreateView(st.texture, NULL);
    layout = wgpuRenderPipelineGetBindGroupLayout(g_dt_pipeline, 0);
    memset(entries, 0, sizeof(entries));
    entries[0].binding = 0;
    entries[0].textureView = screen->view;
    entries[1].binding = 1;
    entries[1].sampler = g_dt_sampler;
    memset(&bdesc, 0, sizeof(bdesc));
    bdesc.layout = layout;
    bdesc.entryCount = 2;
    bdesc.entries = entries;
    group = wgpuDeviceCreateBindGroup(g_device, &bdesc);
    ensure_encoder();
    memset(&attachment, 0, sizeof(attachment));
    attachment.view = dst;
    attachment.depthSlice = WGPU_DEPTH_SLICE_UNDEFINED;
    attachment.loadOp = WGPULoadOp_Clear;
    attachment.storeOp = WGPUStoreOp_Store;
    memset(&pdesc, 0, sizeof(pdesc));
    pdesc.colorAttachmentCount = 1;
    pdesc.colorAttachments = &attachment;
    pass = wgpuCommandEncoderBeginRenderPass(g_encoder, &pdesc);
    wgpuRenderPassEncoderSetPipeline(pass, g_dt_pipeline);
    wgpuRenderPassEncoderSetBindGroup(pass, 0, group, 0, NULL);
    wgpuRenderPassEncoderDraw(pass, 3, 1, 0, 0);
    wgpuRenderPassEncoderEnd(pass);
    wgpuRenderPassEncoderRelease(pass);
    wgpuBindGroupRelease(group);
    if (layout)
        wgpuBindGroupLayoutRelease(layout);
    wgpuTextureViewRelease(dst);
    return st.texture;
}

HOST_FN(host_gpu_present)
{
    int32_t flags = args[0].of.i32;
    object_t *screen;
    frame_slot_t *f;
    uint32_t stride;
    uint64_t needed;
    WGPUTexelCopyTextureInfo source;
    WGPUTexelCopyBufferInfo destination;
    WGPUExtent3D size;
    WGPUBufferMapCallbackInfo map;
    WGPUTexture direct = NULL;
    UNUSED_ARGS;

    if (!enter())
        return NULL;
    screen = get(g_screen, H_TEXTURE);
    if (screen == NULL) {
        set_error_text("gpu_present: ask for the screen with gpu_screen first");
        leave();
        return NULL;
    }
    end_pass();

    /* The slot this frame goes out through. If the card is still on the frame that used it last (two behind), wait
     * for that one: the module may get at most FRAME_SLOTS frames ahead of what's shown. */
    f = &g_frames[g_frame_next];
    if (f->state == 1)
        wait_frame(f);
    if (f->state == 2)
        finish_frame(f, true);

    /* The GPU copies the picture into a buffer we can read; rows are padded to 256 bytes, as WebGPU requires */
    stride = ((uint32_t)screen->width * 4 + 255) & ~255u;
    needed = (uint64_t)stride * screen->height;
    if (!frame_buffers(f, needed)) {
        set_error_text("gpu_present: no room to read the picture back");
        leave();
        return NULL;
    }

    ensure_encoder();
    f->times_used = 0;
    if (g_has_timestamps && g_times_used != 0 && f->times != NULL) {
        /* only the slots timed this frame: resolving a query that was never written is undefined (D3D12 and
         * Vulkan), and NVIDIA's Vulkan driver loses the device over it (found 2026-11-04, RTX 5070 Ti). Each run of used slots
         * [i, j) is resolved into slot i's 256-byte cell (a resolve's offset must be a multiple of 256; the run's
         * 16 bytes a slot end before cell j, the next run's earliest start) and copied into the frame's buffer at
         * i * 16, where finish_frame reads it. */
        for (uint32_t i = 0; i < TIME_SLOTS;) {
            if (!(g_times_used & (1u << i))) {
                i++;
                continue;
            }
            uint32_t j = i;
            while (j < TIME_SLOTS && (g_times_used & (1u << j)))
                j++;
            wgpuCommandEncoderResolveQuerySet(g_encoder, g_queries, i * 2, (j - i) * 2, g_query_resolve, (uint64_t)i * 256);
            wgpuCommandEncoderCopyBufferToBuffer(g_encoder, g_query_resolve, (uint64_t)i * 256, f->times, (uint64_t)i * 16,
                                                 (uint64_t)(j - i) * 16);
            i = j;
        }
        f->times_used = g_times_used;
    }
    g_times_used = 0;

    /* Straight into TERMinator's window when the module asks and TERMinator has given us a place (else, or when
     * the swapchain has no image this time, through the frame buffer as always) */
    if (flags & PRESENT_DIRECT) {
        if (!g_dt_asked) {
            g_dt_asked = true;
            if (H && H->want_direct)
                H->want_direct(true);
        }
        if (dt_update())
            direct = dt_draw(screen);
    }
    if (direct == NULL) {
        memset(&source, 0, sizeof(source));
        source.texture = (WGPUTexture)screen->ptr;
        source.aspect = WGPUTextureAspect_All;
        memset(&destination, 0, sizeof(destination));
        destination.buffer = f->pixels;
        destination.layout.bytesPerRow = stride;
        destination.layout.rowsPerImage = (uint32_t)screen->height;
        size.width = (uint32_t)screen->width;
        size.height = (uint32_t)screen->height;
        size.depthOrArrayLayers = 1;
        wgpuCommandEncoderCopyTextureToBuffer(g_encoder, &source, &destination, &size);
    }
    submit();
    if (direct != NULL) {
        wgpuSurfacePresent(g_dt_surface);
        wgpuTextureRelease(direct);
    }

    f->submission = g_last_submission;
    f->width = screen->width;
    f->height = screen->height;
    f->stride = stride;
    f->flags = flags;
    f->seq = ++g_frame_seq;
    f->maps_left = (direct ? 0 : 1) + (f->times_used ? 1 : 0);
    f->state = f->maps_left > 0 ? 1 : 0;     /* (a direct frame without timings has nothing to read back) */
    f->pixels_mapped = f->times_mapped = false;
    memset(&map, 0, sizeof(map));
    map.mode = WGPUCallbackMode_AllowProcessEvents;
    map.callback = on_frame_map;
    map.userdata1 = f;
    map.userdata2 = NULL;
    if (direct == NULL)
        wgpuBufferMapAsync(f->pixels, WGPUMapMode_Read, 0, (size_t)needed, map);
    if (f->times_used) {
        map.userdata2 = (void *)1;
        wgpuBufferMapAsync(f->times, WGPUMapMode_Read, 0, TIME_SLOTS * 2 * 8, map);
    }
    g_frame_next = (g_frame_next + 1) % FRAME_SLOTS;

    if ((flags & 2) && f->state == 1)
        wait_frame(f);          /* TRACE_GPU_PRESENT_NOW: shown before we return, as version 1 always did */
    else
        collect_frames();       /* shows the frame before this one if the card has finished it */
    leave();
    return NULL;
}

bool gpu_frames_pending(void)
{
    bool pending = false;
    if (!g_lock_ready)
        return false;
    GPU_LOCK(&g_lock);
    if (g_state == 1)
        for (int i = 0; i < FRAME_SLOTS; i++)
            pending |= g_frames[i].state != 0;
    GPU_UNLOCK(&g_lock);
    return pending;
}

void gpu_poll_frames(void)
{
    if (!g_lock_ready)
        return;
    GPU_LOCK(&g_lock);
    if (g_state == 1)
        collect_frames();
    GPU_UNLOCK(&g_lock);
}

/* ---------------------------------------------------------------------------------------------------------------
 * Setting up
 * --------------------------------------------------------------------------------------------------------------- */

bool gpu_register(const gpu_host_t *host,
                  bool (*define)(const char *module, const char *name, size_t params, size_t results,
                                 wasmtime_func_callback_t cb))
{
    H = host;
    if (!g_lock_ready) {
        GPU_LOCK_INIT(&g_lock);
        g_lock_ready = true;
        GPU_LOCK_INIT(&g_dt_lock);
        g_dt_lock_ready = true;
    }
    return define("trace", "gpu_available", 0, 1, host_gpu_available)
        && define("trace", "gpu_error", 2, 1, host_gpu_error)
        && define("trace", "gpu_buffer", 2, 1, host_gpu_buffer)
        && define("trace", "gpu_buffer_write", 4, 0, host_gpu_buffer_write)
        && define("trace", "gpu_buffer_read", 4, 1, host_gpu_buffer_read)
        && define("trace", "gpu_texture", 4, 1, host_gpu_texture)
        && define("trace", "gpu_texture_write", 7, 0, host_gpu_texture_write)
        && define("trace", "gpu_sampler", 2, 1, host_gpu_sampler)
        && define("trace", "gpu_shader", 2, 1, host_gpu_shader)
        && define("trace", "gpu_render_pipeline", 4, 1, host_gpu_render_pipeline)
        && define("trace", "gpu_compute_pipeline", 2, 1, host_gpu_compute_pipeline)
        && define("trace", "gpu_bind_group", 4, 1, host_gpu_bind_group)
        && define("trace", "gpu_release", 1, 0, host_gpu_release)
        && define("trace", "gpu_screen", 2, 1, host_gpu_screen)
        && define("trace", "gpu_pass", 4, 0, host_gpu_pass)
        && define("trace", "gpu_compute_pass", 0, 0, host_gpu_compute_pass)
        && define("trace", "gpu_pipeline", 1, 0, host_gpu_pipeline)
        && define("trace", "gpu_bind", 2, 0, host_gpu_bind)
        && define("trace", "gpu_vertices", 3, 0, host_gpu_vertices)
        && define("trace", "gpu_indices", 3, 0, host_gpu_indices)
        && define("trace", "gpu_draw", 4, 0, host_gpu_draw)
        && define("trace", "gpu_draw_indexed", 5, 0, host_gpu_draw_indexed)
        && define("trace", "gpu_dispatch", 3, 0, host_gpu_dispatch)
        && define("trace", "gpu_end", 0, 0, host_gpu_end)
        && define("trace", "gpu_submit", 0, 0, host_gpu_submit)
        && define("trace", "gpu_present", 1, 0, host_gpu_present)
        /* version 2 */
        && define("trace", "gpu_features", 0, 1, host_gpu_features)
        && define("trace", "gpu_texture_mips", 5, 1, host_gpu_texture_mips)
        && define("trace", "gpu_texture_write_mip", 8, 0, host_gpu_texture_write_mip)
        && define("trace", "gpu_generate_mips", 1, 0, host_gpu_generate_mips)
        && define("trace", "gpu_sampler_ex", 4, 1, host_gpu_sampler_ex)
        && define("trace", "gpu_draw_indirect", 4, 0, host_gpu_draw_indirect)
        && define("trace", "gpu_render_pipeline_targets", 6, 1, host_gpu_render_pipeline_targets)
        && define("trace", "gpu_pass_targets", 5, 0, host_gpu_pass_targets)
        && define("trace", "gpu_viewport", 4, 0, host_gpu_viewport)
        && define("trace", "gpu_scissor", 4, 0, host_gpu_scissor)
        && define("trace", "gpu_time_pass", 1, 0, host_gpu_time_pass)
        && define("trace", "gpu_times", 2, 1, host_gpu_times)
        && define("trace", "gpu_bundle_begin", 3, 0, host_gpu_bundle_begin)
        && define("trace", "gpu_bundle_end", 0, 1, host_gpu_bundle_end)
        && define("trace", "gpu_bundle_run", 1, 0, host_gpu_bundle_run);
}

void gpu_stop(void)
{
    if (!g_lock_ready || g_state != 1)
        return;
    GPU_LOCK(&g_lock);
    end_pass();
    dt_drop_all();
    if (g_bundle)
        wgpuRenderBundleEncoderRelease(g_bundle);
    g_bundle = NULL;
    if (g_encoder)
        wgpuCommandEncoderRelease(g_encoder);
    g_encoder = NULL;
    for (int32_t i = 1; i < MAX_HANDLES; i++)
        drop(i);
    g_screen = 0;
    for (int i = 0; i < FRAME_SLOTS; i++) {
        frame_slot_t *f = &g_frames[i];
        if (f->state == 1)
            wait_frame(f);      /* shows the last frame too */
        if (f->state == 2)
            finish_frame(f, true);
        if (f->pixels)
            wgpuBufferRelease(f->pixels);
        if (f->times)
            wgpuBufferRelease(f->times);
        memset(f, 0, sizeof(*f));
    }
    for (int i = 0; i < 8; i++) {
        if (g_mip_pipelines[i])
            wgpuRenderPipelineRelease(g_mip_pipelines[i]);
        g_mip_pipelines[i] = NULL;
    }
    if (g_mip_shader)
        wgpuShaderModuleRelease(g_mip_shader);
    g_mip_shader = NULL;
    if (g_queries)
        wgpuQuerySetRelease(g_queries);
    if (g_query_resolve)
        wgpuBufferRelease(g_query_resolve);
    g_queries = NULL;
    g_query_resolve = NULL;
    if (g_queue)
        wgpuQueueRelease(g_queue);
    if (g_device)
        wgpuDeviceRelease(g_device);
    if (g_adapter)
        wgpuAdapterRelease(g_adapter);
    if (g_instance)
        wgpuInstanceRelease(g_instance);
    g_queue = NULL;
    g_device = NULL;
    g_adapter = NULL;
    g_instance = NULL;
    g_state = -1;
    GPU_UNLOCK(&g_lock);
}

#else   /* built without a GPU back end (no wgpu-native for this target): a module asks, gets 0, and draws on the CPU */

void gpu_set_surface(const void *payload, size_t length) { (void)payload; (void)length; }

static wasm_trap_t *host_gpu_unavailable(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args,
                                         size_t nargs, wasmtime_val_t *results, size_t nresults)
{
    (void)env; (void)caller; (void)args; (void)nargs;
    for (size_t i = 0; i < nresults; i++) {
        results[i].kind = WASMTIME_I32;
        results[i].of.i32 = 0;
    }
    return NULL;
}

bool gpu_register(const gpu_host_t *host,
                  bool (*define)(const char *module, const char *name, size_t params, size_t results,
                                 wasmtime_func_callback_t cb))
{
    static const struct { const char *name; int params, results; } functions[] = {
        { "gpu_available", 0, 1 }, { "gpu_error", 2, 1 }, { "gpu_buffer", 2, 1 }, { "gpu_buffer_write", 4, 0 },
        { "gpu_buffer_read", 4, 1 }, { "gpu_texture", 4, 1 }, { "gpu_texture_write", 7, 0 }, { "gpu_sampler", 2, 1 },
        { "gpu_shader", 2, 1 }, { "gpu_render_pipeline", 4, 1 }, { "gpu_compute_pipeline", 2, 1 },
        { "gpu_bind_group", 4, 1 }, { "gpu_release", 1, 0 }, { "gpu_screen", 2, 1 }, { "gpu_pass", 4, 0 },
        { "gpu_compute_pass", 0, 0 }, { "gpu_pipeline", 1, 0 }, { "gpu_bind", 2, 0 }, { "gpu_vertices", 3, 0 },
        { "gpu_indices", 3, 0 }, { "gpu_draw", 4, 0 }, { "gpu_draw_indexed", 5, 0 }, { "gpu_dispatch", 3, 0 },
        { "gpu_end", 0, 0 }, { "gpu_submit", 0, 0 }, { "gpu_present", 1, 0 },
        { "gpu_features", 0, 1 }, { "gpu_texture_mips", 5, 1 }, { "gpu_texture_write_mip", 8, 0 },
        { "gpu_generate_mips", 1, 0 }, { "gpu_sampler_ex", 4, 1 }, { "gpu_draw_indirect", 4, 0 },
        { "gpu_render_pipeline_targets", 6, 1 }, { "gpu_pass_targets", 5, 0 }, { "gpu_viewport", 4, 0 },
        { "gpu_scissor", 4, 0 }, { "gpu_time_pass", 1, 0 }, { "gpu_times", 2, 1 },
        { "gpu_bundle_begin", 3, 0 }, { "gpu_bundle_end", 0, 1 }, { "gpu_bundle_run", 1, 0 },
    };
    (void)host;
    for (size_t i = 0; i < sizeof(functions) / sizeof(functions[0]); i++)
        if (!define("trace", functions[i].name, (size_t)functions[i].params, (size_t)functions[i].results,
                    host_gpu_unavailable))
            return false;
    return true;
}

void gpu_stop(void)
{
}

bool gpu_frames_pending(void)
{
    return false;
}

void gpu_poll_frames(void)
{
}

#endif
