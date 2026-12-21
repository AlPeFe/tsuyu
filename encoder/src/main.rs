use std::collections::HashMap;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use anyhow::{Context, Result, anyhow};
use axum::extract::{DefaultBodyLimit, State};
use axum::http::StatusCode;
use axum::routing::{get, post};
use axum::{Json, Router};
use ort::session::{Session, builder::GraphOptimizationLevel};
use ort::value::Tensor;
use serde::Deserialize;
use serde_json::{Map, Value, json};
use tokenizers::Tokenizer;
use tokio::sync::oneshot;
use tsuyu_encoder::{
    AnalyzeRequest, AnalyzeResponse, CONTENT_KIND_PROTOTYPES, DEFAULT_EMBEDDING_DIM, EmbedRequest,
    EmbedResponse, ScoringThresholds, dot_product, format_collection_passage,
    pick_collection_with_thresholds, pick_content_kind, pick_existing_tags,
};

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

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ModelMeta {
    #[serde(default = "default_dim")]
    embedding_dim: usize,
    #[serde(default = "default_query_prefix")]
    query_prefix: String,
    #[serde(default = "default_passage_prefix")]
    passage_prefix: String,
    #[serde(default = "default_max_len")]
    max_length: usize,
    #[serde(default)]
    min_collection_sim: Option<f32>,
    #[serde(default)]
    min_collection_margin: Option<f32>,
    #[serde(default)]
    min_collection_median_lift: Option<f32>,
    #[serde(default)]
    min_kind_sim: Option<f32>,
    #[serde(default)]
    min_tag_sim: Option<f32>,
}

impl ModelMeta {
    fn thresholds(&self) -> ScoringThresholds {
        let d = ScoringThresholds::default();
        ScoringThresholds {
            min_collection_sim: self.min_collection_sim.unwrap_or(d.min_collection_sim),
            min_collection_margin: self.min_collection_margin.unwrap_or(d.min_collection_margin),
            min_collection_median_lift: self
                .min_collection_median_lift
                .unwrap_or(d.min_collection_median_lift),
            min_kind_sim: self.min_kind_sim.unwrap_or(d.min_kind_sim),
            min_tag_sim: self.min_tag_sim.unwrap_or(d.min_tag_sim),
        }
    }
}

fn default_dim() -> usize {
    DEFAULT_EMBEDDING_DIM
}
fn default_query_prefix() -> String {
    "query: ".to_string()
}
fn default_passage_prefix() -> String {
    "passage: ".to_string()
}
fn default_max_len() -> usize {
    256
}

impl Default for ModelMeta {
    fn default() -> Self {
        Self {
            embedding_dim: default_dim(),
            query_prefix: default_query_prefix(),
            passage_prefix: default_passage_prefix(),
            max_length: default_max_len(),
            min_collection_sim: None,
            min_collection_margin: None,
            min_collection_median_lift: None,
            min_kind_sim: None,
            min_tag_sim: None,
        }
    }
}

