# QuicNet relay

Passes encrypted traffic between two QuicNet devices that cannot reach each other directly. It cannot read it, stores none of it and never connects anywhere on behalf of its visitors. From the outside it is an ordinary HTTPS server on TCP port 443. The QuicNet app does not use relays yet.

It runs on Linux, x64 or ARM64, with about 40 MB of memory. What matters is a public address (yours or your router's) and upload speed.

## With Docker

```sh
mkdir quicnet-relay && cd quicnet-relay
docker run --rm ghcr.io/mrgaton/quicnet-relay compose > compose.yaml
echo 'RELAY_DOMAIN=auto' > .env
docker compose up -d
docker compose exec relay /quicnet-relay status
```

It starts with the computer and updates itself every six hours. On Docker Desktop (Windows and Mac) replace `network_mode: host` with `ports: ["443:443"]`, write your address or name in `RELAY_DOMAIN` and open the port on your router: there the relay cannot ask for it.

To try it without installing anything: `docker run --rm -p 443:443 ghcr.io/mrgaton/quicnet-relay`.

## Without Docker, on Linux with systemd

```sh
curl -fsSLO https://raw.githubusercontent.com/Mrgaton/QuicPunch/master/QuicNet.Relay/install.sh
sudo sh install.sh --domain auto --monthly-gb 1000
quicnet-relay status
```

It runs without root and updates itself every night. If a new version does not start, the previous one comes back. Settings are in `/etc/quicnet-relay.conf`; `sudo quicnet-relay uninstall` removes the service and keeps settings and identity.

## Settings

All are optional. Use them as environment variables, or in the JSON file named by `RELAY_CONFIG`, which also has [the finer limits](RelayOptions.cs).

| Variable | Meaning |
| --- | --- |
| `RELAY_DOMAIN` | A name that points to the relay, its public IP address, or `auto` to use the detected address. Gets a free certificate from Let's Encrypt and renews it; **setting it means you accept [their terms](https://letsencrypt.org/repository/)**. Without it the certificate is self-signed and strict networks refuse it |
| `RELAY_TOTAL_MBPS`, `RELAY_MONTHLY_GB` | Limits for the whole relay. Unlimited by default: **set the monthly one if your provider charges for traffic**. Past it, circuits drop to 128 kbit/s |
| `RELAY_CIRCUIT_MBPS`, `RELAY_SUSTAINED_MBPS` | Limit for each circuit: 20 for the first 100 MB, then 4 |
| `RELAY_ACCESS_KEY` | Only those who know it can use the relay |
| `RELAY_CONTACT` | Shown on the relay's page |
| `RELAY_PORT`, `RELAY_PUBLIC_PORT` | Port it listens on and port seen from the Internet. By default 443 for both, or 7443 inside when a router can redirect to it |
| `RELAY_OPEN_PORT` | `false` never asks the router to open the port |
| `RELAY_CERTIFICATE`, `RELAY_CERTIFICATE_KEY` | Your own certificate with its chain, in PEM. Read again when it changes |
| `RELAY_HTTP`, `RELAY_TRUSTED_PROXIES` | Without TLS, behind your own web server, and the addresses of that server |
| `RELAY_ADMIN_PORT` | Status and Prometheus metrics, only at `127.0.0.1`. 9464 by default, 0 to disable them |

`quicnet-relay status` lists under `problems` everything that needs your attention and how to solve it. The log repeats it.

### Opening the port

With a public address there is nothing to do except allowing TCP 443 in your firewall. Behind a router, the relay asks for it through UPnP and never takes a port that belongs to another device. If the router refuses, `status` shows the exact rule to create. If your provider shares one address among several customers (CGNAT), a relay at home cannot receive visitors.

### Speed

On networks that lose packets, BBR makes the difference between 6 and 80 Mbit/s. `install` enables it. With Docker, run this once on the computer:

```sh
sudo modprobe tcp_bbr && echo tcp_bbr | sudo tee /etc/modules-load.d/quicnet-relay.conf
```

### Behind Caddy or nginx

If port 443 already serves your websites, give the relay a name of its own there:

```sh
RELAY_HTTP=true
RELAY_TRUSTED_PROXIES=127.0.0.1,::1
RELAY_PORT=8080
```

```text
relay.example.org {
    reverse_proxy 127.0.0.1:8080 {
        flush_interval -1
    }
}
```

The proxy must allow WebSocket, not buffer answers and add `X-Forwarded-For`. Caddy does all three with these lines.

## What updating trusts

Both methods take the image from `ghcr.io/mrgaton/quicnet-relay` and check it against the hashes published there. Whoever controls that GitHub account controls the relays that update themselves. To decide for yourself, delete the `updater` service from `compose.yaml` or run `sudo systemctl disable --now quicnet-relay-update.timer`, and use a fixed version such as `:0.1.0`.

## Development

[Design and status](../doc/architecture/public-relay.md) · `scripts/publish-relay-image.ps1` builds and publishes the image · `scripts/test-relay-hosting.sh` tests all of the above in disposable containers.
