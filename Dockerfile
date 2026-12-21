# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/FinanceManager.Web/FinanceManager.Web.csproj ./src/FinanceManager.Web/
RUN dotnet restore src/FinanceManager.Web/FinanceManager.Web.csproj
COPY src/FinanceManager.Web/ ./src/FinanceManager.Web/
RUN dotnet publish src/FinanceManager.Web/FinanceManager.Web.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    TZ=Europe/Berlin \
    ConnectionStrings__Default="Data Source=/data/finance-manager.db" \
    FinanceManager__DataProtectionKeysPath=/data/keys \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
RUN mkdir -p /data/keys && chown -R $APP_UID /data
COPY --from=build /app .
USER $APP_UID
VOLUME /data
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 CMD ["dotnet", "FinanceManager.Web.dll", "--healthcheck"]

# Commit the image was built from. Last, so a new commit only changes this layer.
ARG COMMIT=""
ENV FINANCEMANAGER_COMMIT=${COMMIT}

ENTRYPOINT ["dotnet", "FinanceManager.Web.dll"]
