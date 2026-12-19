# syntax=docker/dockerfile:1

FROM rust:1-slim-bookworm AS build
WORKDIR /src

RUN apt-get update \
    && apt-get install -y --no-install-recommends pkg-config ca-certificates \
    && rm -rf /var/lib/apt/lists/*

COPY Cargo.toml Cargo.lock ./
COPY src/ ./src/
RUN cargo build --release --locked

FROM debian:bookworm-slim AS runtime
WORKDIR /app

ARG ORT_VERSION=1.23.2

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl wget \
    && ARCH="$(dpkg --print-architecture)" \
    && case "$ARCH" in \
         amd64) ORT_ARCH="x64" ;; \
         arm64) ORT_ARCH="aarch64" ;; \
         *) echo "Unsupported arch: $ARCH" >&2; exit 1 ;; \
       esac \
    && curl -fsSL "https://github.com/microsoft/onnxruntime/releases/download/v${ORT_VERSION}/onnxruntime-linux-${ORT_ARCH}-${ORT_VERSION}.tgz" -o /tmp/ort.tgz \
    && tar -xzf /tmp/ort.tgz -C /tmp \
    && cp /tmp/onnxruntime-linux-${ORT_ARCH}-${ORT_VERSION}/lib/libonnxruntime.so* /usr/local/lib/ \
    && ldconfig \
    && rm -rf /tmp/ort.tgz /tmp/onnxruntime-linux-* \
    && apt-get purge -y --auto-remove curl \
    && rm -rf /var/lib/apt/lists/* \
    && useradd -m -u 10001 tsuyu \
    && mkdir -p /models/gliner2-multi-v1 /home/tsuyu/.cache/huggingface \
    && chown -R tsuyu:tsuyu /models /home/tsuyu

COPY --from=build /src/target/release/tsuyu-encoder /usr/local/bin/tsuyu-encoder

ENV ORT_DYLIB_PATH=/usr/local/lib/libonnxruntime.so \
    HF_HOME=/home/tsuyu/.cache/huggingface \
    TSUYU_ENCODER_HOST=0.0.0.0 \
    TSUYU_ENCODER_PORT=8081 \
    TSUYU_ENCODER_MODEL_DIR=/models/gliner2-multi-v1 \
    TSUYU_ENCODER_THREADS=4

EXPOSE 8081

USER tsuyu

HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
  CMD ["sh", "-c", "wget -qO- http://127.0.0.1:${TSUYU_ENCODER_PORT:-8081}/health >/dev/null 2>&1 || exit 1"]

ENTRYPOINT ["/usr/local/bin/tsuyu-encoder"]
