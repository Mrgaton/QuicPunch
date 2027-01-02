using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using QuicPunch.Helpers;
using QuicNet.Vpn;

namespace QuicNet.WebUi.Modules;

internal sealed class LanApiModule
{
    internal VpnZoneWorkspace? Zones { get; set; }
    internal VpnInvitationHandler? Invitations { get; set; }

    [DllImport("libc", EntryPoint = "geteuid", SetLastError = true)]
    private static extern uint geteuid();
    [DllImport("libc")] private static extern uint getuid();
    [DllImport("libc")] private static extern uint getgid();

    public static bool IsRunningAsAdmin()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            if (OperatingSystem.IsLinux())
            {
                return Environment.UserName == "root" || geteuid() == 0;
            }
        }
        catch { }
        return false;
    }

    private static int _isRestarting = 0;

    private static string BashQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string? ResolveExecutable(string fileName)
    {
        if (File.Exists(fileName)) return Path.GetFullPath(fileName);
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir, fileName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    /// <summary>Con qué se abre QuicNet otra vez. El núcleo tiene argumentos propios que no sirven para eso.</summary>
    internal static string[]? RelaunchArguments { get; set; }

    public static async Task<bool> RestartWithAdminPrivilegesAsync()
    {
        if (Interlocked.CompareExchange(ref _isRestarting, 1, 0) != 0)
        {
            WebUiServer.LogEvent("[SYSTEM] Elevation restart already in progress.");
            return false;
        }

        try
        {
            string[] rawArgs = Environment.GetCommandLineArgs();
            string exe = Environment.ProcessPath ?? (rawArgs.Length > 0 ? rawArgs[0] : "");
            var remainingArgs = RelaunchArguments ?? (rawArgs.Length > 1 ? rawArgs.Skip(1).ToArray() : Array.Empty<string>());

            // Detect if running via dotnet host (e.g. dotnet run or dotnet QuicPunchTests.dll)
            bool isDotnetHost = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            string targetCommand;
            List<string> commandArgs = new();

            if (isDotnetHost)
            {
                targetCommand = exe;
                string entryDll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? (rawArgs.Length > 0 ? rawArgs[0] : "");
                if (!string.IsNullOrEmpty(entryDll) && File.Exists(entryDll))
                {
                    commandArgs.Add(entryDll);
                }
                commandArgs.AddRange(remainingArgs);
            }
            else
            {
                targetCommand = exe;
                commandArgs.AddRange(remainingArgs);
            }

            if (!Path.IsPathRooted(targetCommand) && !File.Exists(targetCommand))
            {
                string? resolved = ResolveExecutable(targetCommand);
                if (!string.IsNullOrEmpty(resolved)) targetCommand = resolved;
            }

            if (OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo
                {
                    FileName = targetCommand,
                    WorkingDirectory = Environment.CurrentDirectory,
                    UseShellExecute = true,
                    Verb = "runas" // Native Windows UAC elevation
                };
                foreach (string arg in commandArgs)
                {
                    psi.ArgumentList.Add(arg);
                }

                WebUiServer.LogEvent("[SYSTEM] Requesting administrator elevation (UAC)...");
                try
                {
                    QuicNet.Hosting.ForegroundPrompt.Prepare();
                    var proc = Process.Start(psi);
                    if (proc == null)
                    {
                        WebUiServer.LogEvent("[SYSTEM] Process.Start returned null for UAC elevation.");
                        Interlocked.Exchange(ref _isRestarting, 0);
                        return false;
                    }
                    return true;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
                {
                    WebUiServer.LogEvent("[SYSTEM] UAC elevation was cancelled by user.");
                    Interlocked.Exchange(ref _isRestarting, 0);
                    return false;
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                string tempDir = Path.GetTempPath();
                string scriptId = Guid.NewGuid().ToString("N");
                string scriptPath = Path.Combine(tempDir, $"qp_elevate_{scriptId}.sh");
                string readyFile = Path.Combine(tempDir, $"qp_elevate_{scriptId}.ready");
                int parentPid = Environment.ProcessId;

                string display = Environment.GetEnvironmentVariable("DISPLAY") ?? "";
                string waylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "";
                string xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "";
                string xauth = Environment.GetEnvironmentVariable("XAUTHORITY") ?? "";
                string dbus = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") ?? "";
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? (string.IsNullOrEmpty(home) ? "" : Path.Combine(home, ".config"));
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                string dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "";

                if (string.IsNullOrEmpty(xauth) && !string.IsNullOrEmpty(home) && File.Exists(Path.Combine(home, ".Xauthority")))
                {
                    xauth = Path.Combine(home, ".Xauthority");
                }

                string argsArrayCode = "";
                string argsExpansion = "";
                if (commandArgs.Count > 0)
                {
                    argsArrayCode = "CMD_ARGS=(\n" + string.Join("\n", commandArgs.Select(a => "    " + BashQuote(a))) + "\n)";
                    argsExpansion = "\"${CMD_ARGS[@]}\"";
                }

                string scriptContent = $@"#!/bin/bash
set -e

# Nothing written as root may be read or changed by other users.
umask 0077

# Propagate desktop, display and user session environment
[ -n {BashQuote(display)} ] && export DISPLAY={BashQuote(display)}
[ -n {BashQuote(waylandDisplay)} ] && export WAYLAND_DISPLAY={BashQuote(waylandDisplay)}
[ -n {BashQuote(xdgRuntime)} ] && export XDG_RUNTIME_DIR={BashQuote(xdgRuntime)}
[ -n {BashQuote(xauth)} ] && export XAUTHORITY={BashQuote(xauth)}
[ -n {BashQuote(dbus)} ] && export DBUS_SESSION_BUS_ADDRESS={BashQuote(dbus)}
[ -n {BashQuote(home)} ] && export HOME={BashQuote(home)}
[ -n {BashQuote(xdgConfig)} ] && export XDG_CONFIG_HOME={BashQuote(xdgConfig)}
[ -n {BashQuote(path)} ] && export PATH={BashQuote(path)}
[ -n {BashQuote(dotnetRoot)} ] && export DOTNET_ROOT={BashQuote(dotnetRoot)}

{argsArrayCode}

# Signal parent that root authentication succeeded
touch {BashQuote(readyFile)}

# Wait for parent process to terminate and release port 5000 and sockets (up to 5s)
for i in $(seq 1 50); do
    if ! kill -0 {parentPid} 2>/dev/null; then
        break
    fi
    sleep 0.1
done

# Clean up launcher files
rm -f {BashQuote(readyFile)}
rm -f {BashQuote(scriptPath)}

# Change directory and launch elevated application
cd {BashQuote(Environment.CurrentDirectory)}
# Files created as root go back to their owner when the application closes, or it could not open them next time.
QUICNET_DATA={BashQuote(global::QuicPunch.QuicPunch.AppDataPath)}
trap 'chown -Rh --from=0 {getuid()}:{getgid()} -- ""$QUICNET_DATA"" 2>/dev/null || true' EXIT
{BashQuote(targetCommand)} {argsExpansion} </dev/null
";

                await using (var script = new StreamWriter(new FileStream(scriptPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                })))
                    await script.WriteAsync(scriptContent).ConfigureAwait(false);

                var psi = new ProcessStartInfo
                {
                    WorkingDirectory = Environment.CurrentDirectory,
                    UseShellExecute = false
                };

                // 1. Try pkexec (GUI polkit prompt)
                if (File.Exists("/usr/bin/pkexec"))
                {
                    psi.FileName = "/usr/bin/pkexec";
                    psi.ArgumentList.Add("--keep-cwd");
                    psi.ArgumentList.Add("/bin/bash");
                    psi.ArgumentList.Add(scriptPath);
                }
                else
                {
                    // 2. Try launching inside an available graphical terminal emulator with sudo
                    string[] knownTerminals = { "/usr/bin/alacritty", "/usr/bin/foot", "/usr/bin/x-terminal-emulator", "/usr/bin/gnome-terminal", "/usr/bin/xterm" };
                    string? terminal = knownTerminals.FirstOrDefault(File.Exists);

                    if (terminal != null)
                    {
                        psi.FileName = terminal;
                        if (terminal.EndsWith("foot"))
                        {
                            psi.ArgumentList.Add("sudo");
                            psi.ArgumentList.Add("/bin/bash");
                            psi.ArgumentList.Add(scriptPath);
                        }
                        else
                        {
                            psi.ArgumentList.Add("-e");
                            psi.ArgumentList.Add("sudo");
                            psi.ArgumentList.Add("/bin/bash");
                            psi.ArgumentList.Add(scriptPath);
                        }
                    }
                    else
                    {
                        // 3. Fallback directly to sudo
                        psi.FileName = "sudo";
                        psi.ArgumentList.Add("/bin/bash");
                        psi.ArgumentList.Add(scriptPath);
                    }
                }

                WebUiServer.LogEvent("[SYSTEM] Requesting administrator authorization...");
                Process? startedProcess;
                try
                {
                    startedProcess = Process.Start(psi);
                }
                catch (Exception ex)
                {
                    WebUiServer.LogEvent($"[SYSTEM] Failed to start elevation process: {ex.Message}");
                    try { File.Delete(scriptPath); } catch { }
                    Interlocked.Exchange(ref _isRestarting, 0);
                    return false;
                }

                if (startedProcess == null)
                {
                    WebUiServer.LogEvent("[SYSTEM] Process.Start returned null for elevation.");
                    try { File.Delete(scriptPath); } catch { }
                    Interlocked.Exchange(ref _isRestarting, 0);
                    return false;
                }

                // Wait for the user to complete the authentication prompt
                var sw = Stopwatch.StartNew();
                bool authenticated = false;
                while (sw.Elapsed < TimeSpan.FromSeconds(120))
                {
                    if (File.Exists(readyFile))
                    {
                        authenticated = true;
                        break;
                    }

                    if (startedProcess.HasExited)
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        if (File.Exists(readyFile))
                        {
                            authenticated = true;
                        }
                        break;
                    }

                    await Task.Delay(150).ConfigureAwait(false);
                }

                if (!authenticated)
                {
                    WebUiServer.LogEvent("[SYSTEM] Elevation cancelled or authorization failed.");
                    try { File.Delete(scriptPath); } catch { }
                    try { File.Delete(readyFile); } catch { }
                    Interlocked.Exchange(ref _isRestarting, 0);
                    return false;
                }

                WebUiServer.LogEvent("[SYSTEM] Elevation authorized. Relaunching application...");
                return true;
            }
            else
            {
                var psi = new ProcessStartInfo
                {
                    FileName = targetCommand,
                    WorkingDirectory = Environment.CurrentDirectory,
                    UseShellExecute = true
                };
                foreach (string arg in commandArgs)
                {
                    psi.ArgumentList.Add(arg);
                }
                var proc = Process.Start(psi);
                if (proc == null)
                {
                    Interlocked.Exchange(ref _isRestarting, 0);
                    return false;
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            WebUiServer.LogEvent($"[SYSTEM] Failed to relaunch as administrator: {ex.Message}");
            Interlocked.Exchange(ref _isRestarting, 0);
            return false;
        }
    }

    public async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path == "/api/vpn/zones/invitation" && req.HttpMethod == "POST" && Zones is { } invites)
        {
            using var body = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string? code = body.RootElement.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            await WebUiContext.WriteJsonAsync(resp, JsonSerializer.SerializeToElement(invites.PreviewInvitation(code),
                WebUiContext.JsonOptionsFor(new(JsonSerializerDefaults.Web)))).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/vpn/zones/stats" && req.HttpMethod == "GET" && Zones is { } measured)
        {
            await WebUiContext.WriteJsonAsync(resp, JsonSerializer.SerializeToElement(measured.GetStats(), WebUiContext.JsonOptionsFor(new(JsonSerializerDefaults.Web)))).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/vpn/zones/config" && Zones is { } configured)
        {
            var options = WebUiContext.JsonOptionsFor(new(JsonSerializerDefaults.Web));
            if (req.HttpMethod == "GET")
            {
                var text = req.QueryString["file"] is { Length: > 0 } file ? configured.ReadNewFile(file)
                    : configured.ReadConfig(Guid.TryParse(req.QueryString["id"], out var id) ? id : Guid.Empty, req.QueryString["for"]);
                await WebUiContext.WriteJsonAsync(resp, JsonSerializer.SerializeToElement(text, options)).ConfigureAwait(false);
            }
            else if (req.HttpMethod == "POST")
            {
                using var body = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                string? Read(string name) => body.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                await WebUiContext.WriteJsonAsync(resp, JsonSerializer.SerializeToElement(configured.PreviewConfig(Read("config") ?? "", Read("file")), options)).ConfigureAwait(false);
            }
            else return false;
            return true;
        }
        if (path == "/api/vpn/zones" && Zones is { } zones)
        {
            var options = WebUiContext.JsonOptionsFor(new(JsonSerializerDefaults.Web));
            if (req.HttpMethod == "GET")
                await WebUiContext.WriteJsonAsync(resp, JsonSerializer.SerializeToElement(zones.GetView(), options)).ConfigureAwait(false);
            else if (req.HttpMethod == "POST")
            {
                using var body = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                var command = body.RootElement.Deserialize<VpnZoneCommand>(options) ?? throw new InvalidDataException("Faltan los datos de la zona.");
                var result = command.Action == "request-address" && zones.RequestAddress is { } requestAddress
                    ? await requestAddress(command.Id, command.Revision, command.Address ?? "").ConfigureAwait(false)
                    : zones.Execute(command);
                if (result.Code is { } invitation && Invitations is { } invitations && command.Identity is { } invited)
                    result = result with { Delivering = invitations.Offer(invited, zones.ZoneName(command.Id), invitation) };
                await WebUiContext.WriteJsonAsync(resp, JsonSerializer.SerializeToElement(result, options)).ConfigureAwait(false);
            }
            else return false;
            return true;
        }
        if (path == "/api/restart-as-admin" && req.HttpMethod == "POST")
        {
            bool success = await RestartWithAdminPrivilegesAsync().ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.LanApiModuleMessage2(success)).ConfigureAwait(false);
            if (success)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    WebUiServer.Instance?.Stop();
                    Environment.Exit(0);
                });
            }
            return true;
        }

        return false;
    }
}
