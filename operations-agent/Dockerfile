FROM mcr.microsoft.com/dotnet/sdk:10.0.301@sha256:ea8bde36c11b6e7eec2656d0e59101d4462f6bd630730f2c8201ed0572b295d5 AS build
WORKDIR /src
COPY . .
RUN dotnet publish operations-agent/OperationsAgent.csproj -c Release -o /app /p:UseAppHost=false
FROM mcr.microsoft.com/dotnet/runtime:10.0@sha256:521b9fe16b7ddb58d74c6b8c2a9a5cce1c1b75cfa9a76a51086a88362a10f4d8
WORKDIR /app
COPY --from=build /app .
RUN mkdir -p /var/lib/operations-agent && chown 1654:1654 /var/lib/operations-agent
USER 1654:1654
ENTRYPOINT ["dotnet", "operations-agent.dll"]
