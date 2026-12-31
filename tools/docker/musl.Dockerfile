# Builds the Linux debug adapter for distros that use musl, see BuildAdapter in
# tools/InvokeBuild.ps1. The oldest Alpine still supported, until May 2027.
# The full name as podman may not know which registry a short one is from.
FROM docker.io/library/alpine:3.22@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f

RUN apk add --no-cache bash build-base clang curl libgcc libstdc++ zlib-dev

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    PATH="/opt/dotnet:${PATH}"

# The newest SDK global.json allows, the .NET runtime is part of the binary.
RUN curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
    && bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /opt/dotnet \
    && rm /tmp/dotnet-install.sh
