# syntax=docker/dockerfile:1
# Un solo archivo estático, con su OpenSSL dentro: sirve en cualquier Linux y la imagen no lleva sistema ni intérprete.
# Se construye desde la raíz del repositorio con scripts/publish-relay-image.ps1. ARM64 se compila de forma cruzada.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot AS build
ARG TARGETARCH
RUN apk add --no-cache clang cmake make lld llvm libcap-setcap
# Las bibliotecas del sistema de destino, sin ejecutar nada suyo.
RUN case "$TARGETARCH" in amd64) cpu=x86_64;; arm64) cpu=aarch64;; *) echo "Unsupported: $TARGETARCH" >&2; exit 1;; esac \
    && mkdir -p /target/etc/apk/keys && cp /usr/share/apk/keys/$cpu/* /target/etc/apk/keys/ && cp /etc/apk/repositories /target/etc/apk/ \
    && apk add --no-cache --root /target --initdb --arch $cpu --no-scripts \
        alpine-release musl-dev gcc libstdc++-dev openssl-dev openssl-libs-static zlib-dev zlib-static \
    && printf 'set(CMAKE_SYSTEM_NAME Linux)\nset(CMAKE_SYSTEM_PROCESSOR %s)\nset(CMAKE_SYSROOT /target)\nset(CMAKE_C_COMPILER clang)\nset(CMAKE_C_COMPILER_TARGET %s-alpine-linux-musl)\nset(CMAKE_FIND_ROOT_PATH /target)\nset(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)\nset(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)\nset(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)\nset(CMAKE_EXE_LINKER_FLAGS -fuse-ld=lld)\n' $cpu $cpu > /target.cmake
WORKDIR /src
ARG VERSION=0.0.0
COPY QuicNet.Relay.Protocol/ QuicNet.Relay.Protocol/
COPY QuicNet.Relay/ QuicNet.Relay/
RUN case "$TARGETARCH" in amd64) rid=linux-musl-x64;; arm64) rid=linux-musl-arm64;; esac \
    && CMAKE_TOOLCHAIN_FILE=/target.cmake dotnet publish QuicNet.Relay -c Release -r $rid -o /out -p:Version=$VERSION -p:PublishAot=true -p:StaticExecutable=true \
        -p:StaticOpenSslLinking=true -p:SysRoot=/target -p:LinkerFlavor=lld -p:CppLinker=clang -p:ObjCopyName=llvm-objcopy \
    && if llvm-readelf -ld /out/quicnet-relay | grep -E "INTERP|NEEDED"; then echo "The program is not static." >&2; exit 1; fi
# Escucha en el 443 sin ser root: es el único permiso que tiene.
RUN mkdir -p /image/etc/ssl/certs /image/data && cp /out/quicnet-relay /image/ && cp /etc/ssl/certs/ca-certificates.crt /image/etc/ssl/certs/ \
    && chmod 700 /image/data && chown 65532:65532 /image/data && setcap cap_net_bind_service=+ep /image/quicnet-relay

FROM scratch
ARG VERSION=0.0.0
LABEL org.opencontainers.image.title="quicnet-relay" \
      org.opencontainers.image.description="Public relay for QuicNet: passes encrypted traffic between devices that cannot reach each other" \
      org.opencontainers.image.source="https://github.com/Mrgaton/QuicPunch" \
      org.opencontainers.image.licenses="GPL-3.0-only" \
      org.opencontainers.image.version="$VERSION"
COPY --from=build /image/ /
USER 65532:65532
ENV RELAY_DATA=/data RELAY_IN_CONTAINER=1
VOLUME /data
EXPOSE 443
HEALTHCHECK --interval=1m --timeout=10s --start-period=30s CMD ["/quicnet-relay", "status"]
ENTRYPOINT ["/quicnet-relay"]
CMD ["run"]
