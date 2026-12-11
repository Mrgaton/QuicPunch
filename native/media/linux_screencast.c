#include <gio/gio.h>
#include <gio/gunixfdlist.h>
#include <glib-unix.h>
#include <signal.h>
#include <stdio.h>
#include <sys/prctl.h>
#include <unistd.h>

#define PORTAL_BUS "org.freedesktop.portal.Desktop"
#define PORTAL_PATH "/org/freedesktop/portal/desktop"
#define SCREENCAST "org.freedesktop.portal.ScreenCast"
#define SESSION "org.freedesktop.portal.Session"
#define REQUEST "org.freedesktop.portal.Request"

typedef struct {
    GMainLoop *loop;
    GVariant *results;
    guint response;
} PortalRequest;

static void request_response(GDBusConnection *connection, const gchar *sender, const gchar *path,
                             const gchar *interface, const gchar *signal, GVariant *parameters, gpointer data)
{
    PortalRequest *request = data;
    g_variant_get(parameters, "(u@a{sv})", &request->response, &request->results);
    g_main_loop_quit(request->loop);
}

static gboolean request_timeout(gpointer data)
{
    g_main_loop_quit(data);
    return G_SOURCE_CONTINUE;
}

static GVariant *portal_request(GDBusConnection *bus, const char *method, const char *session,
                               GVariantBuilder *options, GError **error)
{
    g_autofree char *token = g_uuid_string_random();
    g_strdelimit(token, "-", '_');
    g_variant_builder_add(options, "{sv}", "handle_token", g_variant_new_string(token));
    g_autofree char *sender = g_strdup(g_dbus_connection_get_unique_name(bus) + 1);
    g_strdelimit(sender, ".", '_');
    g_autofree char *expected_path = g_strdup_printf(PORTAL_PATH "/request/%s/%s", sender, token);

    PortalRequest request = { .loop = g_main_loop_new(NULL, FALSE) };
    guint subscription = g_dbus_connection_signal_subscribe(bus, PORTAL_BUS, REQUEST, "Response",
        expected_path, NULL, G_DBUS_SIGNAL_FLAGS_NONE, request_response, &request, NULL);
    GVariant *arguments = session == NULL ? g_variant_new("(a{sv})", options)
        : g_str_equal(method, "Start") ? g_variant_new("(osa{sv})", session, "", options)
        : g_variant_new("(oa{sv})", session, options);
    g_autoptr(GVariant) reply = g_dbus_connection_call_sync(bus, PORTAL_BUS, PORTAL_PATH, SCREENCAST,
        method, arguments, G_VARIANT_TYPE("(o)"), G_DBUS_CALL_FLAGS_NONE, 5000, NULL, error);
    if (reply) {
        const char *reply_path = NULL;
        g_variant_get(reply, "(&o)", &reply_path);
        if (!g_str_equal(reply_path, expected_path)) {
            g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_NOT_SUPPORTED, "El portal no admite identificadores de solicitud.");
        } else {
            guint timer = g_timeout_add_seconds(75, request_timeout, request.loop);
            g_main_loop_run(request.loop);
            g_source_remove(timer);
            if (!request.results)
                g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_TIMED_OUT, "El selector del escritorio no respondió.");
            else if (request.response != 0)
                g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_CANCELLED, "Se canceló o se denegó la captura en el selector del escritorio.");
        }
    }
    g_dbus_connection_signal_unsubscribe(bus, subscription);
    g_main_loop_unref(request.loop);
    if (error && *error) g_clear_pointer(&request.results, g_variant_unref);
    return request.results;
}

static guint available_sources(GDBusConnection *bus, GError **error)
{
    g_autoptr(GVariant) reply = g_dbus_connection_call_sync(bus, PORTAL_BUS, PORTAL_PATH,
        "org.freedesktop.DBus.Properties", "Get", g_variant_new("(ss)", SCREENCAST, "AvailableSourceTypes"),
        G_VARIANT_TYPE("(v)"), G_DBUS_CALL_FLAGS_NONE, 3000, NULL, error);
    if (!reply) return 0;
    g_autoptr(GVariant) value = NULL;
    g_variant_get(reply, "(v)", &value);
    return g_variant_is_of_type(value, G_VARIANT_TYPE_UINT32) ? g_variant_get_uint32(value) & 3 : 0;
}

static gboolean has_element(const char *name)
{
    g_autoptr(GError) error = NULL;
    g_autoptr(GSubprocess) probe = g_subprocess_new(G_SUBPROCESS_FLAGS_STDOUT_SILENCE | G_SUBPROCESS_FLAGS_STDERR_SILENCE,
        &error, "gst-inspect-1.0", name, NULL);
    return probe && g_subprocess_wait_check(probe, NULL, NULL);
}

static void parent_lifetime(gpointer data)
{
    pid_t parent = GPOINTER_TO_INT(data);
    if (prctl(PR_SET_PDEATHSIG, SIGKILL) != 0 || getppid() != parent) _exit(1);
}

static void child_exited(GObject *child, GAsyncResult *completion, gpointer data)
{
    g_subprocess_wait_finish(G_SUBPROCESS(child), completion, NULL);
    g_main_loop_quit(data);
}

static void session_closed(GDBusConnection *connection, const gchar *sender, const gchar *path,
                           const gchar *interface, const gchar *signal, GVariant *parameters, gpointer data)
{
    g_subprocess_force_exit(data);
}

