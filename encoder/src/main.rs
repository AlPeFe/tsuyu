use std::net::SocketAddr;
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use anyhow::{Context, Result};
use axum::extract::{DefaultBodyLimit, State};
use axum::http::StatusCode;
use axum::routing::{get, post};
use axum::{Json, Router};
use gliner2_rs::{InferenceParams, SpanConfig, SpanEngine, hub};
use serde_json::{Value, json};
use tokio::sync::{mpsc, oneshot};
use tsuyu_encoder::{AnalyzeRequest, AnalyzeResponse, build_schema_tasks, map_span_output};

#[cfg(target_env = "gnu")]
unsafe extern "C" {
    fn malloc_trim(pad: usize) -> std::ffi::c_int;
}

fn release_unused_heap() {
    #[cfg(target_env = "gnu")]
    unsafe {
        let _ = malloc_trim(0);
    }
}

struct InferenceJob {
    req: AnalyzeRequest,
    reply: oneshot::Sender<Result<AnalyzeResponse>>,
}

struct AppState {
    tx: mpsc::Sender<InferenceJob>,
    model_dir: String,
    execution: String,
    loaded: Arc<AtomicBool>,
    idle_unload_secs: u64,
}

fn build_span_config(model_dir: &str, intra_threads: usize, hub_repo: Option<&'static str>) -> SpanConfig {
    match hub_repo {
        Some(repo) => SpanConfig::new(PathBuf::from(model_dir))
            .with_intra_threads(intra_threads)
            .or_download(hub::Model::new(repo, hub::Layout::Flat)),
        None => SpanConfig::new(PathBuf::from(model_dir))
            .with_intra_threads(intra_threads)
            .or_download(hub::GLINER2_MULTI_V1),
    }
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
    let idle_unload_secs: u64 = std::env::var("TSUYU_ENCODER_IDLE_SECS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(300);
    let hub_repo: Option<&'static str> = std::env::var("TSUYU_ENCODER_HUB_REPO")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .map(|s| -> &'static str { Box::leak(s.into_boxed_str()) });

    // SpanEngine is !Send (owns ONNX Runtime MemoryInfo pointers), so we pin it on a
    // single dedicated OS worker thread and communicate via bounded async channels.
    // When idle_unload_secs > 0, the engine is dropped after inactivity to free RAM
    // on low-memory hosts (e.g. N100) and reloaded on demand in ~0.3s.
    let (tx, mut rx) = mpsc::channel::<InferenceJob>(64);
    let (ready_tx, ready_rx) = oneshot::channel::<Result<String>>();
    let worker_model_dir = model_dir.clone();
    let loaded_flag = Arc::new(AtomicBool::new(false));
    let worker_loaded = Arc::clone(&loaded_flag);

    std::thread::Builder::new()
        .name("gliner2-worker".to_string())
        .spawn(move || {
            let load_engine = || -> Result<SpanEngine> {
                let cfg = build_span_config(&worker_model_dir, intra_threads, hub_repo);
                SpanEngine::new(cfg).with_context(|| {
                    format!("Failed to initialize GLiNER2 SpanEngine from {worker_model_dir}")
                })
            };

            eprintln!(
                "tsuyu-encoder: loading GLiNER2 ONNX model from {worker_model_dir} (threads={intra_threads}, idle_unload={idle_unload_secs}s)..."
            );
            let mut engine_opt: Option<SpanEngine> = match load_engine() {
                Ok(e) => {
                    let exec = format!("{:?}", e.execution());
                    worker_loaded.store(true, Ordering::Relaxed);
                    eprintln!("tsuyu-encoder: ready (execution={exec})");
                    let _ = ready_tx.send(Ok(exec));
                    Some(e)
                }
                Err(err) => {
                    let _ = ready_tx.send(Err(err));
                    return;
                }
            };

            let mut last_used = Instant::now();
            loop {
                match rx.try_recv() {
                    Ok(job) => {
                        if engine_opt.is_none() {
                            eprintln!("tsuyu-encoder: reloading ONNX model on demand...");
                            match load_engine() {
                                Ok(e) => {
                                    engine_opt = Some(e);
                                    worker_loaded.store(true, Ordering::Relaxed);
                                }
                                Err(err) => {
                                    let _ = job.reply.send(Err(err));
                                    continue;
                                }
                            }
                        }
                        let res = run_inference(engine_opt.as_mut().unwrap(), &job.req);
                        last_used = Instant::now();
                        let _ = job.reply.send(res);
                    }
                    Err(mpsc::error::TryRecvError::Disconnected) => break,
                    Err(mpsc::error::TryRecvError::Empty) => {
                        if idle_unload_secs > 0
                            && engine_opt.is_some()
                            && last_used.elapsed() >= Duration::from_secs(idle_unload_secs)
                        {
                            eprintln!(
                                "tsuyu-encoder: idle for {idle_unload_secs}s — unloading ONNX model to free RAM"
                            );
                            engine_opt = None;
                            worker_loaded.store(false, Ordering::Relaxed);
                            release_unused_heap();
                        }
                        if engine_opt.is_none() {
                            // Block cleanly with zero CPU wakeups while unloaded
                            match rx.blocking_recv() {
                                Some(job) => {
                                    eprintln!("tsuyu-encoder: reloading ONNX model on demand...");
                                    match load_engine() {
                                        Ok(e) => {
                                            engine_opt = Some(e);
                                            worker_loaded.store(true, Ordering::Relaxed);
                                            let res = run_inference(engine_opt.as_mut().unwrap(), &job.req);
                                            last_used = Instant::now();
                                            let _ = job.reply.send(res);
                                        }
                                        Err(err) => {
                                            let _ = job.reply.send(Err(err));
                                        }
                                    }
                                }
                                None => break,
                            }
                        } else {
                            std::thread::sleep(Duration::from_millis(500));
                        }
                    }
                }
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
        loaded: loaded_flag,
        idle_unload_secs,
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
        "modelLoaded": state.loaded.load(Ordering::Relaxed),
        "idleUnloadSecs": state.idle_unload_secs,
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
