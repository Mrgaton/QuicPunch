#include <gio/gio.h>
#include <gio/gunixfdlist.h>
#include <signal.h>
#include <stdio.h>
#include <sys/prctl.h>
#include <unistd.h>
#include "linux_pipewire.h"
#include "linux_audio.h"
#include "linux_remote_desktop.h"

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

static GVariant *portal_request(GDBusConnection *bus, const char *interface, const char *method, const char *session,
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
    g_autoptr(GVariant) reply = g_dbus_connection_call_sync(bus, PORTAL_BUS, PORTAL_PATH, interface,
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

static guint portal_property(GDBusConnection *bus, const char *interface, const char *name, GError **error)
{
    g_autoptr(GVariant) reply = g_dbus_connection_call_sync(bus, PORTAL_BUS, PORTAL_PATH,
        "org.freedesktop.DBus.Properties", "Get", g_variant_new("(ss)", interface, name),
        G_VARIANT_TYPE("(v)"), G_DBUS_CALL_FLAGS_NONE, 3000, NULL, error);
    if (!reply) return 0;
    g_autoptr(GVariant) value = NULL;
    g_variant_get(reply, "(v)", &value);
    return g_variant_is_of_type(value, G_VARIANT_TYPE_UINT32) ? g_variant_get_uint32(value) : 0;
}

static void parent_lifetime(gpointer data)
{
    pid_t parent = GPOINTER_TO_INT(data);
    if (prctl(PR_SET_PDEATHSIG, SIGKILL) != 0 || getppid() != parent) _exit(1);
}

static void session_closed(GDBusConnection *connection, const gchar *sender, const gchar *path,
                           const gchar *interface, const gchar *signal, GVariant *parameters, gpointer data)
{
    g_main_loop_quit(data);
}

// Tells QuicNet what the person chose, so that it knows which monitor may be controlled and with which devices.
static void report_stream(GVariant *properties, guint devices)
{
    guint type = 0;
    gint x = 0, y = 0, width = 0, height = 0;
    const char *output = "";
    g_variant_lookup(properties, "source_type", "u", &type);
    g_variant_lookup(properties, "position", "(ii)", &x, &y);
    g_variant_lookup(properties, "size", "(ii)", &width, &height);
    g_variant_lookup(properties, "mapping_id", "&s", &output);
    fprintf(stderr, "QUICNET-STREAM %u %d %d %d %d %u %s\n", type, x, y, width, height, devices, output);
    fflush(stderr);
}

static int capture(GDBusConnection *bus, guint sources, guint devices, guint fps, GError **error)
{
    GVariantBuilder options;
    g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
    g_autofree char *session_token = g_uuid_string_random();
    g_strdelimit(session_token, "-", '_');
    g_variant_builder_add(&options, "{sv}", "session_handle_token", g_variant_new_string(session_token));
    // With RemoteDesktop the same question of the system covers the picture, the mouse and the keyboard.
    const char *owner = devices ? REMOTE_DESKTOP : SCREENCAST;
    g_autoptr(GVariant) created = portal_request(bus, owner, "CreateSession", NULL, &options, error);
    if (!created) return 1;
    const char *session = NULL;
    if (!g_variant_lookup(created, "session_handle", "&s", &session) || !g_variant_is_object_path(session)) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_INVALID_DATA, "El portal no devolvió una sesión.");
        return 1;
    }

    if (devices) {
        g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
        g_variant_builder_add(&options, "{sv}", "types", g_variant_new_uint32(devices));
        g_autoptr(GVariant) allowed = portal_request(bus, REMOTE_DESKTOP, "SelectDevices", session, &options, error);
        if (!allowed) return 1;
    }
    g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
    g_variant_builder_add(&options, "{sv}", "types", g_variant_new_uint32(sources));
    g_autoptr(GVariant) selected = portal_request(bus, SCREENCAST, "SelectSources", session, &options, error);
    if (!selected) return 1;
    g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
    g_autoptr(GVariant) started = portal_request(bus, owner, "Start", session, &options, error);
    if (!started) return 1;
    g_autoptr(GVariant) streams = g_variant_lookup_value(started, "streams", G_VARIANT_TYPE("a(ua{sv})"));
    if (!streams || g_variant_n_children(streams) != 1) {
        g_set_error_literal(error, G_IO_ERROR, G_IO_ERROR_INVALID_DATA, "No se recibió una fuente de PipeWire.");
        return 1;
    }
    guint node;
    g_autoptr(GVariant) properties = NULL;
    g_variant_get_child(streams, 0, "(u@a{sv})", &node, &properties);
    guint granted = 0;
    if (devices) g_variant_lookup(started, "devices", "u", &granted);
    report_stream(properties, granted & devices);

    g_autoptr(GUnixFDList) fds = NULL;
    g_autoptr(GVariant) remote = g_dbus_connection_call_with_unix_fd_list_sync(bus, PORTAL_BUS, PORTAL_PATH,
        SCREENCAST, "OpenPipeWireRemote", g_variant_new("(oa{sv})", session, NULL), G_VARIANT_TYPE("(h)"),
        G_DBUS_CALL_FLAGS_NONE, 5000, NULL, &fds, NULL, error);
    if (!remote) return 1;
    int index;
    g_variant_get(remote, "(h)", &index);
    int fd = fds ? g_unix_fd_list_get(fds, index, error) : -1;
    if (fd < 0) return 1;
    guint64 value;
    g_autofree char *serial = g_variant_lookup(properties, "pipewire-serial", "t", &value)
        ? g_strdup_printf("%" G_GUINT64_FORMAT, value) : NULL;
    GMainLoop *loop = g_main_loop_new(NULL, FALSE);
    g_dbus_connection_signal_subscribe(bus, PORTAL_BUS, SESSION, "Closed",
        session, NULL, G_DBUS_SIGNAL_FLAGS_NONE, session_closed, loop, NULL);
    if (granted & devices) listen_remote_input(bus, session, node, granted & devices);
    return stream_video(fd, node, serial, fps, loop, error) ? 0 : 1;
}

