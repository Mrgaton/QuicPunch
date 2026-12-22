using System.Net.WebSockets;
using QuicNet.WebUi;

namespace QuicPunchTests;

// Stands in for the session cookie the application's own window receives.
internal static class WebUiSession
{
    internal static HttpClient SignIn(this HttpClient client, WebUiServer server)
    {
        client.DefaultRequestHeaders.Add(WebUiServer.AccessHeader, server.AccessKey);
        return client;
    }

    internal static ClientWebSocket SignIn(this ClientWebSocket socket, WebUiServer server)
    {
        socket.Options.SetRequestHeader(WebUiServer.AccessHeader, server.AccessKey);
        return socket;
    }
}
