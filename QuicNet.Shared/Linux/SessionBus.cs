// El bus de la sesión (D-Bus) a través de GIO, que GTK ya necesita: avisos, bandeja, monitores encendidos e inactividad.
// Los mensajes se escriben y se leen en el formato de texto de GVariant. Sin bus o sin GIO, Shared es null.
using System.Runtime.InteropServices;
using System.Text;
using QuicPunch;

namespace QuicNet.Linux;

/// <summary>A received value: containers and variants have items, everything else a text without quotes or type.</summary>
internal sealed record BusValue(string Text, BusValue[] Items)
{
    internal long Number => long.TryParse(Text, out long number) ? number : 0;
}

/// <summary>What an exported object does. Both run on the thread of the bus and must not wait for anything slow.</summary>
/// <param name="Call">The answer is a tuple. Null reports an unknown method.</param>
internal sealed record BusObject(Func<string, BusValue[], string?> Call, Func<string, string?> Property);

internal sealed unsafe class SessionBus : IDisposable
{
    private static readonly Lazy<SessionBus?> Instance = new(Open);
    /// <summary>One connection for the whole process. The desktop takes back everything it asked for when the process ends.</summary>
    internal static SessionBus? Shared => Instance.Value;

    private readonly nint _connection, _context, _loop;

    private SessionBus(nint connection)
    {
        _connection = connection;
        _context = g_main_context_new();
        _loop = g_main_loop_new(_context, 0);
        new Thread(() =>
        {
            g_main_context_push_thread_default(_context);
            g_main_loop_run(_loop);
        }) { IsBackground = true, Name = "Session bus" }.Start();
    }

