# Builds the Linux debug adapter for distros that use glibc, see BuildAdapter
# in tools/InvokeBuild.ps1. The binary needs the glibc it was linked with or
# newer, RHEL 8 and its rebuilds have the oldest one, 2.28, of the distros still
# supported. They are until May 2029.
# The full name as podman may not know which registry a short one is from.
FROM docker.io/library/almalinux:8@sha256:768bedc30fe0a536adb0a65d2eddb7caad364e514fbddd0ae9e026975f590342

RUN dnf install -y clang findutils zlib-devel && dnf clean all

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    PATH="/opt/dotnet:${PATH}"

# The newest SDK global.json allows, the .NET runtime is part of the binary.
RUN curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
    && bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /opt/dotnet \
    && rm /tmp/dotnet-install.sh
