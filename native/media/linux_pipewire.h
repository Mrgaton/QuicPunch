// Reads one PipeWire video stream and writes it as YUV4MPEG at a constant frame rate.
// libpipewire is loaded at run time: every desktop with a ScreenCast portal already has it.
#pragma once
#include <dlfcn.h>
#include <gio/gio.h>
#include <pipewire/pipewire.h>
#include <spa/param/buffers.h>
#include <spa/param/video/format-utils.h>
#include <string.h>
#include <unistd.h>

#define PIPEWIRE_FUNCTIONS(X) X(pw_init) X(pw_thread_loop_new) X(pw_thread_loop_get_loop) X(pw_thread_loop_start) \
    X(pw_thread_loop_lock) X(pw_thread_loop_unlock) X(pw_context_new) X(pw_context_connect_fd) X(pw_properties_new) \
    X(pw_stream_new) X(pw_stream_add_listener) X(pw_stream_connect) X(pw_stream_update_params) \
    X(pw_stream_dequeue_buffer) X(pw_stream_queue_buffer) X(pw_context_connect) X(pw_stream_get_node_id) \
    X(pw_properties_free) X(pw_proxy_destroy)

#define DECLARE_FUNCTION(name) __typeof__(&name) name;
static struct { PIPEWIRE_FUNCTIONS(DECLARE_FUNCTION) } pipewire;
#undef DECLARE_FUNCTION

typedef struct {
    struct pw_stream *stream;
    struct spa_hook listener;
    struct spa_video_info_raw format;
    GMainLoop *loop;
    GMutex mutex;
    GCond ready;
    guint fps, width, height;
    guint8 *frame;      // Latest I420 picture, protected by mutex.
    guint8 *converting; // Written only by the PipeWire thread.
    gsize frame_size;
    gboolean streaming;
    char *error;
} VideoStream;

static gboolean load_pipewire(void)
{
    if (pipewire.pw_init) return TRUE;
    void *library = dlopen("libpipewire-0.3.so.0", RTLD_NOW | RTLD_LOCAL);
    if (!library) return FALSE;
#define LOAD_FUNCTION(name) if (!(pipewire.name = (__typeof__(&name))dlsym(library, #name))) return FALSE;
    PIPEWIRE_FUNCTIONS(LOAD_FUNCTION)
#undef LOAD_FUNCTION
    pipewire.pw_init(NULL, NULL);
    return TRUE;
}

static void stop_stream(VideoStream *video, const char *error)
{
    g_mutex_lock(&video->mutex);
    if (error && !video->error) video->error = g_strdup(error);
    g_mutex_unlock(&video->mutex);
    g_main_loop_quit(video->loop);
}

static void stream_state(void *data, enum pw_stream_state old, enum pw_stream_state state, const char *error)
{
    VideoStream *video = data;
    if (state == PW_STREAM_STATE_STREAMING) video->streaming = TRUE;
    else if (state == PW_STREAM_STATE_ERROR) stop_stream(video, error ? error : "PipeWire cerró la captura.");
    else if (state == PW_STREAM_STATE_UNCONNECTED && video->streaming) stop_stream(video, NULL);
}

static void stream_format(void *data, uint32_t id, const struct spa_pod *param)
{
    VideoStream *video = data;
    if (!param || id != SPA_PARAM_Format || spa_format_video_raw_parse(param, &video->format) < 0) return;
    guint8 buffer[1024];
    struct spa_pod_builder builder = SPA_POD_BUILDER_INIT(buffer, sizeof(buffer));
    // Ask for mapped memory: this helper has no GPU context to import a DMA-BUF.
    const struct spa_pod *params[2] = {
        spa_pod_builder_add_object(&builder, SPA_TYPE_OBJECT_ParamBuffers, SPA_PARAM_Buffers,
            SPA_PARAM_BUFFERS_buffers, SPA_POD_CHOICE_RANGE_Int(4, 2, 8),
            SPA_PARAM_BUFFERS_dataType, SPA_POD_CHOICE_FLAGS_Int((1 << SPA_DATA_MemPtr) | (1 << SPA_DATA_MemFd))),
        spa_pod_builder_add_object(&builder, SPA_TYPE_OBJECT_ParamMeta, SPA_PARAM_Meta,
            SPA_PARAM_META_type, SPA_POD_Id(SPA_META_VideoCrop),
            SPA_PARAM_META_size, SPA_POD_Int(sizeof(struct spa_meta_region))),
    };
    pipewire.pw_stream_update_params(video->stream, params, 2);
}