    internal static SessionBus? Open()
    {
        if (!OperatingSystem.IsLinux()) return null;
        // Without an address GIO would start a bus of its own, where nobody listens.
        string? runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")) &&
            (string.IsNullOrEmpty(runtime) || !File.Exists(Path.Combine(runtime, "bus")))) return null;
        try
        {
            nint error = 0;
            nint address = g_dbus_address_get_for_bus_sync(2, 0, ref error);
            if (address == 0) throw new IOException(TakeError(ref error));
            nint connection;
            // A connection of our own: the one GTK shares is closed and dispatched by GTK.
            try { connection = g_dbus_connection_new_for_address_sync(address, 1 | 8, 0, 0, ref error); }
            finally { g_free(address); }
            return connection == 0 ? throw new IOException(TakeError(ref error)) : new(connection);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException)
        {
            QuicPunchLog.Info("[DESKTOP] The session bus is not available: " + ex.Message);
            return null;
        }
    }

    internal string Name => Marshal.PtrToStringUTF8(g_dbus_connection_get_unique_name(_connection)) ?? "";

    internal BusValue[]? Call(string service, string path, string type, string method, string arguments = "()", int timeoutMs = 1000, bool start = false) =>
        Call(service, path, type, method, out _, arguments, timeoutMs, start);

    /// <summary>The values of the answer, or null with the reason.</summary>
    /// <param name="start">Lets the bus launch a service that is not running.</param>
    internal BusValue[]? Call(string service, string path, string type, string method, out string? failure, string arguments = "()", int timeoutMs = 1000, bool start = false)
    {
        nint error = 0, parameters = Parse(arguments);
        try
        {
            nint answer = g_dbus_connection_call_sync(_connection, service, path, type, method, parameters, 0, start ? 0u : 1u, timeoutMs, 0, ref error);
            failure = answer == 0 ? TakeError(ref error) : null;
            if (answer == 0) return null;
            try { return Read(answer).Items; }
            finally { g_variant_unref(answer); }
        }
        finally { g_variant_unref(parameters); }
    }

    internal BusValue? Property(string service, string path, string type, string name) =>
        Call(service, path, "org.freedesktop.DBus.Properties", "Get", $"({Quote(type)}, {Quote(name)})")?[0].Items[0];

    /// <summary>Only signals from the current owner of the service arrive. The handler runs on the thread of the bus.</summary>
    internal void Subscribe(string service, string path, string type, string signal, Action<BusValue[]> handler, string? firstArgument = null) => Post(() =>
        g_dbus_connection_signal_subscribe(_connection, service, type, signal, path, firstArgument, 0, &OnSignal,
            GCHandle.ToIntPtr(GCHandle.Alloc(handler)), 0));

    /// <summary>Publishes one interface of an object for as long as the connection lasts.</summary>
    internal bool Export(string path, string xml, BusObject target)
    {
        nint error = 0;
        nint node = g_dbus_node_info_new_for_xml(xml, ref error);
        if (node == 0) throw new ArgumentException(TakeError(ref error));
        // GIO keeps the pointers, not a copy: neither the table nor the description is ever released.
        nint info = Marshal.ReadIntPtr(Marshal.ReadIntPtr(node, 2 * nint.Size));
        nint* table = (nint*)NativeMemory.AllocZeroed(11, (nuint)nint.Size);
        table[0] = (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, nint, void>)&OnMethod;
        table[1] = (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint*, nint, nint>)&OnProperty;
        uint registered = 0;
        using var done = new ManualResetEventSlim();
        Post(() =>
        {
            nint failure = 0;
            registered = g_dbus_connection_register_object(_connection, path, info, (nint)table, GCHandle.ToIntPtr(GCHandle.Alloc(target)), 0, ref failure);
            if (registered == 0) QuicPunchLog.Info($"[DESKTOP] {path}: {TakeError(ref failure)}");
            done.Set();
        });
        return done.Wait(TimeSpan.FromSeconds(2)) && registered != 0;
    }

    internal void Emit(string path, string type, string signal, string arguments)
    {
        nint error = 0, parameters = Parse(arguments);
        if (g_dbus_connection_emit_signal(_connection, null, path, type, signal, parameters, ref error) == 0) TakeError(ref error);
        g_variant_unref(parameters);
    }

    internal bool RequestName(string name) =>
        Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", $"({Quote(name)}, uint32 4)")?[0].Number is 1 or 4;

    /// <summary>A text as GVariant writes it. Anything that is not plain is escaped, so it can never end the string.</summary>
    internal static string Quote(string? text)
    {
        var result = new StringBuilder("'");
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            if (rune.Value == 0) continue; // D-Bus strings cannot hold it.
            if (rune.Value is '\'' or '\\') result.Append('\\').Append((char)rune.Value);
            else if (Rune.IsControl(rune)) result.Append($"\\u{rune.Value:x4}");
            else result.Append(rune);
        }
        return result.Append('\'').ToString();
    }

    /// <summary>Closes a connection made with <see cref="Open"/>. The shared one ends with the process.</summary>
    public void Dispose()
    {
        nint error = 0;
        if (g_dbus_connection_close_sync(_connection, 0, ref error) == 0) TakeError(ref error);
        g_main_loop_quit(_loop);
    }

    private void Post(Action action) => g_main_context_invoke(_context, &OnPosted, GCHandle.ToIntPtr(GCHandle.Alloc(action)));

    private static nint Parse(string text)
    {
        nint error = 0;
        nint value = g_variant_parse(0, text, 0, 0, ref error);
        return value != 0 ? value : throw new ArgumentException($"{TakeError(ref error)}: {text}");
    }

    private static BusValue Read(nint value)
    {
        byte type = *(byte*)g_variant_get_type_string(value);
        if (type is (byte)'s' or (byte)'o' or (byte)'g') return new(Marshal.PtrToStringUTF8(g_variant_get_string(value, 0)) ?? "", []);
        if (g_variant_is_container(value) != 0)
        {
            var items = new BusValue[(int)g_variant_n_children(value)];
            for (int i = 0; i < items.Length; i++)
            {
                nint child = g_variant_get_child_value(value, (nuint)i);
                items[i] = Read(child);
                g_variant_unref(child);
            }
            return new("", items);
        }
        nint text = g_variant_print(value, 0);
        try { return new(Marshal.PtrToStringUTF8(text) ?? "", []); }
        finally { g_free(text); }
    }

    private static string TakeError(ref nint error)
    {
        if (error == 0) return "unknown error";
        string text = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? "unknown error";
        g_error_free(error);
        error = 0;
        return text;
    }

    private static string Text(nint text) => Marshal.PtrToStringUTF8(text) ?? "";

    // No exception may reach GLib: it would end the process.
    [UnmanagedCallersOnly]
    private static int OnPosted(nint data)
    {
        var handle = GCHandle.FromIntPtr(data);
        try { ((Action)handle.Target!)(); }
        catch (Exception ex) { QuicPunchLog.Recovered("Session bus", ex); }
        finally { handle.Free(); }
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void OnSignal(nint connection, nint sender, nint path, nint type, nint signal, nint parameters, nint data)
    {
        try { ((Action<BusValue[]>)GCHandle.FromIntPtr(data).Target!)(Read(parameters).Items); }
        catch (Exception ex) { QuicPunchLog.Recovered("Session bus signal", ex); }
    }

    [UnmanagedCallersOnly]
    private static void OnMethod(nint connection, nint sender, nint path, nint type, nint method, nint parameters, nint invocation, nint data)
    {
        nint answer = 0;
        try
        {
            if (((BusObject)GCHandle.FromIntPtr(data).Target!).Call(Text(method), Read(parameters).Items) is { } text) answer = Parse(text);
        }
        catch (Exception ex) { QuicPunchLog.Recovered("Session bus method", ex); }
        if (answer == 0)
        {
            g_dbus_method_invocation_return_dbus_error(invocation, "org.freedesktop.DBus.Error.Failed", "Not available");
            return;
        }
        g_dbus_method_invocation_return_value(invocation, answer);
        g_variant_unref(answer);
    }

    [UnmanagedCallersOnly]
    private static nint OnProperty(nint connection, nint sender, nint path, nint type, nint name, nint* error, nint data)
    {
        try
        {
            if (((BusObject)GCHandle.FromIntPtr(data).Target!).Property(Text(name)) is { } text) return Parse(text);
        }
        catch (Exception ex) { QuicPunchLog.Recovered("Session bus property", ex); }
        // GIO requires the error whenever there is no value.
        *error = g_error_new_literal(g_dbus_error_quark(), 0, "Not available");
        return 0;
    }

    private const string Gio = "libgio-2.0.so.0", GLib = "libglib-2.0.so.0";
    [DllImport(Gio)] private static extern nint g_dbus_address_get_for_bus_sync(int type, nint cancellable, ref nint error);
    [DllImport(Gio)] private static extern nint g_dbus_connection_new_for_address_sync(nint address, int flags, nint observer, nint cancellable, ref nint error);
    [DllImport(Gio)] private static extern nint g_dbus_connection_get_unique_name(nint connection);
    [DllImport(Gio)] private static extern int g_dbus_connection_close_sync(nint connection, nint cancellable, ref nint error);
    [DllImport(Gio)] private static extern nint g_dbus_connection_call_sync(nint connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string service, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string type, [MarshalAs(UnmanagedType.LPUTF8Str)] string method, nint parameters, nint answerType, uint flags, int timeout, nint cancellable, ref nint error);
    [DllImport(Gio)] private static extern uint g_dbus_connection_signal_subscribe(nint connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string? sender, [MarshalAs(UnmanagedType.LPUTF8Str)] string type,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string? argument, uint flags,
        delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, void> callback, nint data, nint release);
    [DllImport(Gio)] private static extern uint g_dbus_connection_register_object(nint connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint info, nint table, nint data, nint release, ref nint error);
    [DllImport(Gio)] private static extern int g_dbus_connection_emit_signal(nint connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string? destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string type, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, nint parameters, ref nint error);
    [DllImport(Gio)] private static extern nint g_dbus_node_info_new_for_xml([MarshalAs(UnmanagedType.LPUTF8Str)] string xml, ref nint error);
    [DllImport(Gio)] private static extern void g_dbus_method_invocation_return_value(nint invocation, nint value);
    [DllImport(Gio)] private static extern void g_dbus_method_invocation_return_dbus_error(nint invocation, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    [DllImport(Gio)] private static extern uint g_dbus_error_quark();
    [DllImport(GLib)] private static extern nint g_main_context_new();
    [DllImport(GLib)] private static extern void g_main_context_push_thread_default(nint context);
    [DllImport(GLib)] private static extern void g_main_context_invoke(nint context, delegate* unmanaged<nint, int> function, nint data);
    [DllImport(GLib)] private static extern nint g_main_loop_new(nint context, int running);
    [DllImport(GLib)] private static extern void g_main_loop_run(nint loop);
    [DllImport(GLib)] private static extern void g_main_loop_quit(nint loop);
    [DllImport(GLib)] private static extern nint g_variant_parse(nint type, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, nint limit, nint end, ref nint error);
    [DllImport(GLib)] private static extern nint g_variant_print(nint value, int annotate);
    [DllImport(GLib)] private static extern nint g_variant_get_type_string(nint value);
    [DllImport(GLib)] private static extern nint g_variant_get_string(nint value, nint length);
    [DllImport(GLib)] private static extern int g_variant_is_container(nint value);
    [DllImport(GLib)] private static extern nuint g_variant_n_children(nint value);
    [DllImport(GLib)] private static extern nint g_variant_get_child_value(nint value, nuint index);
    [DllImport(GLib)] private static extern void g_variant_unref(nint value);
    [DllImport(GLib)] private static extern nint g_error_new_literal(uint domain, int code, [MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    [DllImport(GLib)] private static extern void g_error_free(nint error);
    [DllImport(GLib)] private static extern void g_free(nint memory);
}
