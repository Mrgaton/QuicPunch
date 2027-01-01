// Shares the sound of the computer without the call: every program that plays is linked to one capture stream, except
// QuicNet and its children. Recording the monitor of the speakers would send the call back to whoever is talking.
// Nothing changes for the user: each program keeps playing on its own output.
#pragma once
#include "linux_pipewire.h"
#include <spa/param/audio/format-utils.h>

typedef struct {
    uint32_t id, client;
    struct pw_proxy *proxy;
    struct spa_hook listener;
    gboolean decided, shared;
    struct AudioShare *share;
} AudioNode;

typedef struct { uint32_t id, node, order; char channel[16]; gboolean linked; } AudioPort;

typedef struct AudioShare {
    GMainLoop *loop;
    struct pw_core *core;
    struct pw_registry *registry;
    struct pw_stream *stream;
    struct spa_hook registry_listener, stream_listener, core_listener;
    GHashTable *clients, *nodes, *ports; // By PipeWire id: process, AudioNode and AudioPort.
    uint32_t left, right;                // Our own input ports.
    pid_t owner;
    gboolean sink, checking;
    int sync;
    char *error;
} AudioShare;

static pid_t parent_of(pid_t process)
{
    g_autofree char *path = g_strdup_printf("/proc/%d/stat", (int)process), *text = NULL;
    if (process <= 1 || !g_file_get_contents(path, &text, NULL, NULL)) return 0;
    const char *after = strrchr(text, ')'); // The name of the program may contain anything.
    int parent = 0;
    return after && sscanf(after + 1, " %*c %d", &parent) == 1 ? parent : 0;
}

static gboolean belongs_to(pid_t process, pid_t owner)
{
    for (int depth = 0; process > 1 && depth < 64; depth++, process = parent_of(process))
        if (process == owner) return TRUE;
    return FALSE;
}

static void audio_link(AudioShare *share, AudioPort *port, uint32_t input)
{
    char output_node[16], output_port[16], input_node[16], input_port[16];
    g_snprintf(output_node, sizeof(output_node), "%u", port->node);
    g_snprintf(output_port, sizeof(output_port), "%u", port->id);
    g_snprintf(input_node, sizeof(input_node), "%u", pipewire.pw_stream_get_node_id(share->stream));
    g_snprintf(input_port, sizeof(input_port), "%u", input);
    struct pw_properties *properties = pipewire.pw_properties_new(PW_KEY_LINK_OUTPUT_NODE, output_node,
        PW_KEY_LINK_OUTPUT_PORT, output_port, PW_KEY_LINK_INPUT_NODE, input_node, PW_KEY_LINK_INPUT_PORT, input_port, NULL);
    // The link disappears with either port or with this process.
    pw_core_create_object(share->core, "link-factory", PW_TYPE_INTERFACE_Link, PW_VERSION_LINK, &properties->dict, 0);
    pipewire.pw_properties_free(properties);
}

// Which ear hears a channel: 1 left, 2 right, 3 both.
static int audio_side(const AudioPort *port)
{
    const char *name = port->channel;
    if (!strcmp(name, "MONO") || !strcmp(name, "FC") || !strcmp(name, "RC") || !strcmp(name, "LFE")) return 3;
    const size_t length = strlen(name);
    if (length && name[length - 1] == 'L') return 1;
    if (length && name[length - 1] == 'R') return 2;
    return port->order % 2 ? 2 : 1;
}

static void audio_connect(AudioShare *share)
{
    if (!share->left || !share->right) return;
    GHashTableIter iterator;
    gpointer value;
    g_hash_table_iter_init(&iterator, share->ports);
    while (g_hash_table_iter_next(&iterator, NULL, &value)) {
        AudioPort *port = value;
        const AudioNode *node = g_hash_table_lookup(share->nodes, GUINT_TO_POINTER(port->node));
        if (port->linked || !node || !node->shared) continue;
        port->linked = TRUE;
        const int side = audio_side(port);
        if (side & 1) audio_link(share, port, share->left);
        if (side & 2) audio_link(share, port, share->right);
    }
}

static void audio_node_info(void *data, const struct pw_node_info *info)
{
    AudioNode *node = data;
    if (node->decided || !info->props) return;
    node->decided = TRUE;
    AudioShare *share = node->share;
    const char *process = spa_dict_lookup(info->props, PW_KEY_APP_PROCESS_ID);
    // PulseAudio programs connect through pipewire-pulse, so the connection does not say who they are but their node does.
    const pid_t declared = process ? atoi(process) : 0,
        connected = GPOINTER_TO_INT(g_hash_table_lookup(share->clients, GUINT_TO_POINTER(node->client)));
    // A link group is an effect, a loopback or an echo canceller. It repeats what other programs play, the call included.
    node->shared = !spa_dict_lookup(info->props, PW_KEY_NODE_LINK_GROUP) && (declared > 0 || connected > 0) &&
        !belongs_to(declared, share->owner) && !belongs_to(connected, share->owner);
    audio_connect(share);
}

