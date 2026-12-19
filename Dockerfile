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

ARG INSTALL_EXTRAS=true
RUN if [ "$INSTALL_EXTRAS" = "true" ]; then \
      set -eux; \
      apt-get update; \
      apt-get install -y --no-install-recommends ca-certificates curl wget xz-utils; \
      ARCH="$(dpkg --print-architecture)"; \
      case "$ARCH" in \
        amd64) YTDLP_ASSET="yt-dlp_linux"; MAGIKA_TRIPLE="x86_64-unknown-linux-gnu" ;; \
        arm64) YTDLP_ASSET="yt-dlp_linux_aarch64"; MAGIKA_TRIPLE="aarch64-unknown-linux-gnu" ;; \
        *) YTDLP_ASSET=""; MAGIKA_TRIPLE="" ;; \
      esac; \
      if [ -n "$YTDLP_ASSET" ]; then \
        curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/latest/download/${YTDLP_ASSET}" -o /usr/local/bin/yt-dlp \
          && chmod 0755 /usr/local/bin/yt-dlp \
          || echo "Warning: yt-dlp standalone binary install skipped"; \
      fi; \
      if [ -n "$MAGIKA_TRIPLE" ]; then \
        MAGIKA_TAG="$(curl -fsSL 'https://api.github.com/repos/google/magika/releases?per_page=20' \
          | grep -oE '"tag_name"\s*:\s*"cli/v[0-9]+\.[0-9]+\.[0-9]+"' \
          | head -n1 \
          | sed -E 's/.*"([^"]+)"/\1/' || true)"; \
        if [ -z "$MAGIKA_TAG" ]; then \
          MAGIKA_TAG="$(curl -fsSL 'https://api.github.com/repos/google/magika/releases?per_page=20' \
            | grep -oE '"tag_name"\s*:\s*"cli/v[^"]+"' \
            | head -n1 \
            | sed -E 's/.*"([^"]+)"/\1/' || true)"; \
        fi; \
        if [ -n "$MAGIKA_TAG" ]; then \
          TMP_DIR="$(mktemp -d)"; \
          if curl -fsSL "https://github.com/google/magika/releases/download/${MAGIKA_TAG}/magika-cli-${MAGIKA_TRIPLE}.tar.xz" -o "${TMP_DIR}/magika.tar.xz" \
            && tar -xJf "${TMP_DIR}/magika.tar.xz" -C "${TMP_DIR}" \
            && MAGIKA_BIN="$(find "${TMP_DIR}" -type f -name magika | head -n1)" \
            && [ -n "$MAGIKA_BIN" ]; then \
            install -m 0755 "$MAGIKA_BIN" /usr/local/bin/magika; \
          else \
            echo "Warning: magika standalone binary install skipped"; \
          fi; \
          rm -rf "$TMP_DIR"; \
        else \
          echo "Warning: magika release tag lookup skipped"; \
        fi; \
      fi; \
      apt-get purge -y --auto-remove curl xz-utils || true; \
      rm -rf /var/lib/apt/lists/*; \
    fi

ENV TSUYU_HOST=0.0.0.0 \
    TSUYU_PORT=8765 \
    TSUYU_AUTO_INIT=true \
    TSUYU_CORS_ORIGINS=*

EXPOSE 8765

USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD ["sh", "-c", "wget -qO- http://127.0.0.1:${TSUYU_PORT:-8765}/api/health >/dev/null 2>&1 || exit 1"]

ENTRYPOINT ["/app/tsuyu", "serve"]