static int sound(gboolean check)
{
    g_autoptr(GError) error = NULL;
    if (!load_pipewire())
        g_set_error_literal(&error, G_IO_ERROR, G_IO_ERROR_NOT_FOUND, "No se encuentra la biblioteca PipeWire del escritorio (libpipewire-0.3).");
    const gboolean done = !error && share_audio(getppid(), check, &error);
    if (error) fprintf(stderr, "%s\n", error->message);
    return done ? 0 : 1;
}

// quicnet-screencast <fps> [--control] | --check | --audio | --check-audio | --version
int main(int argc, char **argv)
{
    const char *command = argc >= 2 ? argv[1] : "";
    if (argc == 2 && g_str_equal(command, "--version")) {
        puts("QuicNet ScreenCast 3");
        return 0;
    }
    const gboolean check = argc == 2 && g_str_equal(command, "--check"),
        check_audio = argc == 2 && g_str_equal(command, "--check-audio"),
        audio = check_audio || (argc == 2 && g_str_equal(command, "--audio")),
        control = argc == 3 && g_str_equal(argv[2], "--control");
    guint64 fps = check || audio ? 30 : g_ascii_strtoull(command, NULL, 10);
    if (argc != (control ? 3 : 2) || fps < 1 || fps > 144) return 2;
    parent_lifetime(GINT_TO_POINTER(getppid()));
    if (audio) _exit(sound(check_audio)); // The PipeWire thread is still running.
    g_autoptr(GError) error = NULL;
    g_autoptr(GDBusConnection) bus = g_bus_get_sync(G_BUS_TYPE_SESSION, NULL, &error);
    guint sources = bus ? portal_property(bus, SCREENCAST, "AvailableSourceTypes", &error) & 3 : 0;
    if (!sources) {
        fprintf(stderr, "%s\n", "El escritorio no ofrece el portal de captura de pantalla.");
        return 1;
    }
    if (!load_pipewire()) {
        fprintf(stderr, "%s\n", "No se encuentra la biblioteca PipeWire del escritorio (libpipewire-0.3).");
        return 1;
    }
    // Keyboard 1, pointer 2. Not every desktop has this portal.
    guint devices = check || control ? portal_property(bus, REMOTE_DESKTOP, "AvailableDeviceTypes", NULL) & 3 : 0;
    if (!(devices & 2)) devices = 0;
    if (check) {
        printf("%u\n", devices);
        return 0;
    }
    int exit_code = capture(bus, sources, devices, (guint)fps, &error);
    if (error) fprintf(stderr, "%s\n", error->message);
    _exit(exit_code); // The PipeWire and writer threads are still running.
}