struct BiEncoderEngine {
    session: Session,
    tokenizer: Tokenizer,
    meta: ModelMeta,
    pad_token_id: i64,
    /// Cached normalized embeddings for `"passage: ..."` strings (collections, kinds, tags)
    passage_cache: HashMap<String, Vec<f32>>,
    kind_vecs: Vec<(&'static str, Vec<f32>)>,
}

fn is_valid_hub_repo(repo: &str) -> bool {
    let mut parts = repo.split('/');
    let Some(owner) = parts.next() else { return false };
    let Some(name) = parts.next() else { return false };
    if parts.next().is_some() || owner.is_empty() || name.is_empty() || owner == "." || owner == ".." || name == "." || name == ".." {
        return false;
    }
    let valid_part = |s: &str| {
        s.len() <= 96
            && s.bytes()
                .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.'))
    };
    valid_part(owner) && valid_part(name)
}

impl BiEncoderEngine {
    fn load(
        model_dir: &Path,
        intra_threads: usize,
        hub_repo: Option<&str>,
        low_ram: bool,
    ) -> Result<Self> {
        let mut model_path = model_dir.join("model.onnx");
        let mut tok_path = model_dir.join("tokenizer.json");
        let mut cfg_path = model_dir.join("config.json");

        if (!model_path.exists() || !tok_path.exists())
            && let Some(repo_id) = hub_repo
        {
            if !is_valid_hub_repo(repo_id) {
                return Err(anyhow!("Invalid TSUYU_ENCODER_HUB_REPO format (expected owner/repo)"));
            }
            eprintln!("tsuyu-encoder: downloading ONNX model from Hugging Face repo {repo_id}...");
            let api = hf_hub::api::sync::Api::new().context("Failed to init hf-hub client")?;
            let repo = api.model(repo_id.to_string());
            model_path = repo
                .get("model.onnx")
                .with_context(|| format!("Failed to fetch model.onnx from {repo_id}"))?;
            tok_path = repo
                .get("tokenizer.json")
                .with_context(|| format!("Failed to fetch tokenizer.json from {repo_id}"))?;
            if let Ok(p) = repo.get("config.json") {
                cfg_path = p;
            }
        }

        if !model_path.exists() {
            return Err(anyhow!(
                "Missing ONNX model at {} (set TSUYU_ENCODER_MODEL_DIR or TSUYU_ENCODER_HUB_REPO)",
                model_path.display()
            ));
        }
        if !tok_path.exists() {
            return Err(anyhow!(
                "Missing tokenizer.json at {}",
                tok_path.display()
            ));
        }

        let meta: ModelMeta = if cfg_path.exists() {
            std::fs::read_to_string(&cfg_path)
                .ok()
                .and_then(|s| serde_json::from_str(&s).ok())
                .unwrap_or_default()
        } else {
            ModelMeta::default()
        };

        let tokenizer = Tokenizer::from_file(&tok_path)
            .map_err(|e| anyhow!("Failed to load tokenizer {}: {e}", tok_path.display()))?;
        let pad_token_id = tokenizer.token_to_id("<pad>").unwrap_or(1) as i64;

        let mut builder = Session::builder()
            .map_err(|e| anyhow!("ort builder failed: {e}"))?
            .with_optimization_level(GraphOptimizationLevel::Level3)
            .map_err(|e| anyhow!("ort opt level failed: {e}"))?
            .with_intra_threads(intra_threads)
            .map_err(|e| anyhow!("ort intra threads failed: {e}"))?
            .with_inter_threads(1)
            .map_err(|e| anyhow!("ort inter threads failed: {e}"))?;

        if low_ram {
            builder = builder
                .with_memory_pattern(false)
                .map_err(|e| anyhow!("ort memory pattern failed: {e}"))?
                .with_execution_providers([ort::ep::CPU::default()
                    .with_arena_allocator(false)
                    .build()])
                .map_err(|e| anyhow!("ort cpu ep failed: {e}"))?;
        }

        let session = builder
            .commit_from_file(&model_path)
            .map_err(|e| anyhow!("Failed to load ONNX session from {}: {e}", model_path.display()))?;

        let mut engine = Self {
            session,
            tokenizer,
            meta,
            pad_token_id,
            passage_cache: HashMap::new(),
            kind_vecs: Vec::new(),
        };

        // Precompute the 9 contentKind prototype vectors once at startup (~30 ms)
        let proto_texts: Vec<String> = CONTENT_KIND_PROTOTYPES
            .iter()
            .map(|(_, desc)| (*desc).to_string())
            .collect();
        let proto_embs = engine.embed_batch(&proto_texts, false)?;
        engine.kind_vecs = CONTENT_KIND_PROTOTYPES
            .iter()
            .zip(proto_embs)
            .map(|((k, _), v)| (*k, v))
            .collect();

        if low_ram {
            // Reclaim temporary protobuf / graph-optimization heap immediately after session load
            release_unused_heap();
        }

        Ok(engine)
    }