// The output size is fixed by the first frame, so a window that grows is cropped and one that shrinks is padded.
static void convert_i420(VideoStream *video, const guint8 *source, gint stride, guint width, guint height)
{
    const enum spa_video_format format = video->format.format;
    const gboolean alpha_first = format == SPA_VIDEO_FORMAT_xRGB || format == SPA_VIDEO_FORMAT_ARGB ||
        format == SPA_VIDEO_FORMAT_xBGR || format == SPA_VIDEO_FORMAT_ABGR;
    const gboolean red_first = format == SPA_VIDEO_FORMAT_RGBx || format == SPA_VIDEO_FORMAT_RGBA ||
        format == SPA_VIDEO_FORMAT_xRGB || format == SPA_VIDEO_FORMAT_ARGB;
    const int r = alpha_first + (red_first ? 0 : 2), g = alpha_first + 1, b = alpha_first + (red_first ? 2 : 0);
    // Limited range, BT.709 for HD and BT.601 below, scaled by 256.
    const gboolean hd = video->height >= 720;
    const int yr = hd ? 47 : 66, yg = hd ? 157 : 129, yb = hd ? 16 : 25;
    const int ur = hd ? -26 : -38, ug = hd ? -86 : -74, vg = hd ? -102 : -94, vb = hd ? -10 : -18;
    const guint chroma_stride = video->width / 2;
    guint8 *luma = video->converting, *u = luma + (gsize)video->width * video->height,
        *v = u + (gsize)chroma_stride * (video->height / 2);
    width = MIN(width, video->width) & ~1u;
    height = MIN(height, video->height) & ~1u;
    if (width < video->width || height < video->height) {
        memset(luma, 16, (gsize)video->width * video->height);
        memset(u, 128, (gsize)chroma_stride * (video->height / 2) * 2);
    }
    for (guint y = 0; y < height; y++) {
        const guint8 *row = source + (gssize)y * stride;
        guint8 *out = luma + (gsize)y * video->width;
        for (guint x = 0; x < width; x++)
            out[x] = (guint8)(((yr * row[x * 4 + r] + yg * row[x * 4 + g] + yb * row[x * 4 + b] + 128) >> 8) + 16);
        if (y & 1) continue;
        const guint8 *next = row + stride;
        guint8 *out_u = u + (gsize)(y / 2) * chroma_stride, *out_v = v + (gsize)(y / 2) * chroma_stride;
        for (guint x = 0; x < width / 2; x++) {
            const guint at = x * 8;
            const int red = row[at + r] + row[at + 4 + r] + next[at + r] + next[at + 4 + r];
            const int green = row[at + g] + row[at + 4 + g] + next[at + g] + next[at + 4 + g];
            const int blue = row[at + b] + row[at + 4 + b] + next[at + b] + next[at + 4 + b];
            out_u[x] = (guint8)(((ur * red + ug * green + 112 * blue + 512) >> 10) + 128);
            out_v[x] = (guint8)(((112 * red + vg * green + vb * blue + 512) >> 10) + 128);
        }
    }
}

