# Standalone Task Server (v1 run/review plane) - target-architecture component.
# Build context is the repository root: docker build -f task-server/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0.301@sha256:ea8bde36c11b6e7eec2656d0e59101d4462f6bd630730f2c8201ed0572b295d5 AS build
ARG VERSION=0.0.0-dev
ARG SHA=unknown
WORKDIR /src
COPY . ./
RUN dotnet publish task-server/TaskServer.csproj -c Release -o /app /p:UseAppHost=false \
    -p:Version="$VERSION" -p:SourceRevisionId="$SHA"

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
ARG VERSION=0.0.0-dev
ARG SHA=unknown
LABEL org.opencontainers.image.title="agent-task-server" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.revision="$SHA" \
      org.opencontainers.image.source="https://github.com/agent-orc/agent-studio"
# curl: HEALTHCHECK reads the process's own open /healthz route.
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl jq openssh-client \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --system --gid 10001 agentstudio \
 && useradd --system --uid 10001 --gid agentstudio --home-dir /var/lib/agent-orchestrator/home --shell /usr/sbin/nologin agentstudio
WORKDIR /app
COPY --from=build /app ./
# Same bootstrap variables as deploy/release/agent-orchestrator/config/server.env.template.
ENV LISTEN_URL=http://0.0.0.0:5071 \
    STORE_PATH=/var/lib/agent-orchestrator/store \
    BACKUP_PATH=/var/lib/agent-orchestrator/backup
# The service account's HOME sits on the data volume, so local state below
# ~/.local/share (LocalStateRoot) never lands in the container layer.
RUN mkdir -p /var/lib/agent-orchestrator/home/.local/share \
 && chown -R agentstudio:agentstudio /app /var/lib/agent-orchestrator
VOLUME ["/var/lib/agent-orchestrator"]
EXPOSE 5071
USER agentstudio
HEALTHCHECK --interval=5s --timeout=3s --start-period=10s --retries=24 \
    CMD curl --fail --silent http://127.0.0.1:5071/healthz || exit 1
ENTRYPOINT ["dotnet", "task-server.dll"]
