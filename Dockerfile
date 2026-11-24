FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled-extra@sha256:cae5b962bfb786606def03d250c6a645cc98839095c89e806e4bd8978a68115b AS runtime-base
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
