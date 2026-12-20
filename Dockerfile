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
ARG YTDLP_VERSION=2026.12.12
ARG YTDLP_SHA256_AMD64=57fb976d662123be366065e364f0f4a8924007c2988c7b1ca3b309201333cc7a
ARG YTDLP_SHA256_ARM64=13bfe554bc33a4c476a57f95484ddc3003a67d57381002ce2193005b84cbb81a
ARG MAGIKA_TAG=cli/v1.1.0
ARG MAGIKA_SHA256_AMD64=6b4c1010c84d1f4f06205ccef4597f1690bcd7744f46d841eee26426bc100485
ARG MAGIKA_SHA256_ARM64=2183e4745e1f0e59d1b7066d1ff88fe409b38c9ebf119a9de6a81afd10e6aaf7

RUN if [ "$INSTALL_EXTRAS" = "true" ]; then \
      set -eux; \
      apt-get update; \
      apt-get install -y --no-install-recommends ca-certificates curl wget xz-utils; \
      ARCH="$(dpkg --print-architecture)"; \
      case "$ARCH" in \
        amd64) \
          YTDLP_ASSET="yt-dlp_linux"; YTDLP_SHA="$YTDLP_SHA256_AMD64"; \
          MAGIKA_TRIPLE="x86_64-unknown-linux-gnu"; MAGIKA_SHA="$MAGIKA_SHA256_AMD64" ;; \
        arm64) \
          YTDLP_ASSET="yt-dlp_linux_aarch64"; YTDLP_SHA="$YTDLP_SHA256_ARM64"; \
          MAGIKA_TRIPLE="aarch64-unknown-linux-gnu"; MAGIKA_SHA="$MAGIKA_SHA256_ARM64" ;; \
        *) \
          YTDLP_ASSET=""; YTDLP_SHA=""; MAGIKA_TRIPLE=""; MAGIKA_SHA="" ;; \
      esac; \
      if [ -n "$YTDLP_ASSET" ]; then \
        curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/${YTDLP_ASSET}" -o /tmp/yt-dlp; \
        echo "${YTDLP_SHA}  /tmp/yt-dlp" | sha256sum -c -; \
        install -m 0755 /tmp/yt-dlp /usr/local/bin/yt-dlp; \
        rm -f /tmp/yt-dlp; \
      fi; \
      if [ -n "$MAGIKA_TRIPLE" ]; then \
        TMP_DIR="$(mktemp -d)"; \
        curl -fsSL "https://github.com/google/magika/releases/download/${MAGIKA_TAG}/magika-cli-${MAGIKA_TRIPLE}.tar.xz" -o "${TMP_DIR}/magika.tar.xz"; \
        echo "${MAGIKA_SHA}  ${TMP_DIR}/magika.tar.xz" | sha256sum -c -; \
        tar -xJf "${TMP_DIR}/magika.tar.xz" -C "${TMP_DIR}"; \
        MAGIKA_BIN="$(find "${TMP_DIR}" -type f -name magika | head -n1)"; \
        install -m 0755 "$MAGIKA_BIN" /usr/local/bin/magika; \
        rm -rf "$TMP_DIR"; \
      fi; \
      apt-get purge -y --auto-remove curl xz-utils || true; \
      rm -rf /var/lib/apt/lists/*; \
    fi

ENV TSUYU_HOST=0.0.0.0 \
    TSUYU_PORT=8765 \
    TSUYU_AUTO_INIT=true \
    TSUYU_CORS_ORIGINS=""

EXPOSE 8765

USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD ["sh", "-c", "wget -qO- http://127.0.0.1:${TSUYU_PORT:-8765}/api/health >/dev/null 2>&1 || exit 1"]

ENTRYPOINT ["/app/tsuyu", "serve"]