static int capture(GDBusConnection *bus, guint sources, guint fps, GError **error)
{
    GVariantBuilder options;
    g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
    g_autofree char *session_token = g_uuid_string_random();
    g_strdelimit(session_token, "-", '_');
    g_variant_builder_add(&options, "{sv}", "session_handle_token", g_variant_new_string(session_token));
    g_autoptr(GVariant) created = portal_request(bus, "CreateSession", NULL, &options, error);
    if (!created) return 1;
    const char *session = NULL;
    if (!g_variant_lookup(created, "session_handle", "&s", &session) || !g_variant_is_object_path(session)) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_INVALID_DATA, "El portal no devolvió una sesión.");
        return 1;
    }

    g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
    g_variant_builder_add(&options, "{sv}", "types", g_variant_new_uint32(sources));
    g_autoptr(GVariant) selected = portal_request(bus, "SelectSources", session, &options, error);
    if (!selected) return 1;
    g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
    g_autoptr(GVariant) started = portal_request(bus, "Start", session, &options, error);
    if (!started) return 1;
    g_autoptr(GVariant) streams = g_variant_lookup_value(started, "streams", G_VARIANT_TYPE("a(ua{sv})"));
    if (!streams || g_variant_n_children(streams) != 1) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_INVALID_DATA, "No se recibió una fuente de PipeWire.");
        return 1;
    }
    guint node;
    g_autoptr(GVariant) properties = NULL;
    g_variant_get_child(streams, 0, "(u@a{sv})", &node, &properties);

    g_autoptr(GUnixFDList) fds = NULL;
    g_autoptr(GVariant) remote = g_dbus_connection_call_with_unix_fd_list_sync(bus, PORTAL_BUS, PORTAL_PATH,
        SCREENCAST, "OpenPipeWireRemote", g_variant_new("(oa{sv})", session, NULL), G_VARIANT_TYPE("(h)"),
        G_DBUS_CALL_FLAGS_NONE, 5000, NULL, &fds, NULL, error);
    if (!remote) return 1;
    int index;
    g_variant_get(remote, "(h)", &index);
    int fd = fds ? g_unix_fd_list_get(fds, index, error) : -1;
    if (fd < 0) return 1;
    g_autoptr(GSubprocessLauncher) launcher = g_subprocess_launcher_new(G_SUBPROCESS_FLAGS_NONE);
    g_subprocess_launcher_take_fd(launcher, fd, 3);
    g_subprocess_launcher_set_child_setup(launcher, parent_lifetime, GINT_TO_POINTER(getpid()), NULL);
    g_autofree char *source = g_strdup_printf("path=%u", node);
    guint64 serial;
    if (g_variant_lookup(properties, "pipewire-serial", "t", &serial)) {
        g_free(g_steal_pointer(&source));
        source = g_strdup_printf("target-object=%" G_GUINT64_FORMAT, serial);
    }
    g_autofree char *caps = g_strdup_printf("video/x-raw,format=I420,framerate=%u/1", fps);
    g_autoptr(GSubprocess) child = g_subprocess_launcher_spawn(launcher, error, "gst-launch-1.0", "-q",
        "pipewiresrc", "fd=3", source, "keepalive-time=1000", "!", "queue", "leaky=downstream", "max-size-buffers=2",
        "!", "videoconvert", "!", "videorate", "!", caps, "!", "y4menc", "!", "fdsink", "fd=1", "sync=false", NULL);
    if (!child) return 1;
    g_autoptr(GMainLoop) loop = g_main_loop_new(NULL, FALSE);
    guint monitor = g_dbus_connection_signal_subscribe(bus, PORTAL_BUS, SESSION, "Closed",
        session, NULL, G_DBUS_SIGNAL_FLAGS_NONE, session_closed, child, NULL);
    g_subprocess_wait_async(child, NULL, child_exited, loop);
    g_main_loop_run(loop);
    g_dbus_connection_signal_unsubscribe(bus, monitor);
    return g_subprocess_get_successful(child) ? 0 : 1;
}

int main(int argc, char **argv)
{
    if (argc == 2 && g_str_equal(argv[1], "--version")) {
        puts("QuicNet ScreenCast 1");
        return 0;
    }
    gboolean check = argc == 2 && g_str_equal(argv[1], "--check");
    guint64 fps = argc == 2 && !check ? g_ascii_strtoull(argv[1], NULL, 10) : 30;
    if (argc != 2 || fps < 1 || fps > 144) return 2;
    parent_lifetime(GINT_TO_POINTER(getppid()));
    g_autoptr(GError) error = NULL;
    g_autoptr(GDBusConnection) bus = g_bus_get_sync(G_BUS_TYPE_SESSION, NULL, &error);
    guint sources = bus ? available_sources(bus, &error) : 0;
    if (!sources) {
        fprintf(stderr, "%s\n", "El escritorio no ofrece el portal de captura de pantalla.");
        return 1;
    }
    g_autofree char *gst = g_find_program_in_path("gst-launch-1.0");
    if (!gst || !has_element("pipewiresrc") || !has_element("y4menc")) {
        fprintf(stderr, "%s\n", "Faltan las herramientas GStreamer o sus componentes PipeWire y YUV4MPEG.");
        return 1;
    }
    if (check) return 0;
    int exit_code = capture(bus, sources, (guint)fps, &error);
    if (error) fprintf(stderr, "%s\n", error->message);
    return exit_code;
}