static void stream_process(void *data)
{
    VideoStream *video = data;
    struct pw_buffer *latest = NULL, *next;
    while ((next = pipewire.pw_stream_dequeue_buffer(video->stream))) {
        if (latest) pipewire.pw_stream_queue_buffer(video->stream, latest);
        latest = next;
    }
    if (!latest) return;
    struct spa_buffer *buffer = latest->buffer;
    struct spa_data *plane = &buffer->datas[0];
    guint left = 0, top = 0, width = video->format.size.width, height = video->format.size.height;
    // GNOME sends a window as a crop inside a larger picture.
    struct spa_meta_region *crop = spa_buffer_find_meta_data(buffer, SPA_META_VideoCrop, sizeof(*crop));
    if (crop && spa_meta_region_is_valid(crop) && crop->region.position.x >= 0 && crop->region.position.y >= 0 &&
        (guint64)crop->region.position.x + crop->region.size.width <= width &&
        (guint64)crop->region.position.y + crop->region.size.height <= height) {
        left = crop->region.position.x; top = crop->region.position.y;
        width = crop->region.size.width; height = crop->region.size.height;
    }
    const gint stride = plane->chunk && plane->chunk->stride ? plane->chunk->stride : (gint)video->format.size.width * 4;
    const gsize offset = plane->chunk ? plane->chunk->offset : 0;
    const gboolean usable = plane->data && plane->chunk && plane->chunk->size > 0 &&
        !(plane->chunk->flags & SPA_CHUNK_FLAG_CORRUPTED) && stride >= (gint)video->format.size.width * 4 &&
        offset + (gsize)stride * (video->format.size.height - 1) + (gsize)video->format.size.width * 4 <= plane->maxsize &&
        width >= 2 && height >= 2;
    if (usable) {
        if (!video->frame) {
            video->width = width & ~1u; video->height = height & ~1u;
            video->frame_size = (gsize)video->width * video->height * 3 / 2;
            video->converting = g_malloc(video->frame_size);
        }
        convert_i420(video, (guint8 *)plane->data + offset + (gsize)top * stride + (gsize)left * 4, stride, width, height);
        g_mutex_lock(&video->mutex);
        guint8 *previous = video->frame ? video->frame : g_malloc(video->frame_size);
        video->frame = video->converting;
        video->converting = previous;
        g_cond_signal(&video->ready);
        g_mutex_unlock(&video->mutex);
    }
    pipewire.pw_stream_queue_buffer(video->stream, latest);
}

static gboolean write_all(const void *data, gsize size)
{
    const guint8 *bytes = data;
    while (size) {
        const ssize_t count = write(STDOUT_FILENO, bytes, size);
        if (count < 0 && errno == EINTR) continue;
        if (count <= 0) return FALSE;
        bytes += count; size -= (gsize)count;
    }
    return TRUE;
}

// PipeWire only sends changes; the encoder needs a steady clock, so the last picture repeats when nothing moves.
static gpointer write_frames(gpointer data)
{
    VideoStream *video = data;
    g_mutex_lock(&video->mutex);
    while (!video->frame) g_cond_wait(&video->ready, &video->mutex);
    g_mutex_unlock(&video->mutex);
    char header[96];
    const int length = g_snprintf(header, sizeof(header), "YUV4MPEG2 W%u H%u F%u:1 Ip A1:1 C420jpeg\n",
        video->width, video->height, video->fps);
    g_autofree guint8 *output = g_malloc(video->frame_size);
    gboolean open = write_all(header, (gsize)length);
    gint64 start = g_get_monotonic_time();
    for (guint64 index = 0; open; index++) {
        const gint64 due = start + (gint64)(index * G_USEC_PER_SEC / video->fps), now = g_get_monotonic_time();
        if (due > now) g_usleep((gulong)(due - now));
        else if (now - due > G_USEC_PER_SEC) start += now - due; // Do not replay a long stall.
        g_mutex_lock(&video->mutex);
        memcpy(output, video->frame, video->frame_size);
        g_mutex_unlock(&video->mutex);
        open = write_all("FRAME\n", 6) && write_all(output, video->frame_size);
    }
    stop_stream(video, NULL);
    return NULL;
}

