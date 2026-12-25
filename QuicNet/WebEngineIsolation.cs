// Deja el motor web del escritorio sin salida a la red: solo puede hablar con la interfaz local.
using System.Runtime.InteropServices;
using Photino.NET;

namespace QuicNet;

internal static class WebEngineIsolation
{
    // Un proxy que nadie atiende. Todo lo que no sea 127.0.0.1 termina ahí, también lo que el motor pide por su cuenta.
    private const string DeadProxy = "http://127.0.0.1:9";

    // Opciones de Chromium que WebView2 admite en AdditionalBrowserArguments.
    internal static readonly string[] ChromiumArguments =
    [
        "--proxy-server=" + DeadProxy,
        "--proxy-bypass-list=<-loopback>;127.0.0.1",
        "--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"",
        // WebRTC no usa el proxy para UDP. El segundo nombre es el de los motores anteriores, que ignoran el primero.
        "--webrtc-ip-handling-policy=disable_non_proxied_udp",
        "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
        "--disable-background-networking",
        "--disable-component-update",
        "--disable-domain-reliability",
        "--no-pings",
        "--disable-features=msSmartScreenProtection"
    ];

    internal static void Apply(PhotinoWindow window)
    {
        if (OperatingSystem.IsWindows()) window.SetBrowserControlInitParameters(string.Join(' ', ChromiumArguments));
        else if (OperatingSystem.IsLinux()) IsolateWebKit();
    }

    // Photino usa el contexto predeterminado de WebKitGTK, así que basta con configurarlo antes de crear la ventana.
    private static void IsolateWebKit()
    {
        nint settings = NewProxySettings(DeadProxy, ["127.0.0.1", null]);
        try { SetProxy(GetDataManager(GetDefaultContext()), CustomProxy, settings); }
        finally { FreeProxySettings(settings); }
    }

    private const int CustomProxy = 2; // WEBKIT_NETWORK_PROXY_MODE_CUSTOM
    private const string WebKit = "libwebkit2gtk-4.1.so.0";
    [DllImport(WebKit, EntryPoint = "webkit_web_context_get_default")]
    private static extern nint GetDefaultContext();
    [DllImport(WebKit, EntryPoint = "webkit_web_context_get_website_data_manager")]
    private static extern nint GetDataManager(nint context);
    [DllImport(WebKit, EntryPoint = "webkit_website_data_manager_set_network_proxy_settings")]
    private static extern void SetProxy(nint manager, int mode, nint settings);
    [DllImport(WebKit, EntryPoint = "webkit_network_proxy_settings_new")]
    private static extern nint NewProxySettings([MarshalAs(UnmanagedType.LPUTF8Str)] string proxy,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] ignored);
    [DllImport(WebKit, EntryPoint = "webkit_network_proxy_settings_free")]
    private static extern void FreeProxySettings(nint settings);
}