    fn embed_batch(&mut self, texts: &[String], is_query: bool) -> Result<Vec<Vec<f32>>> {
        if texts.is_empty() {
            return Ok(Vec::new());
        }
        let prefix = if is_query {
            &self.meta.query_prefix
        } else {
            &self.meta.passage_prefix
        };
        let max_len = self.meta.max_length.clamp(32, 512);

        let mut encoded_ids: Vec<Vec<i64>> = Vec::with_capacity(texts.len());
        let mut max_seq = 0usize;
        for raw in texts {
            let trimmed = raw.trim();
            let prefixed = if !prefix.is_empty() && !trimmed.starts_with(prefix) {
                format!("{prefix}{trimmed}")
            } else {
                trimmed.to_string()
            };
            let enc = self
                .tokenizer
                .encode(prefixed, true)
                .map_err(|e| anyhow!("Tokenization failed: {e}"))?;
            let mut ids: Vec<i64> = enc.get_ids().iter().map(|&id| id as i64).collect();
            if ids.len() > max_len {
                let last = *ids.last().unwrap_or(&2);
                ids.truncate(max_len - 1);
                ids.push(last);
            }
            if ids.is_empty() {
                ids.push(0);
                ids.push(2);
            }
            max_seq = max_seq.max(ids.len());
            encoded_ids.push(ids);
        }

        let batch = encoded_ids.len();
        let mut flat_ids = vec![self.pad_token_id; batch * max_seq];
        let mut flat_mask = vec![0i64; batch * max_seq];
        for (row, ids) in encoded_ids.iter().enumerate() {
            let base = row * max_seq;
            for (col, &id) in ids.iter().enumerate() {
                flat_ids[base + col] = id;
                flat_mask[base + col] = 1;
            }
        }

        let ids_tensor = Tensor::<i64>::from_array(([batch, max_seq], flat_ids))?;
        let mask_tensor = Tensor::<i64>::from_array(([batch, max_seq], flat_mask))?;

        let outputs = self.session.run(ort::inputs![
            "input_ids" => ids_tensor,
            "attention_mask" => mask_tensor
        ])?;

        let (shape, data) = outputs[0].try_extract_tensor::<f32>()?;
        let dim = if shape.len() >= 2 {
            shape[1] as usize
        } else {
            self.meta.embedding_dim
        };

        let mut result = Vec::with_capacity(batch);
        for row in 0..batch {
            let slice = &data[row * dim..(row + 1) * dim];
            // Ensure unit L2 norm even if a custom ONNX export skipped trailing Normalize
            let norm = slice.iter().map(|x| x * x).sum::<f32>().sqrt();
            if norm > 1e-6 && (norm - 1.0).abs() > 1e-3 {
                result.push(slice.iter().map(|x| x / norm).collect());
            } else {
                result.push(slice.to_vec());
            }
        }
        Ok(result)
    }

    fn embed_passages_cached(&mut self, passages: &[String]) -> Result<Vec<Vec<f32>>> {
        let mut missing_idx = Vec::new();
        let mut missing_texts = Vec::new();
        for (i, p) in passages.iter().enumerate() {
            if !self.passage_cache.contains_key(p) {
                missing_idx.push(i);
                missing_texts.push(p.clone());
            }
        }
        if !missing_texts.is_empty() {
            // Keep cache bounded so arbitrary user edits never leak memory
            if self.passage_cache.len() + missing_texts.len() > 2048 {
                self.passage_cache.clear();
            }
            let computed = self.embed_batch(&missing_texts, false)?;
            for (text, vec) in missing_texts.into_iter().zip(computed) {
                self.passage_cache.insert(text, vec);
            }
        }
        Ok(passages
            .iter()
            .map(|p| self.passage_cache.get(p).cloned().unwrap_or_default())
            .collect())
    }

