# syntax=docker/dockerfile:1

# The output is portable IL, so always build on the native platform, even for arm64 images.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props WhoopMcp.slnx ./
COPY src/WhoopMcp.Server/WhoopMcp.Server.csproj src/WhoopMcp.Server/
COPY tests/WhoopMcp.Tests/WhoopMcp.Tests.csproj tests/WhoopMcp.Tests/
RUN dotnet restore WhoopMcp.slnx
COPY . .

# `docker build --target test .` runs the unit tests.
FROM build AS test
RUN dotnet test --solution WhoopMcp.slnx -c Release --no-restore

FROM build AS publish
ARG VERSION=1.0.0
RUN dotnet publish src/WhoopMcp.Server/WhoopMcp.Server.csproj -c Release --no-restore -o /app /p:UseAppHost=false -p:Version=$VERSION \
    && mkdir /data

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    WHOOP_TOKEN_STORE_PATH=/data/tokens.json \
    MCP_TRANSPORT=http \
    DOTNET_NOLOGO=1
# COPY rather than RUN, so building for another platform needs no emulation.
COPY --from=publish --chown=$APP_UID /data /data
VOLUME ["/data"]
COPY --from=publish /app .
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s --start-period=10s \
  CMD ["dotnet", "WhoopMcp.Server.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "WhoopMcp.Server.dll"]
