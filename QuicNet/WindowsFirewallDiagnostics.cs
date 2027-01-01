using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuicNet.Networking;

namespace QuicNet;

internal static class WindowsFirewallDiagnostics
{
    private const string Query = """
        $ErrorActionPreference = 'Stop'
        $active = @(Get-NetConnectionProfile | ForEach-Object {
            if ($_.NetworkCategory -eq 'DomainAuthenticated') { 'Domain' }
            else { [string]$_.NetworkCategory }
        })
        # A blocking rule for the program wins over any other rule, and Windows creates one when its own prompt is dismissed.
        $rules = @(if ($env:QUICNET_FIREWALL_PROGRAM) {
            Get-NetFirewallApplicationFilter -Program $env:QUICNET_FIREWALL_PROGRAM -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                Get-NetFirewallRule -PolicyStore ActiveStore |
                Where-Object { [string]$_.Enabled -eq 'True' -and [string]$_.Direction -eq 'Inbound' } |
                Where-Object { [string]($_ | Get-NetFirewallPortFilter -PolicyStore ActiveStore).Protocol -in 'UDP', 'Any' }
        })
        $profiles = @(Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object { $_.Name -in $active } | ForEach-Object {
            $name = [string]$_.Name
            $actions = @($rules | Where-Object { [string]$_.Profile -eq 'Any' -or ([string]$_.Profile -split ', ') -contains $name } | ForEach-Object { [string]$_.Action })
            @{
                name = [string]$_.Name
                enabled = [string]$_.Enabled
                defaultInboundAction = [string]$_.DefaultInboundAction
                allowInboundRules = [string]$_.AllowInboundRules
                appRule = if (!$env:QUICNET_FIREWALL_PROGRAM) { '' } elseif ($actions -contains 'Block') { 'Block' } elseif ($actions -contains 'Allow') { 'Allow' } else { 'None' }
            }
        })
        ConvertTo-Json -InputObject $profiles -Compress
        """;

    internal static async Task<HostFirewallProfile[]> ReadAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["QUICNET_FIREWALL_PROGRAM"] = Program ?? "";
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", Query })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("No se pudo consultar el firewall de Windows.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        try
        {
            await Task.WhenAll(output, process.StandardError.ReadToEndAsync(deadline.Token), process.WaitForExitAsync(deadline.Token));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Windows tardó demasiado en responder a la consulta del firewall.");
        }
        if (process.ExitCode != 0) throw new InvalidOperationException("Windows no permitió consultar la política del firewall.");

        using JsonDocument result = JsonDocument.Parse(await output);
        return result.RootElement.EnumerateArray().Select(profile => new HostFirewallProfile(
            profile.GetProperty("name").GetString() ?? "",
            profile.GetProperty("enabled").GetString() ?? "",
            profile.GetProperty("defaultInboundAction").GetString() ?? "",
            profile.GetProperty("allowInboundRules").GetString() ?? "",
            profile.GetProperty("appRule").GetString() ?? "")).ToArray();
    }

    // "dotnet.exe" hosts every .NET program, so a rule for it would open far more than QuicNet.
    private static string? Program => Environment.ProcessPath is { } path &&
        !Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? path : null;

    // The web client chooses nothing here: the rule is always for this executable, UDP only, and only on the networks in use.
    internal static async Task<HostFirewallProfile[]> AllowAsync(CancellationToken token)
    {
        var profiles = await ReadAsync(token);
        var blocked = profiles.Where(profile => profile.blocksApp).ToArray();
        if (blocked.Length == 0) return profiles;
        if (Program is not { } program) throw new InvalidOperationException("Esta compilación no puede añadir su propia regla. Permite QuicNet desde el firewall de Windows.");
        if (blocked.Any(profile => profile.allowInboundRules == "False"))
            throw new InvalidOperationException("Windows bloquea todas las conexiones entrantes. Desactiva esa opción en Seguridad de Windows → Firewall y protección de red.");

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory,
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", AllowCommand(program, blocked.Select(profile => profile.name)) }
        };
        try
        {
            QuicNet.Hosting.ForegroundPrompt.Prepare();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("No se pudo abrir la autorización de Windows.");
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException("Windows no permitió cambiar el firewall. Puede que lo gestione tu organización.");
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("Has cancelado la autorización de Windows. El firewall no ha cambiado.");
        }
        profiles = await ReadAsync(token);
        return profiles.Any(profile => profile.blocksApp)
            ? throw new InvalidOperationException("La regla se ha añadido, pero otra directiva de Windows sigue bloqueando QuicNet.")
            : profiles;
    }

    internal static string AllowCommand(string program, IEnumerable<string> profiles)
    {
        // Base64 keeps quotes and any other character of the path out of the script.
        string path = Convert.ToBase64String(Encoding.Unicode.GetBytes(program));
        string id = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(program.ToUpperInvariant())))[..16];
        string networks = string.Join(',', profiles.Where(name => name is "Domain" or "Private" or "Public"));
        return $$"""
            $ErrorActionPreference = 'Stop'
            try {
                $program = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{{path}}'))
                Get-NetFirewallApplicationFilter -Program $program -ErrorAction SilentlyContinue | Get-NetFirewallRule |
                    Where-Object { [string]$_.Direction -eq 'Inbound' -and [string]$_.Action -eq 'Block' -and [string]$_.Enabled -eq 'True' } |
                    Disable-NetFirewallRule
                Get-NetFirewallRule -Name 'QuicNet.Direct.{{id}}' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
                New-NetFirewallRule -Name 'QuicNet.Direct.{{id}}' -DisplayName 'QuicNet: conexión directa' -Direction Inbound -Action Allow -Protocol UDP -Program $program -Profile {{networks}} | Out-Null
                exit 0
            } catch { exit 1 }
            """;
    }
}