    fn analyze(&mut self, req: &AnalyzeRequest) -> Result<AnalyzeResponse> {
        let start = Instant::now();

        // E5 asymmetric convention: bookmark text as "query: ..." matches collection "passage: ..."
        // Also embed as passage when returning the stored bookmark vector for semantic search!
        let query_vec = self.embed_batch(&[req.text.clone()], true)?.pop().unwrap_or_default();

        // 1. Score collections (skipping "unsorted")
        let candidate_cols: Vec<_> = req
            .collections
            .iter()
            .filter(|c| !c.id.eq_ignore_ascii_case("unsorted"))
            .collect();

        let thresholds = self.meta.thresholds();
        let (collection_id, collection_score) = if candidate_cols.is_empty() {
            ("unsorted".to_string(), 0.0)
        } else {
            let col_passages: Vec<String> = candidate_cols
                .iter()
                .map(|c| format_collection_passage(c))
                .collect();
            let col_vecs = self.embed_passages_cached(&col_passages)?;
            let scored: Vec<(String, f32)> = candidate_cols
                .iter()
                .zip(col_vecs.iter())
                .map(|(c, v)| (c.id.clone(), dot_product(&query_vec, v)))
                .collect();
            pick_collection_with_thresholds(&scored, thresholds, req.collection_threshold)
        };

        // 2. Score content kinds (cached prototypes, < 0.01 ms)
        let kind_scores: Vec<(&str, f32)> = self
            .kind_vecs
            .iter()
            .map(|(k, v)| (*k, dot_product(&query_vec, v)))
            .collect();
        let content_kind = pick_content_kind(&kind_scores, thresholds.min_kind_sim);

        // 3. Optionally suggest matching existing tags (cached)
        let max_tags = req.max_tags.unwrap_or(5).min(12);
        let tags = if !req.existing_tags.is_empty() && max_tags > 0 {
            let tag_vecs = self.embed_passages_cached(&req.existing_tags)?;
            let tag_scores: Vec<(String, f32)> = req
                .existing_tags
                .iter()
                .zip(tag_vecs.iter())
                .map(|(t, v)| (t.clone(), dot_product(&query_vec, v)))
                .collect();
            pick_existing_tags(&tag_scores, max_tags, thresholds.min_tag_sim)
        } else {
            Vec::new()
        };

        let embedding = if req.include_embedding.unwrap_or(true) {
            if self.meta.query_prefix == self.meta.passage_prefix {
                // Symmetric models (e.g. Granite) share the exact same vector for query & passage!
                Some(query_vec)
            } else {
                Some(self.embed_batch(&[req.text.clone()], false)?.pop().unwrap_or(query_vec))
            }
        } else {
            None
        };

        Ok(AnalyzeResponse {
            collection_id,
            collection_score,
            content_kind,
            tags,
            extracted: Map::new(),
            entities: Vec::new(),
            embedding,
            latency_ms: start.elapsed().as_millis(),
            engine: "e5-bi-encoder".to_string(),
        })
    }
}

enum WorkerJob {
    Analyze {
        req: AnalyzeRequest,
        reply: oneshot::Sender<Result<AnalyzeResponse>>,
    },
    Embed {
        req: EmbedRequest,
        reply: oneshot::Sender<Result<EmbedResponse>>,
    },
}

struct AppState {
    tx: std::sync::mpsc::SyncSender<WorkerJob>,
    model_dir: String,
    embedding_dim: usize,
    loaded: Arc<AtomicBool>,
    idle_unload_secs: u64,
}

#[tokio::main]
async fn main() -> Result<()> {
    let host = std::env::var("TSUYU_ENCODER_HOST").unwrap_or_else(|_| "0.0.0.0".to_string());
    let port: u16 = std::env::var("TSUYU_ENCODER_PORT")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(8081);
    let model_dir = std::env::var("TSUYU_ENCODER_MODEL_DIR")
        .unwrap_or_else(|_| "/models/e5-small".to_string());
    let intra_threads: usize = std::env::var("TSUYU_ENCODER_THREADS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(4);
    // Default 300s auto-unloads ONNX sessions after 5 min idle (~15-20 MiB RAM on N100)
    // and reloads cleanly on demand in ~105-200 ms. Set 0 to keep always resident.
    let idle_unload_secs: u64 = std::env::var("TSUYU_ENCODER_IDLE_SECS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(300);
    let low_ram: bool = std::env::var("TSUYU_ENCODER_LOW_RAM")
        .ok()
        .map(|s| !matches!(s.trim().to_ascii_lowercase().as_str(), "0" | "false" | "no"))
        .unwrap_or(true);
    let hub_repo: Option<String> = std::env::var("TSUYU_ENCODER_HUB_REPO")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());

    let (tx, rx) = std::sync::mpsc::sync_channel::<WorkerJob>(128);
    let (ready_tx, ready_rx) = oneshot::channel::<Result<usize>>();
    let worker_model_dir = PathBuf::from(&model_dir);
    let loaded_flag = Arc::new(AtomicBool::new(false));
    let worker_loaded = Arc::clone(&loaded_flag);

    std::thread::Builder::new()
        .name("e5-encoder-worker".to_string())
        .spawn(move || {
            let load_engine = || {
                BiEncoderEngine::load(&worker_model_dir, intra_threads, hub_repo.as_deref(), low_ram)
            };

            eprintln!(
                "tsuyu-encoder: loading bi-encoder ONNX model from {} (threads={intra_threads}, low_ram={low_ram}, idle_unload={idle_unload_secs}s)...",
                worker_model_dir.display()
            );
            let mut engine_opt: Option<BiEncoderEngine> = match load_engine() {
                Ok(e) => {
                    let dim = e.meta.embedding_dim;
                    worker_loaded.store(true, Ordering::Relaxed);
                    eprintln!("tsuyu-encoder: ready (engine=e5-bi-encoder, dim={dim})");
                    let _ = ready_tx.send(Ok(dim));
                    Some(e)
                }
                Err(err) => {
                    let _ = ready_tx.send(Err(err));
                    return;
                }
            };

            let mut last_used = Instant::now();
            let handle_job = |engine_opt: &mut Option<BiEncoderEngine>, job: WorkerJob| {
                if engine_opt.is_none() {
                    eprintln!("tsuyu-encoder: reloading ONNX model on demand...");
                    match load_engine() {
                        Ok(e) => {
                            *engine_opt = Some(e);
                            worker_loaded.store(true, Ordering::Relaxed);
                        }
                        Err(err) => {
                            match job {
                                WorkerJob::Analyze { reply, .. } => {
                                    let _ = reply.send(Err(err));
                                }
                                WorkerJob::Embed { reply, .. } => {
                                    let _ = reply.send(Err(err));
                                }
                            }
                            return;
                        }
                    }
                }
                let eng = engine_opt.as_mut().unwrap();
                match job {
                    WorkerJob::Analyze { req, reply } => {
                        let _ = reply.send(eng.analyze(&req));
                    }
                    WorkerJob::Embed { req, reply } => {
                        let t0 = Instant::now();
                        let is_query = !matches!(req.mode.as_deref(), Some("passage"));
                        let res = eng.embed_batch(&req.texts, is_query).map(|embeddings| {
                            let dim = embeddings
                                .first()
                                .map(|v| v.len())
                                .unwrap_or(eng.meta.embedding_dim);
                            EmbedResponse {
                                embeddings,
                                dim,
                                latency_ms: t0.elapsed().as_millis(),
                                engine: "e5-bi-encoder".to_string(),
                            }
                        });
                        let _ = reply.send(res);
                    }
                }
            };

            loop {
                let next_job = if idle_unload_secs == 0 || engine_opt.is_none() {
                    match rx.recv() {
                        Ok(job) => Some(job),
                        Err(_) => break,
                    }
                } else {
                    let idle_limit = Duration::from_secs(idle_unload_secs);
                    let remaining = idle_limit.saturating_sub(last_used.elapsed());
                    if remaining.is_zero() {
                        None
                    } else {
                        match rx.recv_timeout(remaining) {
                            Ok(job) => Some(job),
                            Err(std::sync::mpsc::RecvTimeoutError::Timeout) => None,
                            Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => break,
                        }
                    }
                };

                match next_job {
                    Some(job) => {
                        handle_job(&mut engine_opt, job);
                        last_used = Instant::now();
                    }
                    None => {
                        if engine_opt.is_some() {
                            eprintln!(
                                "tsuyu-encoder: idle for {idle_unload_secs}s — unloading ONNX model"
                            );
                            engine_opt = None;
                            worker_loaded.store(false, Ordering::Relaxed);
                            release_unused_heap();
                        }
                    }
                }
            }
        })
        .context("Failed to spawn e5-encoder-worker thread")?;

    let embedding_dim = ready_rx
        .await
        .context("e5-encoder-worker exited before signaling readiness")??;

    let state = Arc::new(AppState {
        tx,
        model_dir,
        embedding_dim,
        loaded: loaded_flag,
        idle_unload_secs,
    });

    let app = Router::new()
        .route("/health", get(health))
        .route("/analyze", post(analyze))
        .route("/embed", post(embed))
        .layer(DefaultBodyLimit::max(256 * 1024))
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

async fn health(State(state): State<Arc<AppState>>) -> Json<Value> {
    Json(json!({
        "status": "ok",
        "engine": "e5-bi-encoder",
        "modelDir": state.model_dir,
        "embeddingDim": state.embedding_dim,
        "modelLoaded": state.loaded.load(Ordering::Relaxed),
        "idleUnloadSecs": state.idle_unload_secs,
    }))
}

fn truncate_utf8(s: &mut String, max_bytes: usize) {
    if s.len() > max_bytes {
        let mut end = max_bytes;
        while end > 0 && !s.is_char_boundary(end) {
            end -= 1;
        }
        s.truncate(end);
    }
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
    truncate_utf8(&mut req.text, 8 * 1024);
    if req.collections.len() > 64 {
        req.collections.truncate(64);
    }
    if req.existing_tags.len() > 64 {
        req.existing_tags.truncate(64);
    }

    let (reply_tx, reply_rx) = oneshot::channel();
    state
        .tx
        .try_send(WorkerJob::Analyze {
            req,
            reply: reply_tx,
        })
        .map_err(|_| {
            (
                StatusCode::SERVICE_UNAVAILABLE,
                Json(json!({ "error": "encoder worker busy or unavailable" })),
            )
        })?;

    match reply_rx.await {
        Ok(Ok(resp)) => Ok(Json(resp)),
        Ok(Err(err)) => {
            eprintln!("tsuyu-encoder: analyze error: {err:#}");
            Err((
                StatusCode::INTERNAL_SERVER_ERROR,
                Json(json!({ "error": "inference failed" })),
            ))
        }
        Err(_) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({ "error": "encoder worker dropped response" })),
        )),
    }
}

