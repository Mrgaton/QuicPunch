using System.Runtime.InteropServices;
using System.Text;
using QuicNet.WebUi;

namespace QuicNet;

/// <summary>How a second launch reaches the application that already owns the profile.</summary>
internal static class RunningInstance
{
    // The file holds the key that opens the local interface: readable by this user only.
    internal static void Publish(string path, string url, string accessKey)
    {
        File.Delete(path);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var writer = new StreamWriter(path, Encoding.UTF8, options);
        writer.Write(url + "\n" + accessKey);
    }

    [DllImport("user32.dll")]
    private static extern int AllowSetForegroundWindow(int processId);

    internal static async Task OpenAsync(string path, string? invitation)
    {
        try
        {
            string[] lines = File.ReadAllLines(path);
            if (lines.Length != 2 || !Uri.TryCreate(lines[0], UriKind.Absolute, out var local) ||
                local.Scheme != Uri.UriSchemeHttp || local.Host != "127.0.0.1") return;
            // Let the running window come to the front on behalf of this launch.
            if (OperatingSystem.IsWindows()) _ = AllowSetForegroundWindow(-1);
            // Loopback only: the key must never travel through a proxy.
            SocketsHttpHandler direct = new() { UseProxy = false, AllowAutoRedirect = false };
            using HttpClient client = new(direct) { Timeout = TimeSpan.FromSeconds(5) };
            using HttpRequestMessage request = new(HttpMethod.Post, new Uri(local, "api/instance/open"));
            request.Headers.Add(WebUiServer.AccessHeader, lines[1]);
            request.Content = new StringContent(invitation ?? "", Encoding.UTF8, "text/plain");
            using var response = await client.SendAsync(request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine("No se pudo avisar a QuicNet: " + ex.Message);
        }
    }
}
