<p align="center"><img src="QuicNet.Shared/wwwroot/quicnet-icon.png" width="96" alt=""></p>

# QuicNet and QuicPunch

**QuicNet** is a peer-to-peer app for Windows, Linux and Android: chat, calls, screen sharing with remote control, file sharing, a private network and watching videos together. There are no accounts, and your data goes straight to your contacts.

**QuicPunch** is the .NET 11 library underneath. It finds peers, crosses NATs and gives you one authenticated QUIC connection, or a Tor onion service when you want to hide your address.

![QuicNet home screen with demo contacts](doc/images/quicnet-home.png)

Downloads: <https://cdn.gato.ovh/QuicNet/>. Each platform is a single file and needs no installer.

## What it does

| Area | Details |
| --- | --- |
| **Connection** | UDP hole punching with STUN, router port mapping (PCP, NAT-PMP, UPnP), LAN discovery and signalling over public Nostr relays |
| **Privacy** | Optional Tor-only mode with v3 onion services and a separate identity |
| **Security** | TLS 1.3 with `X25519MLKEM768`, ML-DSA-65 identities, pinned certificates and permissions per contact and per feature |
| **Calls** | Opus voice; H.264, HEVC, VP9 and AV1 video through FFmpeg; screen sharing and remote control |
| **Files** | Transfers that resume, and a virtual disk to share folders for a limited time |
| **Private network** | Virtual LAN by zones, using Wintun on Windows and TUN on Linux |
| **Updates** | Signed stable and beta channels, checked on the device |

### Platform notes

- **Linux** (x64, glibc 2.38 or later): the window uses GTK 3 and WebKitGTK 4.1. FFmpeg is included, so sharing a screen needs no extra packages on X11 or Wayland. Watching a shared screen needs the QuicNet window, which uses XWayland in a Wayland session. Remote control of a Linux desktop works on X11 only.
- **Windows** (x64): watching is built in. Sharing a screen or camera uses FFmpeg, which QuicNet can install with WinGet.
- **Android** (ARM64): remote control needs the QuicNet accessibility service and whole-screen sharing.

To try QuicNet without leaving a profile behind, run it with `--temporary`. See [temporary sessions](doc/deployment/auto-updates.md).

## Use the library

```csharp
using QuicPunch;

await using var node = await QuicPunch.QuicPunch.CreateBuilder()
    .WithPeerName("Alice")
    .UsePool("my-p2p-room")     // room: only its members discover each other
    .WithPort(0)                // any free UDP port
    .WithAutoDiscovery()        // STUN and Nostr signalling
    .BuildAndStartAsync();

node.RegisterProtocol(new EchoProtocol());
Console.WriteLine($"Share this token: {node.GetWanToken()}");

// Contact a peer from its token, then open the protocol once it is available.
node.OnPeerAvailable += peer => _ = node.InitQuicConnection(EchoProtocol.Id, peer);
await node.PeerInterrogation(Console.ReadLine()!);
Console.ReadLine();

class EchoProtocol : QuicPunch.QuicPunch.IProtocolHandler
{
    public static readonly Guid Id = Guid.Parse("11111111-2222-3333-4444-555555555555");
    public Guid ProtocolId => Id;
    public string ProtocolName => "Echo";
    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

    public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { AutoFlush = true };
        await writer.WriteLineAsync("Hello!");
        Console.WriteLine($"{peer.Name}: {await reader.ReadLineAsync(ct)}");
    }
}
```

`UsePool` picks a [room](doc/discovery/nostr-signaling.md#rooms): what a node in it publishes is encrypted for its members. A new contact has no permissions: the other side approves each protocol unless it already trusts you. See the [core facade](doc/core/quicpunch-facade.md).

## Repository

| Path | Contents |
| --- | --- |
| [`QuicPunch/`](QuicPunch) | Networking library: discovery, hole punching, QUIC, Tor, identities |
| [`QuicPunch.Vpn/`](QuicPunch.Vpn) | Virtual network adapters and the privileged broker |
| [`QuicNet.Shared/`](QuicNet.Shared) | App logic shared by all platforms, and its web interface in `wwwroot/` |
| [`QuicNet/`](QuicNet) | Windows and Linux app |
| [`QuicNet.AndroidApp/`](QuicNet.AndroidApp) | Android app and the native QUIC bridge |
| [`QuicNet.Relay/`](QuicNet.Relay), [`QuicNet.Relay.Protocol/`](QuicNet.Relay.Protocol) | Self-hosted public relay ([how to run one](QuicNet.Relay/README.md)) and its client. Not used by the app yet ([design and status](doc/architecture/public-relay.md)) |
| [`native/`](native) | Native video code |
| [`QuicPunch.NativeBuilder/`](QuicPunch.NativeBuilder), [`QuicNet.ReleaseTools/`](QuicNet.ReleaseTools) | MsQuic build and release signing |
| [`QuicPunchTests/`](QuicPunchTests), [`QuicPunch.Vpn.Tests/`](QuicPunch.Vpn.Tests) | Tests |
| [`scripts/`](scripts/README.md) | Build, test and release commands |

## Develop

You need the .NET 11 SDK, PowerShell 7 and Node.js. MsQuic is built once with the [native toolchain](doc/core/post-quantum-msquic.md).

```powershell
dotnet run --project QuicPunch.NativeBuilder -c Release -- --rid win-x64   # once; linux-x64 on Linux
dotnet run --project QuicNet                          # start the app
./scripts/test.ps1 -Tests security,multiplexer        # C# suites; use "all" for every local one
npm ci; npm run test:web                              # interface logic
npm run test:browser:install; npm run test:browser    # interface in Chromium
./scripts/clean-project.ps1 -WhatIf                   # preview what cleaning removes
```

On Linux, run `bash scripts/build-native-media.sh linux-x64` first to build the video libraries.

- [Development map](doc/architecture/development-map.md): which files and tests belong to each feature
- [Documentation index](doc/README.md) and [architecture overview](doc/architecture/overview.md)
- [Testing](doc/testing/test-suite.md), [releases and updates](doc/deployment/auto-updates.md), [error reports](doc/deployment/error-reporting.md)
- [AGENTS.md](AGENTS.md): rules for people and coding agents
- [Changelog](CHANGELOG.md), and the [legacy code](https://github.com/Mrgaton/QuicPunch/tree/legacy) from before the rewrite

## License

[GNU General Public License v3](LICENSE.txt). Third-party notices for the video components are in [native/media/NOTICE.txt](native/media/NOTICE.txt). The virtual screen on Windows uses [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver), under the [MIT license](native/virtual-screen/LICENSE.txt).
