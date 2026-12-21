# Build from the repository root: docker build -f server/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY server/Directory.Build.props server/Directory.Packages.props server/NuGet.config ./
COPY server/src/Mosaic.Server/Mosaic.Server.csproj src/Mosaic.Server/
# The server csproj embeds website/ as resources; its three-level relative path
# resolves to /website from /src/src/Mosaic.Server, so the source must exist
# before restore/build.
COPY website/ /website/
RUN dotnet restore src/Mosaic.Server/Mosaic.Server.csproj

COPY server/src/ src/
RUN dotnet publish src/Mosaic.Server/Mosaic.Server.csproj -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# 端口以非前缀 URLS 为准：appsettings.json 的 "Urls" 会压过 ASPNETCORE_URLS，
# 而环境变量层的 URLS 在配置优先级上高于 appsettings.json。两者同值，保留 ASPNETCORE_URLS 只为兼容既有探针。
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    URLS=http://0.0.0.0:8080 \
    MOSAIC_DATA_DIR=/data \
    MOSAIC_PUBLIC_URL=http://localhost:8080 \
    MOSAIC_MOBILE_RELEASE_MANIFEST=/opt/mosaic-mobile/release.json \
    MOSAIC_CLIENT_RELEASE_MANIFEST=/opt/mosaic-client/release.json \
    MOSAIC_WINDOWS_RELEASE_MANIFEST=/opt/mosaic-windows/release.json \
    DOTNET_EnableDiagnostics=0

RUN mkdir -p /data && chown -R $APP_UID:$APP_UID /data

COPY --from=build /app .
# 清单、APK 与资产链接一起进镜像：只复制固定版本 APK 会在清单升级后与 apk 字段脱节，
# 服务端因此禁用手机组件（/device/mobile.apk 404、配对返回 503 mobile.unavailable）。
COPY deploy/release.json deploy/assetlinks.json /opt/mosaic-mobile/
COPY deploy/mosaic-mobile-*-release.apk /opt/mosaic-mobile/
# 客户端更新提示清单：GET /v1/updates/latest 读取，独立于手机组件发布清单。
COPY deploy/client-release.json /opt/mosaic-client/release.json
# Windows 安装包发布清单与 MSI：GET /download/windows.msi 读取，文件名、大小与 SHA-256 以清单为准。
COPY deploy/windows/ /opt/mosaic-windows/
USER $APP_UID

EXPOSE 8080
VOLUME ["/data"]

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD ["dotnet", "Mosaic.Server.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "Mosaic.Server.dll"]
