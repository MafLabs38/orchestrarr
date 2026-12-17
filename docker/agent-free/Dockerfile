# The image of the FREE agent of the staging world (ADR 0048): Claude Code with the tools of a developer (git, a shell, the docker client), run as root in a container of a
# staging machine, which is isolated from the local network and thrown away after the job. The socket of the machine's own rootless docker is mounted by the Runner, so the agent can
# build and run what it needs. The secrets in it at run time are the token of the subscription and the token that pushes branches (ADR 0048). Build it where the Runner runs: docker build -t orchestrarr-agent-free docker/agent-free
FROM node:22-bookworm-slim@sha256:e9f565d32859f0cbfb52125eafe8be39390f24dac302dc3cdf566e8ba3ab21ee
ARG CLAUDE_CODE_VERSION=2.1.322
ARG DOCKER_VERSION=27.3.1
# The checksum of the tarball of that version: a new version is a change to both lines, never to one
ARG DOCKER_SHA256=9b4f6fe406e50f9085ee474c451e2bb5adb119a03591f467922d3b4e2ddf31d3
# The compose and buildx plugins of the docker client: an application whose tests start a stack with compose or build with buildx needs them, and without them the agent downloaded them again at every attempt
ARG COMPOSE_VERSION=2.40.3
ARG COMPOSE_SHA256=dba9d98e1ba5bfe11d88c99b9bd32fc4a0624a30fafe68eea34d61a3e42fd372
ARG BUILDX_VERSION=0.30.1
ARG BUILDX_SHA256=c37114fcd034025ec68e224657c8a5a850df472ded3ddcbca75ad3a7ebb9710d
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        git curl ca-certificates jq procps python3 python3-pip build-essential \
    && rm -rf /var/lib/apt/lists/* \
    && curl -fsSL -o /tmp/docker.tgz "https://download.docker.com/linux/static/stable/x86_64/docker-${DOCKER_VERSION}.tgz" \
    && echo "${DOCKER_SHA256}  /tmp/docker.tgz" | sha256sum -c - \
    && tar -xz --strip-components=1 -C /usr/local/bin -f /tmp/docker.tgz docker/docker && rm -f /tmp/docker.tgz \
    && mkdir -p /usr/local/lib/docker/cli-plugins \
    && curl -fsSL -o /usr/local/lib/docker/cli-plugins/docker-compose "https://github.com/docker/compose/releases/download/v${COMPOSE_VERSION}/docker-compose-linux-x86_64" \
    && echo "${COMPOSE_SHA256}  /usr/local/lib/docker/cli-plugins/docker-compose" | sha256sum -c - \
    && curl -fsSL -o /usr/local/lib/docker/cli-plugins/docker-buildx "https://github.com/docker/buildx/releases/download/v${BUILDX_VERSION}/buildx-v${BUILDX_VERSION}.linux-amd64" \
    && echo "${BUILDX_SHA256}  /usr/local/lib/docker/cli-plugins/docker-buildx" | sha256sum -c - \
    && chmod +x /usr/local/lib/docker/cli-plugins/* \
    && npm install -g @anthropic-ai/claude-code@${CLAUDE_CODE_VERSION} && npm cache clean --force
WORKDIR /work
