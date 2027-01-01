# Compilador de las versiones de Linux, x64 y ARM64, sobre la base que fija la glibc mínima (Ubuntu 24.04).
# ARM64 se compila en cruzado desde x64. Lo usa scripts/build-linux-container.sh.
FROM docker.io/library/ubuntu:24.04
ENV DEBIAN_FRONTEND=noninteractive
RUN dpkg --add-architecture arm64 \
 && sed -i 's/^Types: deb$/&\nArchitectures: amd64/' /etc/apt/sources.list.d/ubuntu.sources \
 && printf '%s\n' 'Types: deb' 'Architectures: arm64' 'URIs: http://ports.ubuntu.com/ubuntu-ports/' \
      'Suites: noble noble-updates noble-security' 'Components: main universe' \
      'Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg' > /etc/apt/sources.list.d/arm64.sources \
 && apt-get update \
 && apt-get install --yes --no-install-recommends \
      build-essential gcc-aarch64-linux-gnu g++-aarch64-linux-gnu clang lld llvm \
      ca-certificates cmake file git libicu74 make meson nasm ninja-build perl pkg-config python3 zstd \
      zlib1g-dev libnuma-dev libx11-dev libxext-dev libglib2.0-dev \
      libxcb1-dev libxcb-shm0-dev libxcb-xfixes0-dev libxau-dev libxdmcp-dev
# Las tres últimas bibliotecas son las que pide .NET al comprobar la distribución ARM64 con qemu.
# El paquete de desarrollo de GLib cambiaría Python y Meson por los de ARM64: solo hacen falta sus archivos.
RUN apt-get install --yes --no-install-recommends \
      zlib1g-dev:arm64 libnuma-dev:arm64 libx11-dev:arm64 libxext-dev:arm64 \
      libxcb1-dev:arm64 libxcb-shm0-dev:arm64 libxcb-xfixes0-dev:arm64 libxau-dev:arm64 libxdmcp-dev:arm64 \
      libglib2.0-0t64:arm64 libffi-dev:arm64 libpcre2-dev:arm64 libmount-dev:arm64 libselinux1-dev:arm64 \
      libstdc++6:arm64 libicu74:arm64 libssl3t64:arm64 \
 && cd /tmp && apt-get download libglib2.0-dev:arm64 && dpkg -x libglib2.0-dev_*_arm64.deb / && rm libglib2.0-dev_*.deb \
 && rm -rf /var/lib/apt/lists/* \
 && file -L "$(command -v python3)" | grep -q x86-64
