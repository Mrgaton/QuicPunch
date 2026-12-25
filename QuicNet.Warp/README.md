# QuicNet.Warp

Saca conexiones TCP y datagramas UDP de una aplicación .NET 11 por Cloudflare WARP, sin instalar nada ni tocar la red del equipo.

```csharp
using var http = new HttpClient();
WarpAccount account = await WarpRegistration.RegisterAsync(http, acceptTermsOfService: true); // Una sola vez.
// account.ToJson() contiene la clave privada y el token: guárdalo donde solo lo lea el usuario.

await using var warp = new WarpClient(account);
using var web = new HttpClient(warp.CreateHandler());        // HTTP y WebSocket
Stream tcp = await warp.ConnectAsync("example.com", 443);    // TCP
await using var udp = await warp.OpenUdpAsync();             // UDP
```

Para desviar todo un programa sin cambiar su código, usa `QuicNet.Warp.AddOn`.

Registrar un dispositivo acepta las [condiciones de Cloudflare](https://www.cloudflare.com/application/terms/): informa a quien use la aplicación. La API no está documentada y Cloudflare puede cambiarla.
