# Multi-stage Dockerfile for the optional standalone RuntimeLens Central Log & Trace Collector.
# Zero Node.js required: Dashboard UI assets are pre-compiled and embedded inside RuntimeLens.Dashboard.

# One version for the SDK and the runtime image. It must match <TargetFramework> in CentralCollector.csproj.
ARG DOTNET_VERSION=11.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json .editorconfig icon.png README.md ./
COPY src/ src/
COPY samples/CentralCollector/ samples/CentralCollector/

RUN dotnet restore samples/CentralCollector/CentralCollector.csproj
RUN dotnet publish samples/CentralCollector/CentralCollector.csproj \
    -c Release \
    -p:GeneratePackageOnBuild=false \
    -p:UseAppHost=false \
    -o /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
WORKDIR /app

# Persistent data directory owned by the non-root app user
RUN mkdir -p /data && chown -R $APP_UID:$APP_UID /data

COPY --from=build /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    RuntimeLens__DataPath=/data/runtimelens.db

VOLUME ["/data"]
EXPOSE 8080

USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["dotnet", "CentralCollector.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "CentralCollector.dll"]
