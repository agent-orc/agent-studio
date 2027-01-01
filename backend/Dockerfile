# Agent Studio orchestrator API (the current monolith: board API, pipeline,
# review plane, local project registry).
# Build context is the repository root: docker build -f backend/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0.301@sha256:ea8bde36c11b6e7eec2656d0e59101d4462f6bd630730f2c8201ed0572b295d5 AS build
ARG VERSION=0.0.0-dev
ARG SHA=unknown
WORKDIR /src
COPY . ./
RUN dotnet publish backend/OrchestratorApi.csproj -c Release -o /app /p:UseAppHost=false \
    -p:Version="$VERSION" -p:SourceRevisionId="$SHA"
# The deploy service reads this file from the image without starting a container
# (docs/operations/setup/studio-deploy.md, "Owner facts").
RUN dotnet /app/OrchestratorApi.dll --version-facts > /app/version-facts.json

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
ARG VERSION=0.0.0-dev
ARG SHA=unknown
ARG CODEX_CLI_VERSION=0.177.4
ARG CLAUDE_CLI_VERSION=2.1.354
LABEL org.opencontainers.image.title="agent-studio-api" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.revision="$SHA" \
      org.opencontainers.image.source="https://github.com/agent-orc/agent-studio"
# curl: the container probe checks local readiness independently of public login diagnostics.
# git: GitService shells out for merges, worktrees, and integration pushes.
# user.name/user.email: the default committer identity of the service user
# (AGT-3412). System level, because HOME (/data/home) is a mounted volume that
# hides anything the image writes there; a --global identity on it still wins.
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl git openssh-client ca-certificates unzip \
 && curl -fsSL https://deb.nodesource.com/setup_22.x | bash - \
 && apt-get install -y --no-install-recommends nodejs \
 && npm install --global \
      "@openai/codex@${CODEX_CLI_VERSION}" \
      "@anthropic-ai/claude-code@${CLAUDE_CLI_VERSION}" \
 && rm -rf /var/lib/apt/lists/* \
 && git config --system safe.directory '*' \
 && git config --system user.name 'Agent Studio' \
 && git config --system user.email 'studio@agent-studio.invalid' \
 && groupadd --system --gid 10001 agentstudio \
 && useradd --system --uid 10001 --gid agentstudio --home-dir /data/home --shell /usr/sbin/nologin agentstudio
# Checksums from the pinned rclone release's SHA256SUMS.
RUN set -eu; \
    version=1.73.3; arch="$(dpkg --print-architecture)"; \
    case "$arch" in \
      amd64) checksum=70278c22b98c7d02aed01828b70053904dbce4c8a1a15d7781d836c6fdb036ea ;; \
      arm64) checksum=ed2a638b4cb15abe4f01d6d9c015f3a1cb41aa7a17c96db2725542c61f353b8e ;; \
      *) echo "Unsupported rclone architecture: $arch" >&2; exit 1 ;; \
    esac; \
    release="rclone-v${version}-linux-${arch}"; \
    curl -fsSL "https://downloads.rclone.org/v${version}/${release}.zip" -o /tmp/rclone.zip; \
    echo "$checksum  /tmp/rclone.zip" | sha256sum -c -; \
    unzip -p /tmp/rclone.zip "$release/rclone" > /usr/local/bin/rclone; \
    chmod 0755 /usr/local/bin/rclone; \
    rm /tmp/rclone.zip
WORKDIR /app
COPY --from=build /app ./
# Defense in depth: machine-local overrides must never reach the image even if
# the build context leaks them past .dockerignore.
RUN rm -f /app/appsettings.Local.json /app/appsettings.Development.json
# Runtime prompt material read via AgentRules:CorePath (relative to content root).
COPY agent-rules/ ./agent-rules/
COPY scripts/monolith-seed-cli-auth.sh /usr/local/bin/monolith-seed-cli-auth.sh
ENV ASPNETCORE_URLS=http://0.0.0.0:5031 \
    TaskRepository=/data/workspace
# /data/workspace: task repository (cards, metadata). /data/projects: project checkouts.
# /data/home: HOME of agentstudio. Its .local/share holds machine-local state
# (batch gates, gate result cache, quota and routing state); the API creates it
# at startup and refuses to start when it cannot. Mount /data/home from the
# data volume so that state survives a container recreate.
RUN mkdir -p /data/workspace /data/projects /data/home/.local/share && chown -R agentstudio:agentstudio /app /data
VOLUME ["/data/workspace", "/data/projects", "/data/home"]
EXPOSE 5031
USER agentstudio
HEALTHCHECK --interval=5s --timeout=3s --start-period=10s --retries=24 \
    CMD curl --fail --silent -H "Host: ${STUDIO_DOMAIN:-localhost}" http://127.0.0.1:5031/healthz/container || exit 1
ENTRYPOINT ["dotnet", "OrchestratorApi.dll"]