async fn embed(
    State(state): State<Arc<AppState>>,
    Json(mut req): Json<EmbedRequest>,
) -> Result<Json<EmbedResponse>, (StatusCode, Json<Value>)> {
    if req.texts.is_empty() {
        return Err((
            StatusCode::BAD_REQUEST,
            Json(json!({ "error": "texts must not be empty" })),
        ));
    }
    if req.texts.len() > 64 {
        req.texts.truncate(64);
    }
    for t in &mut req.texts {
        truncate_utf8(t, 4 * 1024);
    }

    let (reply_tx, reply_rx) = oneshot::channel();
    state
        .tx
        .try_send(WorkerJob::Embed {
            req,
            reply: reply_tx,
        })
        .map_err(|_| {
            (
                StatusCode::SERVICE_UNAVAILABLE,
                Json(json!({ "error": "encoder worker busy or unavailable" })),
            )
        })?;

    match reply_rx.await {
        Ok(Ok(resp)) => Ok(Json(resp)),
        Ok(Err(err)) => {
            eprintln!("tsuyu-encoder: embed error: {err:#}");
            Err((
                StatusCode::INTERNAL_SERVER_ERROR,
                Json(json!({ "error": "embed failed" })),
            ))
        }
        Err(_) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({ "error": "encoder worker dropped response" })),
        )),
    }
}

async fn shutdown_signal() {
    let _ = tokio::signal::ctrl_c().await;
}
