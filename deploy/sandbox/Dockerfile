# Octopus Official Sandbox Base Image (multi-arch linux/amd64, linux/arm64)
# Pre-installs common developer toolchains, coding agent CLIs, and the lightweight HTTP signal hook forwarder.
# Build locally from repo root:
#   docker build -f deploy/sandbox/Dockerfile -t octopus-sandbox:local .

FROM ubuntu:24.04
ARG DEBIAN_FRONTEND=noninteractive

RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        git \
        jq \
        ripgrep \
        fd-find \
        build-essential \
        python3 \
        python3-pip \
        python3-venv \
        unzip \
        locales \
        openssh-client \
    && locale-gen en_US.UTF-8 \
    && rm -rf /var/lib/apt/lists/*

# Reuse/rename default uid 1000 user to non-root "octo".
RUN if id -u ubuntu >/dev/null 2>&1; then \
        usermod -l octo -d /home/octo -m ubuntu && groupmod -n octo ubuntu; \
    else \
        useradd -m -u 1000 -s /bin/bash octo; \
    fi

# Install Node 22 LTS (via fnm), pnpm, uv, and common coding agent CLIs into shared /usr/local/share/octo-tools.
ENV FNM_DIR=/usr/local/share/octo-tools/fnm \
    UV_INSTALL_DIR=/usr/local/bin \
    NPM_CONFIG_PREFIX=/usr/local/share/octo-tools/npm
RUN mkdir -p "${FNM_DIR}" "${NPM_CONFIG_PREFIX}" /workspace \
    && curl -fsSL https://fnm.vercel.app/install | bash -s -- --install-dir /usr/local/bin --skip-shell \
    && fnm install 22 \
    && fnm default 22 \
    && ln -sf "$(fnm exec --using=22 which node)" /usr/local/bin/node \
    && ln -sf "$(fnm exec --using=22 which npm)" /usr/local/bin/npm \
    && ln -sf "$(fnm exec --using=22 which npx)" /usr/local/bin/npx \
    && curl -LsSf https://astral.sh/uv/install.sh | sh \
    && npm install -g pnpm @anthropic-ai/claude-code @openai/codex \
    && chown -R octo:octo /usr/local/share/octo-tools /workspace

# Install lightweight HTTP signal forwarder for Octopus sidebar agent status reporting.
COPY deploy/sandbox/octopus-sandbox-signal /usr/local/bin/octopus-sandbox-signal
RUN chmod 0755 /usr/local/bin/octopus-sandbox-signal

ENV HOME=/home/octo \
    LANG=en_US.UTF-8 \
    LC_ALL=en_US.UTF-8 \
    PATH="/usr/local/share/octo-tools/npm/bin:/home/octo/.local/bin:${PATH}"

USER octo
WORKDIR /workspace

CMD ["/bin/sh", "-c", "trap 'exit 0' TERM INT; while true; do sleep 3600 & wait $!; done"]
