# Octopus Cloud Host image (P0, design/cloud/01 §5)
# Build from the Octopus repository root:
#   docker build -f deploy/cloud-host/Dockerfile -t octopus-cloud-host:dev .

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_BASE_IMAGE=ubuntu:24.04

FROM ${DOTNET_SDK_IMAGE} AS build
ARG TARGETARCH
ARG APP_VERSION=1.0.0
WORKDIR /src

# NativeAOT prerequisites for Octopus.SignalForwarder (clang linker, strip/objcopy, zlib).
RUN apt-get update && apt-get install -y --no-install-recommends \
        clang \
        binutils \
        zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*

# Restore dependencies first for Docker layer caching.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig Octopus.slnx ./
COPY src/ src/

RUN --mount=type=cache,id=octopus-nuget,target=/root/.nuget/packages \
    RID="linux-${TARGETARCH}" \
    && [ "${TARGETARCH}" = "amd64" ] && RID="linux-x64" || true \
    && dotnet publish src/Octopus.Host/Octopus.Host.csproj \
        -c Release \
        -r "${RID}" \
        --self-contained true \
        -p:PublishSingleFile=false \
        -p:Version="${APP_VERSION}" \
        -o /out/host \
    && dotnet publish src/Octopus.SignalForwarder/Octopus.SignalForwarder.csproj \
        -c Release \
        -r "${RID}" \
        --self-contained true \
        -o /out/signal \
    && cp /out/signal/octopus-signal /out/host/octopus-signal

FROM ${RUNTIME_BASE_IMAGE} AS runtime
ARG DEBIAN_FRONTEND=noninteractive

# Base developer toolchain + Avalonia Skia runtime libraries (libfontconfig1, libicu, etc.).
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        git \
        build-essential \
        ripgrep \
        tmux \
        unzip \
        sudo \
        locales \
        openssh-client \
        libicu74 \
        libfontconfig1 \
        libfreetype6 \
        libssl3 \
        zlib1g \
    && locale-gen en_US.UTF-8 \
    && rm -rf /var/lib/apt/lists/*

# Create the non-root octo user (uid 1000; ubuntu:24.04 ships with uid 1000 "ubuntu", rename/reuse it cleanly).
RUN if id -u ubuntu >/dev/null 2>&1; then \
        usermod -l octo -d /home/octo -m ubuntu && groupmod -n octo ubuntu; \
    else \
        useradd -m -u 1000 -s /bin/bash octo; \
    fi \
    && echo "octo ALL=(ALL) NOPASSWD:ALL" > /etc/sudoers.d/octo \
    && chmod 0440 /etc/sudoers.d/octo

COPY --from=build /out/host /opt/octopus-host
RUN ln -sf /opt/octopus-host/octopus-host /usr/local/bin/octopus-host \
    && chmod +x /opt/octopus-host/octopus-host /opt/octopus-host/octopus-signal

USER octo
WORKDIR /home/octo

ENV HOME=/home/octo \
    LANG=en_US.UTF-8 \
    LC_ALL=en_US.UTF-8 \
    OCTOPUS_DATA_DIR=/home/octo/.octopus \
    PATH="/home/octo/.local/bin:/home/octo/.local/share/fnm/aliases/default/bin:${PATH}"

# Install fnm + Node LTS, uv (Python), and coding agent CLIs into /opt/tools or user home.
# Note: in production, mounting a persistent XFS volume over /home/octo hides files baked inside /home/octo,
# so tool binaries live under /usr/local/share/octo-tools and are added to PATH.
USER root
ENV FNM_DIR=/usr/local/share/octo-tools/fnm \
    UV_INSTALL_DIR=/usr/local/bin \
    NPM_CONFIG_PREFIX=/usr/local/share/octo-tools/npm
RUN mkdir -p "${FNM_DIR}" "${NPM_CONFIG_PREFIX}" \
    && curl -fsSL https://fnm.vercel.app/install | bash -s -- --install-dir /usr/local/bin --skip-shell \
    && fnm install --lts \
    && fnm default lts-latest \
    && ln -sf "$(fnm exec --using=lts-latest which node)" /usr/local/bin/node \
    && ln -sf "$(fnm exec --using=lts-latest which npm)" /usr/local/bin/npm \
    && ln -sf "$(fnm exec --using=lts-latest which npx)" /usr/local/bin/npx \
    && curl -LsSf https://astral.sh/uv/install.sh | sh \
    && npm install -g @anthropic-ai/claude-code @openai/codex @agentclientprotocol/claude-agent-acp @agentclientprotocol/codex-acp \
    && chown -R octo:octo /usr/local/share/octo-tools
ENV PATH="/usr/local/share/octo-tools/npm/bin:${PATH}"

USER octo
WORKDIR /home/octo
VOLUME ["/home/octo"]

ENTRYPOINT ["/opt/octopus-host/octopus-host"]
