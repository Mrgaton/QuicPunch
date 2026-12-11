using System.Diagnostics;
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
        $profiles = @(Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object { $_.Name -in $active } | ForEach-Object {
            @{
                name = [string]$_.Name
                enabled = [string]$_.Enabled
                defaultInboundAction = [string]$_.DefaultInboundAction
                allowInboundRules = [string]$_.AllowInboundRules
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
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", Query })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("No se pudo consultar el firewall de Windows.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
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
            profile.GetProperty("allowInboundRules").GetString() ?? "")).ToArray();
    }
}
