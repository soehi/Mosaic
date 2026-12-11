# Root-level build wrapper for Coolify (build context = repository root).
# Two interchangeable entrypoints, both with the repository root as build context:
#   docker build -f Dockerfile .            (this file)
#   docker build -f server/Dockerfile .     (compose uses this one)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY server/Directory.Build.props server/Directory.Packages.props server/NuGet.config ./
COPY server/src/Mosaic.Server/Mosaic.Server.csproj src/Mosaic.Server/
# Same as server/Dockerfile: the embedded website lives at /website, which is
# what the csproj's ..\..\..\website resolves to from /src/src/Mosaic.Server.
COPY website/ /website/
RUN dotnet restore src/Mosaic.Server/Mosaic.Server.csproj

COPY server/src/ src/
RUN dotnet publish src/Mosaic.Server/Mosaic.Server.csproj -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# 端口以非前缀 URLS 为准：appsettings.json 的 "Urls" 会压过 ASPNETCORE_URLS，
# 而环境变量层的 URLS 在配置优先级上高于 appsettings.json。
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    URLS=http://0.0.0.0:8080 \
    MOSAIC_DATA_DIR=/data \
    MOSAIC_MOBILE_RELEASE_MANIFEST=/opt/mosaic-mobile/release.json \
    MOSAIC_CLIENT_RELEASE_MANIFEST=/opt/mosaic-client/release.json \
    DOTNET_RUNNING_IN_CONTAINER=true

RUN useradd --uid 1654 --gid 0 --home-dir /app --no-create-home app && mkdir -p /data && chown -R 1654:0 /data

COPY --from=build /app .
# 与 server/Dockerfile 保持一致：清单、APK、资产链接同批复制，避免清单指向的 APK 不在镜像内。
COPY deploy/release.json deploy/assetlinks.json /opt/mosaic-mobile/
COPY deploy/mosaic-mobile-*-release.apk /opt/mosaic-mobile/
COPY deploy/client-release.json /opt/mosaic-client/release.json
USER 1654:0

EXPOSE 8080
VOLUME ["/data"]

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD ["dotnet", "Mosaic.Server.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "Mosaic.Server.dll"]
