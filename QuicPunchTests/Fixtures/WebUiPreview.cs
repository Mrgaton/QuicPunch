using System.Net;
using System.Net.Sockets;
using QuicNet;

namespace QuicPunchTests.Fixtures;

// Real HTTP UI without starting a QuicPunch node or external connections.
internal static class WebUiPreview
{
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static WebUiServer Start(CancellationTokenSource shutdown)
    {
        var server = new WebUiServer(capabilities: NodeCapabilities.CreateDesktop(false), cts: shutdown, port: FreePort());
        server.Start();
        return server;
    }

    /// <param name="dataPath">Con una carpeta de datos propia añade un nodo sin iniciar, para que respondan todas las API.</param>
    internal static async Task<int> ServeAsync(string? dataPath)
    {
        using var shutdown = new CancellationTokenSource();
        if (dataPath == null) return await ServeAsync(Start(shutdown), shutdown);

        QuicPunch.QuicPunch.AppDataPath = dataPath = Path.GetFullPath(dataPath);
        using var node = new QuicPunch.QuicPunch(appDataPath: dataPath);
        using var voice = new VoiceCallHandler(node);
        using var speed = new SpeedTestHandler();
        var preferences = new AppPreferencesStore(Path.Combine(dataPath, AppPreferencesStore.FileName));
        var server = new WebUiServer(node, new ChatHandler(), voice, speed, preferences, shutdown, port: FreePort());
        server.Start();
        return await ServeAsync(server, shutdown);
    }

    private static async Task<int> ServeAsync(WebUiServer server, CancellationTokenSource shutdown)
    {
        Console.WriteLine("WEBUI-TEST-URL=" + server.CreateLaunchUrl());
        Console.Out.Flush();
        try { await Console.In.ReadLineAsync(); }
        finally { server.Stop(); shutdown.Cancel(); }
        return 0;
    }
}