// Runs until the loop stops. The process exits right after, which releases the PipeWire connection.
static gboolean stream_video(int fd, guint node, const char *serial, guint fps, GMainLoop *loop, GError **error)
{
    static const struct pw_stream_events events = {
        PW_VERSION_STREAM_EVENTS, .state_changed = stream_state, .param_changed = stream_format, .process = stream_process
    };
    VideoStream *video = g_new0(VideoStream, 1);
    video->loop = loop; video->fps = fps;
    g_mutex_init(&video->mutex); g_cond_init(&video->ready);
    struct pw_thread_loop *thread = pipewire.pw_thread_loop_new("quicnet-screencast", NULL);
    struct pw_context *context = thread ? pipewire.pw_context_new(pipewire.pw_thread_loop_get_loop(thread), NULL, 0) : NULL;
    if (!context || pipewire.pw_thread_loop_start(thread) < 0) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_FAILED, "No se pudo iniciar PipeWire.");
        return FALSE;
    }
    pipewire.pw_thread_loop_lock(thread);
    struct pw_core *core = pipewire.pw_context_connect_fd(context, fd, NULL, 0);
    struct pw_properties *properties = pipewire.pw_properties_new(PW_KEY_MEDIA_TYPE, "Video",
        PW_KEY_MEDIA_CATEGORY, "Capture", PW_KEY_MEDIA_ROLE, "Screen", serial ? PW_KEY_TARGET_OBJECT : NULL, serial, NULL);
    video->stream = core ? pipewire.pw_stream_new(core, "QuicNet", properties) : NULL;
    int result = -1;
    if (video->stream) {
        pipewire.pw_stream_add_listener(video->stream, &video->listener, &events, video);
        guint8 buffer[1024];
        struct spa_pod_builder builder = SPA_POD_BUILDER_INIT(buffer, sizeof(buffer));
        const struct spa_pod *params[1] = { spa_pod_builder_add_object(&builder,
            SPA_TYPE_OBJECT_Format, SPA_PARAM_EnumFormat,
            SPA_FORMAT_mediaType, SPA_POD_Id(SPA_MEDIA_TYPE_video),
            SPA_FORMAT_mediaSubtype, SPA_POD_Id(SPA_MEDIA_SUBTYPE_raw),
            SPA_FORMAT_VIDEO_format, SPA_POD_CHOICE_ENUM_Id(9, SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRx,
                SPA_VIDEO_FORMAT_BGRA, SPA_VIDEO_FORMAT_RGBx, SPA_VIDEO_FORMAT_RGBA, SPA_VIDEO_FORMAT_xRGB,
                SPA_VIDEO_FORMAT_ARGB, SPA_VIDEO_FORMAT_xBGR, SPA_VIDEO_FORMAT_ABGR),
            SPA_FORMAT_VIDEO_size, SPA_POD_CHOICE_RANGE_Rectangle(&SPA_RECTANGLE(1920, 1080),
                &SPA_RECTANGLE(1, 1), &SPA_RECTANGLE(16384, 16384)),
            SPA_FORMAT_VIDEO_framerate, SPA_POD_CHOICE_RANGE_Fraction(&SPA_FRACTION(fps, 1),
                &SPA_FRACTION(0, 1), &SPA_FRACTION(MAX(fps, 60), 1))) };
        result = pipewire.pw_stream_connect(video->stream, PW_DIRECTION_INPUT, serial ? PW_ID_ANY : node,
            PW_STREAM_FLAG_AUTOCONNECT | PW_STREAM_FLAG_MAP_BUFFERS, params, 1);
    }
    pipewire.pw_thread_loop_unlock(thread);
    if (result < 0) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_FAILED, "No se pudo abrir la captura de PipeWire.");
        return FALSE;
    }
    g_thread_unref(g_thread_new("y4m", write_frames, video));
    g_main_loop_run(loop);
    g_mutex_lock(&video->mutex);
    if (video->error) g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_FAILED, video->error);
    g_mutex_unlock(&video->mutex);
    return !(error && *error);
}
