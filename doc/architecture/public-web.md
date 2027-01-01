# Web pública para quien no tiene QuicNet

**Investigación, sin implementar** (enero de 2027). La pregunta: cómo abrir desde un navegador cualquiera una web que está en un equipo de casa conectado a QuicNet, sin depender de una empresa como con los túneles de Cloudflare.

## El límite

Un navegador no puede [abrir una conexión TCP o QUIC sin más](https://blog.libp2p.io/docs/browser-connectivity/) ni participar en la apertura de NAT de QuicNet. Necesita una dirección pública, un nombre y un certificado. Si el equipo de casa no tiene puerto abierto, **alguien con IP pública tiene que recibir la visita**. Lo que sí se puede elegir es quién es y qué alcanza a ver.

## Opciones

| Opción | Quién recibe la visita | Qué ve | Cuándo conviene |
| --- | --- | --- | --- |
| Puerto abierto o IPv6 | El propio equipo | Nadie más | Si el router lo permite. Es lo más simple |
| **Pasarela propia** | Un VPS o un amigo con QuicNet de servidor | Quién visita, cuándo y cuánto | Lo general |
| Servicio cebolla de Tor | La red Tor | Nada | Sin servidor, para visitantes con Tor Browser |
| Túnel de una empresa | La empresa | Con TLS en su borde, el contenido | Lo que se quiere evitar |

## La idea de prestar la identidad

La propuesta inicial era un servidor con un nodo al que el cliente entrega la identidad y que deja entrar a las visitas. La parte del nodo en el servidor es correcta. **La identidad no debe entregarse**: quien la tenga puede hacerse pasar por ese equipo ante todos sus contactos, y no se puede retirar sin cambiar de identidad.

No hace falta. La pasarela tiene su propia identidad, es un contacto más, y el equipo de casa le da un único permiso nuevo: abrir la web que publica. Se retira como cualquier otro.

## Diseño recomendado

```text
navegador ──TLS──────────────────────────────────────────> servidor web de casa
              └─ pasarela: lee el nombre y reenvía ─ QuicNet ─┘
```

1. La pasarela escucha en el 443 y lee solo el nombre pedido, que [viaja sin cifrar al empezar TLS](https://www.rfc-editor.org/rfc/rfc8744.html).
2. Con ese nombre elige el contacto y reenvía los bytes por una sesión QuicNet, sin descifrarlos.
3. El certificado y su clave están en el equipo de casa. La pasarela no puede leer ni cambiar la página.

Es la misma idea que el borrador [SNIF](https://datatracker.ietf.org/doc/draft-zubov-snif/05/) del IETF. En Tailscale Funnel los nodos de entrada también [reciben el nombre y no acceden a la red del usuario](https://tailscale.com/blog/introducing-tailscale-funnel), pero son suyos, con [puertos y ancho de banda limitados](https://tailscale.com/docs/features/tailscale-funnel).

**Qué sigue pudiendo hacer la pasarela:** cortar el servicio y ver las direcciones de las visitas. Además, quien recibe el tráfico de un nombre puede pedir un certificado para él. Lo limita un registro CAA que [ate la emisión a la cuenta ACME del dueño](https://www.rfc-editor.org/rfc/rfc8657.html), que [Let's Encrypt admite](https://letsencrypt.org/docs/caa/), y se detecta vigilando la transparencia de certificados.

**Nombre.** Un dominio del usuario que apunte a la pasarela. Sin dominio, Let's Encrypt ya da [certificados para direcciones IP](https://letsencrypt.org/2026/01/15/6day-and-ip-general-availability), de unos seis días, pero la IP es la de la pasarela: el certificado sería suyo y vería el contenido.

**Varias pasarelas.** Con dos contactos como pasarela y las dos direcciones en el DNS, la caída de una no quita la web del todo. Es la parte descentralizada, y nadie más tiene que dar permiso.

**El relé público no sirve para esto.** Su regla es [no abrir conexiones a destinos pedidos](public-relay.md), y aceptar visitas anónimas cambiaría quién responde de los abusos.

## Servicio cebolla

QuicNet ya lleva Tor, así que es lo más barato de construir: no hace falta IP pública, dominio ni certificado, y la dirección es la clave. A cambio, pide Tor Browser y es más lento. Hay un modo de [un solo salto](https://blog.torproject.org/whats-new-tor-0298/), más rápido, que renuncia a ocultar el servidor y necesita un proceso de Tor aparte. La [prueba de trabajo](https://onionservices.torproject.org/technology/security/pow/) ayuda contra ataques, pero viene apagada.

## Pasos propuestos

1. Protocolo «publicar»: la pasarela abre una sesión hacia una web concreta que el equipo de casa ha declarado. Permiso nuevo, en Denegar. Nunca un destino elegido por la visita.
2. Pasarela en el núcleo de un servidor con escucha en el 443, límites por visita y por web, y lista de nombres.
3. Certificado en el equipo de casa.
4. Opción de servicio cebolla para la misma web.

Antes de construirlo hay que decidir si la pasarela será siempre de alguien conocido. Con pasarelas abiertas a cualquiera aparecen la suplantación y el contenido ilegal, que son de gestión y no de protocolo.

Sin comprobar: el rendimiento de la doble conexión (TCP de la visita sobre QUIC) y el modo de un solo salto con el Tor que se distribuye.