static void audio_node_free(gpointer data)
{
    AudioNode *node = data;
    spa_hook_remove(&node->listener);
    pipewire.pw_proxy_destroy(node->proxy);
    g_free(node);
}

static void audio_global(void *data, uint32_t id, uint32_t permissions, const char *type, uint32_t version, const struct spa_dict *properties)
{
    static const struct pw_node_events events = { PW_VERSION_NODE_EVENTS, .info = audio_node_info };
    AudioShare *share = data;
    if (!properties) return;
    if (!strcmp(type, PW_TYPE_INTERFACE_Client)) {
        const char *process = spa_dict_lookup(properties, PW_KEY_SEC_PID);
        if (process) g_hash_table_insert(share->clients, GUINT_TO_POINTER(id), GINT_TO_POINTER(atoi(process)));
    }
    else if (!strcmp(type, PW_TYPE_INTERFACE_Node)) {
        const char *media = spa_dict_lookup(properties, PW_KEY_MEDIA_CLASS), *client = spa_dict_lookup(properties, PW_KEY_CLIENT_ID);
        if (!media) return;
        if (g_str_has_prefix(media, "Audio/Sink") || g_str_has_prefix(media, "Audio/Duplex")) share->sink = TRUE;
        if (share->checking || strcmp(media, "Stream/Output/Audio")) return;
        AudioNode *node = g_new0(AudioNode, 1);
        node->id = id; node->share = share; node->client = client ? (uint32_t)atoi(client) : 0;
        node->proxy = pw_registry_bind(share->registry, id, type, PW_VERSION_NODE, 0);
        if (!node->proxy) { g_free(node); return; }
        pw_node_add_listener((struct pw_node *)node->proxy, &node->listener, &events, node);
        g_hash_table_insert(share->nodes, GUINT_TO_POINTER(id), node);
    }
    else if (!share->checking && !strcmp(type, PW_TYPE_INTERFACE_Port)) {
        const char *owner = spa_dict_lookup(properties, PW_KEY_NODE_ID), *direction = spa_dict_lookup(properties, PW_KEY_PORT_DIRECTION),
            *channel = spa_dict_lookup(properties, PW_KEY_AUDIO_CHANNEL), *order = spa_dict_lookup(properties, PW_KEY_PORT_ID);
        if (!owner || !direction) return;
        const uint32_t node = (uint32_t)atoi(owner);
        if (!strcmp(direction, "in")) {
            if (node != pipewire.pw_stream_get_node_id(share->stream) || !channel) return;
            if (!strcmp(channel, "FL")) share->left = id;
            else if (!strcmp(channel, "FR")) share->right = id;
        } else {
            AudioPort *port = g_new0(AudioPort, 1);
            port->id = id; port->node = node; port->order = order ? (uint32_t)atoi(order) : 0;
            g_strlcpy(port->channel, channel ? channel : "", sizeof(port->channel));
            g_hash_table_insert(share->ports, GUINT_TO_POINTER(id), port);
        }
        audio_connect(share);
    }
}

static void audio_global_remove(void *data, uint32_t id)
{
    AudioShare *share = data;
    g_hash_table_remove(share->clients, GUINT_TO_POINTER(id));
    g_hash_table_remove(share->nodes, GUINT_TO_POINTER(id));
    g_hash_table_remove(share->ports, GUINT_TO_POINTER(id));
}

static void audio_stop(AudioShare *share, const char *error)
{
    if (error && !share->error) share->error = g_strdup(error);
    g_main_loop_quit(share->loop);
}

static void audio_state(void *data, enum pw_stream_state old, enum pw_stream_state state, const char *error)
{
    if (state == PW_STREAM_STATE_ERROR) audio_stop(data, error ? error : "PipeWire cerró la captura de sonido.");
}

static void audio_process(void *data)
{
    AudioShare *share = data;
    struct pw_buffer *buffer;
    while ((buffer = pipewire.pw_stream_dequeue_buffer(share->stream))) {
        const struct spa_data *samples = &buffer->buffer->datas[0];
        gboolean written = TRUE;
        if (samples->data && samples->chunk && samples->chunk->offset <= samples->maxsize) {
            const uint32_t size = MIN(samples->chunk->size, samples->maxsize - samples->chunk->offset) & ~3u;
            written = write_all((const guint8 *)samples->data + samples->chunk->offset, size);
        }
        pipewire.pw_stream_queue_buffer(share->stream, buffer);
        if (!written) { audio_stop(share, NULL); return; }
    }
}

