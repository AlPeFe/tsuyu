# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/Tsuyu/Tsuyu.csproj src/Tsuyu/
RUN dotnet restore src/Tsuyu/Tsuyu.csproj

COPY src/Tsuyu/ src/Tsuyu/
RUN dotnet publish src/Tsuyu/Tsuyu.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish ./
COPY web/ ./web/

ENV TSUYU_HOST=0.0.0.0 \
    TSUYU_PORT=8765 \
    TSUYU_AUTO_INIT=true \
    TSUYU_CORS_ORIGINS=*

EXPOSE 8765

USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD ["sh", "-c", "wget -qO- http://127.0.0.1:${TSUYU_PORT:-8765}/api/health >/dev/null 2>&1 || exit 1"]

ENTRYPOINT ["/app/tsuyu", "serve"]
