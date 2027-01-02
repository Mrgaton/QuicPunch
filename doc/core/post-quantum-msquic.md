# Post-quantum QUIC with OpenSSL-backed MsQuic

QuicPunch can use an application-local `msquic.dll` on Windows x64 or `libmsquic.so` on Linux x64 and ARM64, built with the OpenSSL version pinned by MsQuic. The native patch makes TLS 1.3 offer `X25519MLKEM768` first and keeps `X25519` as the classical fallback. Peer authentication uses the ML-DSA-65 device identity; see [cryptography and security](../architecture/cryptography-and-security.md).

Another patch, `msquic-mask.patch`, hides the QUIC headers from networks that inspect them, without changing TLS; see [networks that inspect packets](connection-and-holepunch.md#networks-that-inspect-packets).

## Prerequisites

The repository has one cross-platform .NET native-builder project. It validates the host and toolchain, checks out the exact commits from `native-build.lock.json`, builds, verifies, and copies the correct native library.

Native compilers and operating-system SDKs are not checked into this repository. Windows binaries must link to a Windows SDK and Linux binaries must link to the target distribution's libc; copying those SDKs into the source tree is unsupported and may violate their redistribution terms. A local build therefore needs the native toolchain below. The included GitHub Actions matrix supplies it automatically and is the zero-setup way to produce both libraries.

Windows requires Git, CMake, Strawberry Perl, NASM, PowerShell 7, and Visual Studio Build Tools with the Desktop development with C++ workload:

```powershell
winget install --id Kitware.CMake --exact
winget install --id StrawberryPerl.StrawberryPerl --exact
winget install --id NASM.NASM --exact
winget install --id Microsoft.PowerShell --exact
winget install --id Microsoft.VisualStudio.2022.BuildTools --exact --override "--wait --passive --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
```

Linux requires Git, CMake, Perl, NASM, PowerShell, and either Clang or GCC with the distribution's libc development package. For example on Ubuntu:

```bash
sudo apt-get install build-essential clang cmake git liblttng-ust-dev libnuma-dev liburing-dev nasm perl
```

On an x64 Linux machine, `scripts/build-linux-container.sh arm64` cross-compiles the ARM64 libraries without installing any of this: it needs only Podman, the .NET SDK with the PowerShell tool, and `qemu-user` registered in binfmt to run the checks. The container is Ubuntu 24.04, which sets the oldest supported glibc, and `x64` builds the published x64 libraries in it too.

PowerShell is preinstalled on GitHub-hosted Ubuntu runners. For local Linux builds, install the package from Microsoft's repository if `pwsh` is not already present.

## Reproduce the native build

Run from the repository root:

```text
dotnet run --project QuicPunch.NativeBuilder -c Release
```

The RID defaults to the current host. It can be explicit with `-- --rid win-x64`, `-- --rid linux-x64` or `-- --rid linux-arm64`. Native linking is platform-specific, so each RID is built on its matching OS; `linux-arm64` is also cross-compiled from Linux x64 with the `aarch64-linux-gnu` GCC. The `Native MsQuic PQC` workflow builds them from the same project and publishes separate workflow artifacts.

Managed projects take the native libraries of the machine that builds them. To package another architecture, pass `-p:QuicNativeRid=linux-arm64` together with `-r linux-arm64`: the runtime identifier alone does not reach `QuicPunch.csproj` when the application is published.

Windows uses a short directory under `C:\qp_nb` because OpenSSL's Perl-generated build paths can exceed legacy `MAX_PATH` limits. Linux uses `/var/tmp/qp_nb`, or `QUICNET_NATIVE_BUILD_CACHE` when it is set: OpenSSL and Opus store the build path inside the libraries, so keep it outside any user folder. Android native builds still use their own directories. The source cache is keyed by the MsQuic and OpenSSL commits.

The lock pins MsQuic development commit [`26aef115`](https://github.com/microsoft/msquic/commit/26aef1155cc92466bd1d9e462343737dc1dcb36a), a descendant of the previous 2.7 development pin. The TLS backend independently pins [OpenSSL 4.1.1](https://github.com/openssl/openssl/releases/tag/openssl-4.1.1). The same lock pins the [Opus 1.6.1](https://opus-codec.org/) source archive by SHA-256; it is linked into `qp_transport` with DRED enabled. The builder applies the local PQC, ACK Frequency and callback patches, verifies the hybrid TLS groups and static OpenSSL linkage, and records source and binary hashes in `native-provenance.json`. Android uses the same source preparation and verifies an ABI-specific manifest at packaging time.

On Linux the build also fails when `libqp_transport.so` exports anything other than `qp_*`. OpenSSL's AVX-512 SHA-3 code passes the state pointer to its helpers in `r10`, which the dynamic linker overwrites while it resolves a function for the first time. When the static libraries were visible, those helpers were called through the PLT and the first ML-DSA operation crashed, only on processors with AVX-512VL. `-Wl,--exclude-libs,ALL` keeps them internal, so they are called directly.

Both generated libraries are deliberately ignored by git. Rebuild them locally or in a trusted release pipeline; do not commit them.

## Loading behavior

`MsQuicNativeLoader` runs from the `QuicPunchConnection` static constructor. On Windows, when the local DLL exists, it enables the runtime switch `System.Net.Quic.AppLocalMsQuic` and loads the absolute application-local path before `System.Net.Quic` initializes. The switch is required on current .NET runtimes because Windows otherwise loads the MsQuic copy beside `System.Net.Quic.dll`, even if another DLL with the same name has already been preloaded.

On Linux x64 and ARM64 the loader takes `libmsquic.so` from the application directory. A missing library or any other desktop architecture stops the start with an error.

## Build and handshake verification

```powershell
dotnet build .\QuicPunch.slnx -c Release
.\QuicPunchTests\bin\Release\net11.0\QuicPunchTests.exe --test-pqc-handshake
```

The handshake test checks that only the application-local `msquic.dll` is loaded and reads `QUIC_HANDSHAKE_INFO.TlsGroup` from the client connection. Success reports IANA TLS NamedGroup `4588`, `X25519MLKEM768`. A single endpoint is sufficient to identify the shared TLS group; MsQuic may release the accepted server connection's TLS context before the application can query it.

The ARM64 suites can run on x64 through `qemu-user`, which does not implement the `IPV6_DONTFRAG` socket option: the listener fails there with `0x0000005C` (`ENOPROTOOPT`). It is a limit of the emulator, not of the library. The tests pass when a preloaded `setsockopt` ignores that one error: `scripts/qemu-dontfrag.c` does it, and `build-desktop-release.ps1` loads it for the ARM64 smoke test on x64.

`--test-quic-optimizations` checks the native bridge with pacing and ECN configuration read back on both endpoints. ECN path capability is reported separately from the configuration. XDP activity still requires verification through Windows datapath tracing.