static void audio_core_done(void *data, uint32_t id, int sequence)
{
    AudioShare *share = data;
    if (share->checking && id == PW_ID_CORE && sequence == share->sync) audio_stop(share, NULL);
}

static void audio_core_error(void *data, uint32_t id, int sequence, int result, const char *message)
{
    // A program may close while it is being linked. Only losing the connection ends the capture.
    if (id == PW_ID_CORE && result == -EPIPE) audio_stop(data, "Se cerró el servidor de sonido.");
}

static gboolean audio_check_timeout(gpointer data)
{
    audio_stop(data, "El servidor de sonido no respondió.");
    return G_SOURCE_REMOVE;
}

// Signed 16-bit stereo at 48 kHz on the standard output, until the reader closes it.
static gboolean share_audio(pid_t owner, gboolean checking, GError **error)
{
    static const struct pw_registry_events registry_events = {
        PW_VERSION_REGISTRY_EVENTS, .global = audio_global, .global_remove = audio_global_remove };
    static const struct pw_stream_events stream_events = {
        PW_VERSION_STREAM_EVENTS, .state_changed = audio_state, .process = audio_process };
    static const struct pw_core_events core_events = {
        PW_VERSION_CORE_EVENTS, .done = audio_core_done, .error = audio_core_error };
    AudioShare *share = g_new0(AudioShare, 1);
    share->loop = g_main_loop_new(NULL, FALSE);
    share->owner = owner; share->checking = checking;
    share->clients = g_hash_table_new(NULL, NULL);
    share->nodes = g_hash_table_new_full(NULL, NULL, NULL, audio_node_free);
    share->ports = g_hash_table_new_full(NULL, NULL, NULL, g_free);
    struct pw_thread_loop *thread = pipewire.pw_thread_loop_new("quicnet-screen-audio", NULL);
    struct pw_context *context = thread ? pipewire.pw_context_new(pipewire.pw_thread_loop_get_loop(thread), NULL, 0) : NULL;
    if (!context || pipewire.pw_thread_loop_start(thread) < 0) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_FAILED, "No se pudo iniciar PipeWire.");
        return FALSE;
    }
    pipewire.pw_thread_loop_lock(thread);
    share->core = pipewire.pw_context_connect(context, NULL, 0);
    int result = share->core ? 0 : -1;
    if (share->core) {
        pw_core_add_listener(share->core, &share->core_listener, &core_events, share);
        if (!checking) {
            // Without automatic connection the desktop does not attach the stream to a microphone.
            struct pw_properties *properties = pipewire.pw_properties_new(PW_KEY_MEDIA_TYPE, "Audio", PW_KEY_MEDIA_CATEGORY, "Capture",
                PW_KEY_MEDIA_ROLE, "Screen", PW_KEY_NODE_NAME, "quicnet-screen-audio", PW_KEY_NODE_DESCRIPTION, "QuicNet",
                PW_KEY_NODE_LATENCY, "1024/48000", PW_KEY_NODE_ALWAYS_PROCESS, "true", PW_KEY_NODE_WANT_DRIVER, "true", NULL);
            share->stream = pipewire.pw_stream_new(share->core, "QuicNet", properties);
            result = share->stream ? 0 : -1;
            if (share->stream) {
                pipewire.pw_stream_add_listener(share->stream, &share->stream_listener, &stream_events, share);
                guint8 buffer[1024];
                struct spa_pod_builder builder = SPA_POD_BUILDER_INIT(buffer, sizeof(buffer));
                const struct spa_pod *params[1] = { spa_format_audio_raw_build(&builder, SPA_PARAM_EnumFormat,
                    &SPA_AUDIO_INFO_RAW_INIT(.format = SPA_AUDIO_FORMAT_S16_LE, .rate = 48000, .channels = 2,
                        .position = { SPA_AUDIO_CHANNEL_FL, SPA_AUDIO_CHANNEL_FR })) };
                result = pipewire.pw_stream_connect(share->stream, PW_DIRECTION_INPUT, PW_ID_ANY, PW_STREAM_FLAG_MAP_BUFFERS, params, 1);
            }
        }
        share->registry = pw_core_get_registry(share->core, PW_VERSION_REGISTRY, 0);
        pw_registry_add_listener(share->registry, &share->registry_listener, &registry_events, share);
        if (checking) share->sync = pw_core_sync(share->core, PW_ID_CORE, 0);
    }
    pipewire.pw_thread_loop_unlock(thread);
    if (result < 0) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_FAILED, "No se pudo abrir la captura de sonido de PipeWire.");
        return FALSE;
    }
    if (checking) g_timeout_add_seconds(3, audio_check_timeout, share);
    g_main_loop_run(share->loop);
    if (share->error) g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_FAILED, share->error);
    else if (checking && !share->sink)
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_NOT_SUPPORTED, "El sonido de este equipo no pasa por PipeWire.");
    return !(error && *error);
}
