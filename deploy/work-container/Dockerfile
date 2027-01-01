# Build context is the repository root.
FROM node:22.23.1-bookworm-slim@sha256:6c74791e557ce11fc957704f6d4fe134a7bc8d6f5ca4403205b2966bd488f6b3 AS node
FROM mcr.microsoft.com/dotnet/sdk:10.0.301@sha256:ea8bde36c11b6e7eec2656d0e59101d4462f6bd630730f2c8201ed0572b295d5 AS build
WORKDIR /src
COPY . ./
RUN dotnet publish runner/AgentRunner.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/sdk:10.0.301@sha256:ea8bde36c11b6e7eec2656d0e59101d4462f6bd630730f2c8201ed0572b295d5 AS work-base
ARG VERSION=0.0.0-dev
ARG SHA=unknown
ARG CODEX_CLI_VERSION=0.177.4
ARG CLAUDE_CLI_VERSION=2.1.354
# An empty build argument uses the version in the checked-in release pin.
ARG AGY_CLI_VERSION
LABEL org.opencontainers.image.title="agent-work" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.revision="$SHA" \
      org.opencontainers.image.source="https://github.com/agent-orc/agent-studio"
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/npm
COPY --from=node /usr/local/lib/node_modules/corepack /usr/local/lib/node_modules/corepack
COPY frontend/package-lock.json /tmp/project-package-lock.json
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
 && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
 && ln -s ../lib/node_modules/corepack/dist/corepack.js /usr/local/bin/corepack \
 && corepack --version \
 && apt-get update \
 && apt-get install -y --no-install-recommends git curl ca-certificates \
 && playwright="$(node -p "require('/tmp/project-package-lock.json').packages['node_modules/playwright'].version")" \
 && npx --yes "playwright@$playwright" install-deps chromium \
 && rm /tmp/project-package-lock.json \
 && npm install --global \
      "@openai/codex@${CODEX_CLI_VERSION}" \
      "@anthropic-ai/claude-code@${CLAUDE_CLI_VERSION}" \
 && npm cache clean --force \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --gid 10001 runner \
 && useradd --uid 10001 --gid runner --no-create-home --home-dir /work/home --shell /bin/sh runner \
 && mkdir -p /work /cache/npm /cache/nuget /cache/playwright /cache/repo \
 && chown -R 10001:10001 /work /cache
ENV AGY_CLI_DISABLE_AUTO_UPDATE=true
COPY deploy/agy/ /tmp/agy-install/
RUN sh /tmp/agy-install/install-image-cli.sh /tmp/agy-install/agy-release.json /usr/local/bin \
 && rm -rf /tmp/agy-install
# The host may bind a read-only bare source repository owned by another uid.
RUN git config --system --add safe.directory /mnt/source
COPY --from=build /app /opt/agent-work
COPY deploy/work-container/git-credential-helper.sh /usr/local/bin/agent-git-credential-helper
RUN chmod 0755 /usr/local/bin/agent-git-credential-helper
# No VOLUME declaration: the host agent mounts named volumes on every path, and
# an empty named volume copies this ownership so user 10001 can write it.
ENV HOME=/work/home \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1
WORKDIR /work
USER runner
# A work container is one bounded command, not a service; the host agent
# observes its exit code, flushed log and cleanup instead of a health probe.
HEALTHCHECK NONE
ENTRYPOINT []
CMD ["/bin/sh", "-c", "echo 'agent-work runs only as a host-agent attempt' >&2; exit 64"]

# Keep the preceding stage available for a same-build image size comparison.
FROM work-base AS work-media
USER root
COPY deploy/work-container/install-media.sh /tmp/install-media.sh
RUN apt-get update \
 && apt-get install -y --no-install-recommends xz-utils \
 && rm -rf /var/lib/apt/lists/* \
 && sh /tmp/install-media.sh /opt/agent-media \
 && rm /tmp/install-media.sh
COPY deploy/work-container/media-smoke.sh /opt/agent-media/media-smoke.sh
ENV PATH="/opt/agent-media/bin:${PATH}" \
    PIPER_VOICES_DIR=/opt/agent-media/voices
USER runner
# Fail the image build if the installed tools cannot render offline as the work user.
RUN --network=none scratch="$(mktemp -d)" \
 && sh /opt/agent-media/media-smoke.sh "$scratch" \
 && rm -rf "$scratch"
