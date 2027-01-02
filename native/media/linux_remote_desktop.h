// Mouse and keyboard through the RemoteDesktop portal, for desktops such as GNOME and KDE that give programs no other way.
// QuicNet writes one event per line on the standard input:
//   m X Y        absolute position inside the shared picture, in the coordinates of the portal
//   b CODE DOWN  mouse button, evdev code        k CODE DOWN  key, evdev code
//   y SYM DOWN   key symbol, for text            s STEPS      wheel, positive downwards
//   h STEPS      horizontal wheel, positive to the right
#pragma once
#include <gio/gio.h>
#include <stdio.h>
#include <unistd.h>

#define REMOTE_DESKTOP "org.freedesktop.portal.RemoteDesktop"

typedef struct { GDBusConnection *bus; char *session; guint stream, devices; } RemoteInput;

static void remote_call(RemoteInput *input, const char *method, GVariant *arguments)
{
    // Nobody waits for the answer. The connection keeps the order.
    g_dbus_connection_call(input->bus, "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop", REMOTE_DESKTOP,
        method, arguments, NULL, G_DBUS_CALL_FLAGS_NONE, 2000, NULL, NULL, NULL);
}

static void remote_event(RemoteInput *input, const char *line)
{
    g_auto(GStrv) parts = g_strsplit(line, " ", 4);
    const guint count = g_strv_length(parts);
    const char kind = count >= 2 && parts[0][0] && !parts[0][1] ? parts[0][0] : 0;
    const gint64 value = count >= 2 ? g_ascii_strtoll(parts[1], NULL, 10) : 0;
    const guint32 down = count == 3 && g_str_equal(parts[2], "1");
    if (kind == 'm' && count == 3 && input->devices & 2)
        remote_call(input, "NotifyPointerMotionAbsolute", g_variant_new("(oa{sv}udd)", input->session, NULL, input->stream,
            g_ascii_strtod(parts[1], NULL), g_ascii_strtod(parts[2], NULL)));
    else if (kind == 'b' && count == 3 && input->devices & 2)
        remote_call(input, "NotifyPointerButton", g_variant_new("(oa{sv}iu)", input->session, NULL, (gint32)value, down));
    else if ((kind == 's' || kind == 'h') && count == 2 && input->devices & 2)
        remote_call(input, "NotifyPointerAxisDiscrete", g_variant_new("(oa{sv}ui)", input->session, NULL, kind == 'h' ? 1u : 0u, (gint32)value));
    else if (kind == 'k' && count == 3 && input->devices & 1)
        remote_call(input, "NotifyKeyboardKeycode", g_variant_new("(oa{sv}iu)", input->session, NULL, (gint32)value, down));
    else if (kind == 'y' && count == 3 && input->devices & 1)
        remote_call(input, "NotifyKeyboardKeysym", g_variant_new("(oa{sv}iu)", input->session, NULL, (gint32)value, down));
}

static gboolean remote_ready(GIOChannel *channel, GIOCondition condition, gpointer data)
{
    g_autofree char *line = NULL;
    gsize end = 0;
    const GIOStatus status = g_io_channel_read_line(channel, &line, NULL, &end, NULL);
    if (status == G_IO_STATUS_AGAIN) return G_SOURCE_CONTINUE;
    if (status != G_IO_STATUS_NORMAL || !line) return G_SOURCE_REMOVE; // The capture goes on without control.
    line[end] = 0;
    remote_event(data, line);
    return G_SOURCE_CONTINUE;
}

static void listen_remote_input(GDBusConnection *bus, const char *session, guint stream, guint devices)
{
    RemoteInput *input = g_new0(RemoteInput, 1);
    input->bus = bus; input->session = g_strdup(session); input->stream = stream; input->devices = devices;
    GIOChannel *channel = g_io_channel_unix_new(STDIN_FILENO);
    g_io_channel_set_encoding(channel, NULL, NULL);
    g_io_channel_set_flags(channel, G_IO_FLAG_NONBLOCK, NULL);
    g_io_add_watch(channel, G_IO_IN | G_IO_HUP, remote_ready, input);
}
