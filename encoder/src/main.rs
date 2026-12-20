use std::net::SocketAddr;
use std::path::PathBuf;
use std::sync::Arc;
use std::time::Instant;

use anyhow::{Context, Result};
use axum::extract::{DefaultBodyLimit, State};
use axum::http::StatusCode;
use axum::routing::{get, post};
use axum::{Json, Router};
use gliner2_rs::{InferenceParams, SpanConfig, SpanEngine, hub};
use serde_json::{Value, json};
use tokio::sync::{mpsc, oneshot};
use tsuyu_encoder::{AnalyzeRequest, AnalyzeResponse, build_schema_tasks, map_span_output};

struct InferenceJob {
    req: AnalyzeRequest,
    reply: oneshot::Sender<Result<AnalyzeResponse>>,
}

struct AppState {
    tx: mpsc::Sender<InferenceJob>,
    model_dir: String,
    execution: String,
}

#[tokio::main]
async fn main() -> Result<()> {
    gliner2_rs::init("tsuyu-encoder");

    let host = std::env::var("TSUYU_ENCODER_HOST").unwrap_or_else(|_| "0.0.0.0".to_string());
    let port: u16 = std::env::var("TSUYU_ENCODER_PORT")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(8081);
    let model_dir = std::env::var("TSUYU_ENCODER_MODEL_DIR")
        .unwrap_or_else(|_| "/models/gliner2-multi-v1".to_string());
    let intra_threads: usize = std::env::var("TSUYU_ENCODER_THREADS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(4);
    let hub_repo = std::env::var("TSUYU_ENCODER_HUB_REPO")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());

    // SpanEngine is !Send (owns ONNX Runtime MemoryInfo pointers), so we pin it on a
    // single dedicated OS worker thread and communicate via bounded async channels.
    let (tx, mut rx) = mpsc::channel::<InferenceJob>(64);
    let (ready_tx, ready_rx) = oneshot::channel::<Result<String>>();
    let worker_model_dir = model_dir.clone();

    std::thread::Builder::new()
        .name("gliner2-worker".to_string())
        .spawn(move || {
            let cfg = match hub_repo {
                Some(repo) => {
                    let static_repo: &'static str = Box::leak(repo.into_boxed_str());
                    SpanConfig::new(PathBuf::from(&worker_model_dir))
                        .with_intra_threads(intra_threads)
                        .or_download(hub::Model::new(static_repo, hub::Layout::Flat))
                }
                None => SpanConfig::new(PathBuf::from(&worker_model_dir))
                    .with_intra_threads(intra_threads)
                    .or_download(hub::GLINER2_MULTI_V1),
            };

            eprintln!(
                "tsuyu-encoder: loading GLiNER2 ONNX model from {worker_model_dir} (threads={intra_threads})..."
            );
            let mut engine = match SpanEngine::new(cfg)
                .with_context(|| format!("Failed to initialize GLiNER2 SpanEngine from {worker_model_dir}"))
            {
                Ok(e) => e,
                Err(err) => {
                    let _ = ready_tx.send(Err(err));
                    return;
                }
            };

            let execution = format!("{:?}", engine.execution());
            eprintln!("tsuyu-encoder: ready (execution={execution})");
            let _ = ready_tx.send(Ok(execution));

            while let Some(job) = rx.blocking_recv() {
                let res = run_inference(&mut engine, &job.req);
                let _ = job.reply.send(res);
            }
        })
        .context("Failed to spawn gliner2-worker thread")?;

    let execution = ready_rx
        .await
        .context("gliner2-worker exited before signaling readiness")??;

    let state = Arc::new(AppState {
        tx,
        model_dir,
        execution,
    });

    let app = Router::new()
        .route("/health", get(health))
        .route("/analyze", post(analyze))
        .layer(DefaultBodyLimit::max(64 * 1024))
        .with_state(state);

    let addr: SocketAddr = format!("{host}:{port}")
        .parse()
        .with_context(|| format!("Invalid bind address {host}:{port}"))?;
    let listener = tokio::net::TcpListener::bind(addr).await?;
    eprintln!("tsuyu-encoder: listening on http://{addr}");

    axum::serve(listener, app)
        .with_graceful_shutdown(shutdown_signal())
        .await?;
    Ok(())
}

fn run_inference(engine: &mut SpanEngine, req: &AnalyzeRequest) -> Result<AnalyzeResponse> {
    let start = Instant::now();
    let built = build_schema_tasks(req);
    let params = InferenceParams {
        threshold: req.entity_threshold.unwrap_or(0.45),
        flat_ner: true,
        ..InferenceParams::default()
    };
    let chunker = gliner2_rs::Chunker::new(384, 64)?;
    let out = engine.extract_long_with(&req.text, &built.tasks, &params, chunker)?;
    let elapsed = start.elapsed().as_millis();
    Ok(map_span_output(&out, &built, req, elapsed))
}

async fn health(State(state): State<Arc<AppState>>) -> Json<Value> {
    Json(json!({
        "status": "ok",
        "engine": "gliner2-rs",
        "modelDir": state.model_dir,
        "execution": state.execution,
    }))
}

async fn analyze(
    State(state): State<Arc<AppState>>,
    Json(mut req): Json<AnalyzeRequest>,
) -> Result<Json<AnalyzeResponse>, (StatusCode, Json<Value>)> {
    if req.text.trim().is_empty() {
        return Err((
            StatusCode::BAD_REQUEST,
            Json(json!({ "error": "text must not be empty" })),
        ));
    }

    // Bound input size and collection count to prevent single-worker CPU DoS
    const MAX_TEXT_BYTES: usize = 16 * 1024;
    if req.text.len() > MAX_TEXT_BYTES {
        let mut end = MAX_TEXT_BYTES;
        while end > 0 && !req.text.is_char_boundary(end) {
            end -= 1;
        }
        req.text.truncate(end);
    }
    if req.collections.len() > 64 {
        req.collections.truncate(64);
    }
    if req.existing_tags.len() > 64 {
        req.existing_tags.truncate(64);
    }

    let (reply_tx, reply_rx) = oneshot::channel();
    state
        .tx
        .send(InferenceJob {
            req,
            reply: reply_tx,
        })
        .await
        .map_err(|_| {
            (
                StatusCode::SERVICE_UNAVAILABLE,
                Json(json!({ "error": "encoder worker unavailable" })),
            )
        })?;

    match reply_rx.await {
        Ok(Ok(resp)) => Ok(Json(resp)),
        Ok(Err(err)) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({ "error": format!("inference failed: {err:#}") })),
        )),
        Err(_) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({ "error": "encoder worker dropped response" })),
        )),
    }
}

async fn shutdown_signal() {
    let _ = tokio::signal::ctrl_c().await;
}
