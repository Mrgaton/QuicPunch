// Se compila dentro de la aplicación: arranca el añadido antes de Main, sin que ella haga nada.
using System.Runtime.CompilerServices;

internal static class WarpAutoStart
{
#pragma warning disable CA2255 // Es justo para lo que sirve aquí un inicializador de módulo.
    [ModuleInitializer]
    internal static void Start()
    {
#if WARP_ACCEPT_TERMS
        const bool accept = true;
#else
        const bool accept = false;
#endif
#if WARP_NO_UDP
        const bool udp = false;
#else
        const bool udp = true;
#endif
        QuicNet.Warp.AddOn.WarpAddOn.Start(accept, new QuicNet.Warp.AddOn.WarpAddOnOptions { Udp = udp });
    }
#pragma warning restore CA2255
}
