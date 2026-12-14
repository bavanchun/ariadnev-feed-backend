FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
ENV DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

COPY Directory.Build.props Directory.Packages.props global.json nuget.config ./
COPY src/AriadnevFeed.Contracts/AriadnevFeed.Contracts.csproj src/AriadnevFeed.Contracts/packages.lock.json src/AriadnevFeed.Contracts/
COPY src/AriadnevFeed.Domain/AriadnevFeed.Domain.csproj src/AriadnevFeed.Domain/packages.lock.json src/AriadnevFeed.Domain/
COPY src/AriadnevFeed.Application/AriadnevFeed.Application.csproj src/AriadnevFeed.Application/packages.lock.json src/AriadnevFeed.Application/
COPY src/AriadnevFeed.Infrastructure/AriadnevFeed.Infrastructure.csproj src/AriadnevFeed.Infrastructure/packages.lock.json src/AriadnevFeed.Infrastructure/
COPY src/AriadnevFeed.ServiceDefaults/AriadnevFeed.ServiceDefaults.csproj src/AriadnevFeed.ServiceDefaults/packages.lock.json src/AriadnevFeed.ServiceDefaults/
COPY src/AriadnevFeed.Api/AriadnevFeed.Api.csproj src/AriadnevFeed.Api/packages.lock.json src/AriadnevFeed.Api/
COPY src/AriadnevFeed.Ingestion/AriadnevFeed.Ingestion.csproj src/AriadnevFeed.Ingestion/packages.lock.json src/AriadnevFeed.Ingestion/

RUN dotnet restore src/AriadnevFeed.Api/AriadnevFeed.Api.csproj --locked-mode && \
    dotnet restore src/AriadnevFeed.Ingestion/AriadnevFeed.Ingestion.csproj --locked-mode

COPY src/ src/

RUN dotnet publish src/AriadnevFeed.Api/AriadnevFeed.Api.csproj \
        -c Release \
        --no-restore \
        -p:UseAppHost=false \
        -p:OpenApiGenerateDocuments=false \
        -p:OpenApiGenerateDocumentsOnBuild=false \
        -o /out/api && \
    dotnet publish src/AriadnevFeed.Ingestion/AriadnevFeed.Ingestion.csproj \
        -c Release \
        --no-restore \
        -p:UseAppHost=false \
        -o /out/ingestion

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled-extra@sha256:ec3eec864c197dc642d95cb0c5439cf4c8b8b2d12a1de3d93438580f3dace63e AS runtime-base
ARG REVISION=unknown
ARG VERSION=0.0.0-dev
LABEL org.opencontainers.image.source="https://github.com/bavanchun/ariadnev-feed-backend" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.licenses="UNLICENSED"
WORKDIR /app

FROM runtime-base AS api
COPY --from=build /out/api ./
USER $APP_UID
ENTRYPOINT ["dotnet", "AriadnevFeed.Api.dll"]

FROM runtime-base AS ingestion
COPY --from=build /out/ingestion ./
USER $APP_UID
ENTRYPOINT ["dotnet", "AriadnevFeed.Ingestion.dll"]
