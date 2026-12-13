using System.Runtime.InteropServices;
using System.Text.Json;
using QuicPunch.Vpn.Linux;

namespace QuicNet;

internal static partial class ElevatedStartup
{
    // Let XDG decide when the graphical session is ready. The system service runs
    // under that same UID so FUSE, the profile, audio and the session bus still work.
    private static string Request(uint uid) => $"/run/user/{uid}/quicnet-login";
    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int SetNativeEnvironment(string name, string value, int overwrite);
    private static readonly string[] SessionVariables =
    [
        "DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME", "XDG_SESSION_TYPE",
        "XDG_CURRENT_DESKTOP", "LANG", "LC_ALL", "PULSE_SERVER"
    ];

    internal static string PathUnit(uint uid) => $"""
        [Unit]
        Description=QuicNet login for UID {uid}
        [Path]
        PathChanged={Request(uid)}
        [Install]
        WantedBy=paths.target
        """;

    internal static string ServiceUnit(uint uid, string exe)
    {
        if (uid == 0 || !exe.StartsWith('/') || exe.Any(char.IsControl)) throw new InvalidDataException();
        string path = exe.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%");
        return $"""
            [Unit]
            Description=QuicNet desktop for UID {uid}
            ConditionPathExists={Request(uid)}
            PartOf=user@{uid}.service
            [Service]
            User={uid}
            ExitType=cgroup
            WorkingDirectory=~
            UMask=0077
            AmbientCapabilities=CAP_NET_ADMIN
            ExecStart=:"{path}" {Launch}
            """;
    }

    private static void ConfigureLinux(uint uid, bool enable)
    {
        string name = $"quicnet-login-{uid}.path";
        string path = "/etc/systemd/system/" + name;
        string service = Path.ChangeExtension(path, ".service");
        if (!enable)
        {
            // Stopping the path watcher doesn't terminate the current desktop session.
            if (File.Exists(path)) Run(Systemctl, "disable", "--now", name);
            File.Delete(path);
            File.Delete(service);
            Run(Systemctl, "daemon-reload");
            return;
        }
        string definition = ServiceUnit(uid, Environment.ProcessPath!);
        File.WriteAllText(service, definition + "\n");
        File.WriteAllText(path, PathUnit(uid) + "\n");
        try
        {
            Run(Systemctl, "daemon-reload");
            Run(Systemctl, "enable", "--now", name);
        }
        catch
        {
            ConfigureLinux(uid, false);
            throw;
        }
    }

    internal static async Task<bool> RequestLinuxLoginAsync()
    {
        string request = Request(getuid());
        string temp = request + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                foreach (string key in SessionVariables) json.WriteString(key, Environment.GetEnvironmentVariable(key));
                json.WriteEndObject();
            }
            File.Move(temp, request, overwrite: true);
            for (int i = 0; i < 80; i++)
            {
                await Task.Delay(100);
                if (!File.Exists(request)) return true;
            }
            File.Delete(request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WebUiServer.LogEvent("[SYSTEM] " + ex.Message);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        WebUiServer.LogEvent("[SYSTEM] systemd no ha respondido. Se inicia QuicNet con los permisos habituales.");
        return false;
    }

    internal static bool RestoreLinuxSession()
    {
        if (getuid() == 0 || !LinuxVpnAdapter.HasNetworkAdministration) return false;
        string request = Request(getuid());
        try
        {
            if (new FileInfo(request) is not { Exists: true, LinkTarget: null, Length: <= 65536 }) return false;
            using var json = JsonDocument.Parse(File.ReadAllBytes(request));
            foreach (string key in SessionVariables)
            {
                if (!json.RootElement.TryGetProperty(key, out var value) || value.GetString() is not { } text) continue;
                // GTK reads libc's environment, while .NET also maintains its own copy.
                if (SetNativeEnvironment(key, text, 1) != 0) return false;
                Environment.SetEnvironmentVariable(key, text);
            }
            File.Delete(request);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
