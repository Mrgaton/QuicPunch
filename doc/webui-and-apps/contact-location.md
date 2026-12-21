# Ubicación aproximada y ping de contactos

Las tarjetas de contacto muestran el RTT de QUIC cuando hay una medición. Tras perder el túnel, la última medición reciente aparece como «Último ping». No se envían sondeos para obtenerla.

La ciudad y el país salen de un catálogo integrado en `QuicNet.Geolocation`. [`LocalIpGeolocation`](../../QuicNet.Shared/Networking/LocalIpGeolocation.cs) lo consulta en memoria, sin red, descargas ni servicios en segundo plano, y conserva hasta 2048 IP en caché.

- Se da prioridad al endpoint de la conexión. Una dirección solo anunciada se identifica como tal.
- Tor, las IP privadas y las direcciones especiales no se ubican.
- Una IP puede ser de una VPN o de un operador. El resultado es una estimación: no confirma dónde está una persona ni quién es.
- Las banderas son SVG locales de [flag-icons](https://github.com/lipis/flag-icons), con licencia MIT, en `wwwroot/flags`. `scripts/vendor-country-flags.mjs` las reproduce.

El origen de los datos, su actualización y las licencias están en la [guía de QuicNet.Geolocation](../../QuicNet.Geolocation/README.md). El aviso `GEOLOCATION-NOTICE.txt` se distribuye con la aplicación.

Pruebas: C# `--test-geolocation`; Chromium `ContactSignalsBrowserTests.mjs` y `GeolocationBrowserTests.mjs`.

## Medición activa, retirada

La aplicación intentó ubicar el propio equipo con pings y traceroutes. Un único punto de medida no daba una posición fiable y exigía muchos sondeos. El motor, su laboratorio en Ajustes, `NetLocate` y `QuicNet.Geolocation.App` están en la rama [`deprecated/2026-12`](https://github.com/Mrgaton/QuicPunch/tree/deprecated/2026-12/deprecated/ping-geolocation). `--test-geolocation` comprueba que no vuelvan a la distribución.
