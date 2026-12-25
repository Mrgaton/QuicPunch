# QuicNet.Warp.AddOn

Al añadirlo a una aplicación .NET 11, todo su TCP y UDP hacia Internet sale por Cloudflare WARP. No hay que llamar a nada, no pide administrador y no cambia la red del equipo. **Solo Windows x64**; en otros sistemas no hace nada.

```xml
<ItemGroup>
  <PackageReference Include="QuicNet.Warp.AddOn" Version="0.1.0" />
</ItemGroup>
<PropertyGroup>
  <WarpAcceptTerms>true</WarpAcceptTerms>
</PropertyGroup>
```

Arranca antes de `Main` y registra el dispositivo la primera vez. Referencia el paquete desde el proyecto del ejecutable: a través de otra biblioteca no se activa.

| Propiedad | Efecto |
| --- | --- |
| `WarpAcceptTerms` = `true` | Acepta las [condiciones de Cloudflare](https://www.cloudflare.com/application/terms/) para registrar el dispositivo. Informa a quien use la aplicación |
| `WarpUdp` = `false` | El UDP (llamadas, QUIC) sigue en directo; solo se desvía el TCP |
| `WarpAutoStart` = `false` | No arranca solo: llama tú a `WarpAddOn.Start` |

## Antes de usarlo

- El UDP por WARP usa NAT simétrico: **las conexiones directas entre equipos no funcionan en general**.
- Si WARP no responde, el tráfico **sale en directo** y solo se anota en `Trace`. `WarpAddOnOptions.FallbackToDirect = false` lo impide.
- No se desvían las conexiones entrantes, los procesos hijos, la resolución de nombres ni este equipo y la red local.
- Parchea funciones de Winsock dentro del proceso. Con Windows Defender no hubo avisos; otros antivirus no se han probado.
- Con publicación AOT se copia el `msquic.dll` de .NET. Si la aplicación publica otro, debe funcionar con `System.Net.Quic`.
- `HttpClient` solo usa HTTP/3 en AOT si el proyecto activa `Http3Support`.
