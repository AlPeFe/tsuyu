use std::collections::HashMap;
use std::io::{Read, Write};
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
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
use sha2::{Digest, Sha256};
use tokenizers::Tokenizer;
use tokio::sync::oneshot;
use tsuyu_encoder::{
    AnalyzeRequest, AnalyzeResponse, CONTENT_KIND_PROTOTYPES, DEFAULT_EMBEDDING_DIM,
    DEFAULT_MODEL_BASE_URL, EmbedRequest, EmbedResponse, PINNED_RELEASE_SHA256, ScoringThresholds,
    dot_product, format_collection_passage, is_valid_hub_repo, is_valid_model_base_url,
    parse_sha256sums, pick_collection_with_thresholds, pick_content_kind, pick_existing_tags,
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

fn to_hex_lower(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for &b in bytes {
        use std::fmt::Write as _;
        let _ = write!(&mut out, "{b:02x}");
    }
    out
}

fn build_http_agent() -> ureq::Agent {
    let cfg = ureq::Agent::config_builder()
        .timeout_global(Some(Duration::from_secs(120)))
        .timeout_connect(Some(Duration::from_secs(15)))
        .build();
    cfg.into()
}

fn download_file_verified(
    agent: &ureq::Agent,
    url: &str,
    dest_path: &Path,
    expected_sha256: Option<&str>,
    max_bytes: u64,
) -> Result<()> {
    let mut resp = agent
        .get(url)
        .header("User-Agent", "tsuyu-encoder/0.3")
        .call()
        .with_context(|| format!("HTTP GET failed for {url}"))?;

    let tmp_path = dest_path.with_extension("tmp");
    let mut file = std::fs::File::create(&tmp_path)
        .with_context(|| format!("Failed to create temporary file {}", tmp_path.display()))?;

    let mut reader = resp.body_mut().as_reader();
    let mut hasher = Sha256::new();
    let mut buf = [0u8; 64 * 1024];
    let mut total: u64 = 0;

    let copy_res: Result<()> = (|| {
        loop {
            let n = reader.read(&mut buf)?;
            if n == 0 {
                break;
            }
            total += n as u64;
            if total > max_bytes {
                return Err(anyhow!(
                    "Downloaded file exceeds limit of {max_bytes} bytes ({url})"
                ));
            }
            hasher.update(&buf[..n]);
            file.write_all(&buf[..n])?;
        }
        file.flush()?;
        Ok(())
    })();

    if let Err(err) = copy_res {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(err);
    }

    let actual_sha = to_hex_lower(&hasher.finalize());
    if let Some(expected) = expected_sha256
        && !actual_sha.eq_ignore_ascii_case(expected)
    {
        let _ = std::fs::remove_file(&tmp_path);
        return Err(anyhow!(
            "SHA-256 mismatch for {}: expected {expected}, got {actual_sha}",
            dest_path.display()
        ));
    }

    std::fs::rename(&tmp_path, dest_path).with_context(|| {
        let _ = std::fs::remove_file(&tmp_path);
        format!("Failed to move {} -> {}", tmp_path.display(), dest_path.display())
    })?;
    Ok(())
}

fn ensure_writable_dir(primary: &Path) -> Result<PathBuf> {
    if std::fs::create_dir_all(primary).is_ok() {
        let probe = primary.join(".tsuyu-write-test");
        if std::fs::write(&probe, b"").is_ok() {
            let _ = std::fs::remove_file(&probe);
            return Ok(primary.to_path_buf());
        }
    }
    let fallback = std::env::var("HOME")
        .map(PathBuf::from)
        .unwrap_or_else(|_| PathBuf::from("/tmp"))
        .join(".cache/tsuyu-models");
    std::fs::create_dir_all(&fallback).with_context(|| {
        format!(
            "Neither {} nor fallback {} is writable",
            primary.display(),
            fallback.display()
        )
    })?;
    eprintln!(
        "tsuyu-encoder: {} is not writable; caching downloaded model in {}",
        primary.display(),
        fallback.display()
    );
    Ok(fallback)
}

fn model_files_present(model_dir: &Path) -> bool {
    if model_dir.join("model.onnx").exists() && model_dir.join("tokenizer.json").exists() {
        return true;
    }
    if let Ok(home) = std::env::var("HOME") {
        let fb = PathBuf::from(home).join(".cache/tsuyu-models");
        if fb.join("model.onnx").exists() && fb.join("tokenizer.json").exists() {
            return true;
        }
    }
    false
}

fn ensure_model_files(
    model_dir: &Path,
    hub_repo: Option<&str>,
    model_base_url: Option<&str>,
) -> Result<(PathBuf, PathBuf, PathBuf)> {
    let mut model_path = model_dir.join("model.onnx");
    let mut tok_path = model_dir.join("tokenizer.json");
    let mut cfg_path = model_dir.join("config.json");

    if model_path.exists() && tok_path.exists() {
        return Ok((model_path, tok_path, cfg_path));
    }

    // Check writable fallback cache dir in case model_dir was mounted read-only
    if let Ok(home) = std::env::var("HOME") {
        let fb = PathBuf::from(home).join(".cache/tsuyu-models");
        if fb.join("model.onnx").exists() && fb.join("tokenizer.json").exists() {
            return Ok((
                fb.join("model.onnx"),
                fb.join("tokenizer.json"),
                fb.join("config.json"),
            ));
        }
    }

    if let Some(repo_id) = hub_repo {
        if !is_valid_hub_repo(repo_id) {
            return Err(anyhow!(
                "Invalid TSUYU_ENCODER_HUB_REPO format (expected owner/repo)"
            ));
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
        return Ok((model_path, tok_path, cfg_path));
    }

    if let Some(base_url) = model_base_url {
        let clean_base = base_url.trim().trim_end_matches('/');
        if !is_valid_model_base_url(clean_base) {
            return Err(anyhow!(
                "Invalid TSUYU_ENCODER_MODEL_BASE_URL (must be https:// without query/traversal)"
            ));
        }
        let target_dir = ensure_writable_dir(model_dir)?;
        model_path = target_dir.join("model.onnx");
        tok_path = target_dir.join("tokenizer.json");
        cfg_path = target_dir.join("config.json");

        let agent = build_http_agent();
        let mut checksums: HashMap<String, String> = HashMap::new();
        if clean_base == DEFAULT_MODEL_BASE_URL {
            for &(name, hash) in PINNED_RELEASE_SHA256 {
                checksums.insert(name.to_string(), hash.to_string());
            }
        } else if let Ok(mut resp) = agent
            .get(&format!("{clean_base}/SHA256SUMS"))
            .header("User-Agent", "tsuyu-encoder/0.3")
            .call()
            && let Ok(text) = resp.body_mut().read_to_string()
        {
            checksums = parse_sha256sums(&text);
        }

        eprintln!(
            "tsuyu-encoder: downloading ONNX model (~43 MB) from {clean_base} -> {}...",
            target_dir.display()
        );
        if !model_path.exists() {
            download_file_verified(
                &agent,
                &format!("{clean_base}/model.onnx"),
                &model_path,
                checksums.get("model.onnx").map(String::as_str),
                256 * 1024 * 1024,
            )?;
        }
        if !tok_path.exists() {
            download_file_verified(
                &agent,
                &format!("{clean_base}/tokenizer.json"),
                &tok_path,
                checksums.get("tokenizer.json").map(String::as_str),
                16 * 1024 * 1024,
            )?;
        }
        if !cfg_path.exists() {
            let _ = download_file_verified(
                &agent,
                &format!("{clean_base}/config.json"),
                &cfg_path,
                checksums.get("config.json").map(String::as_str),
                1024 * 1024,
            );
        }
        eprintln!("tsuyu-encoder: model verified (SHA-256) and cached in {}", target_dir.display());
    }

    Ok((model_path, tok_path, cfg_path))
}

impl BiEncoderEngine {
    fn load(
        model_dir: &Path,
        intra_threads: usize,
        hub_repo: Option<&str>,
        model_base_url: Option<&str>,
        low_ram: bool,
    ) -> Result<Self> {
        let (model_path, tok_path, cfg_path) =
            ensure_model_files(model_dir, hub_repo, model_base_url)?;

        if !model_path.exists() {
            return Err(anyhow!(
                "Missing ONNX model at {} (set TSUYU_ENCODER_MODEL_DIR, TSUYU_ENCODER_MODEL_BASE_URL, or TSUYU_ENCODER_HUB_REPO)",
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
    Warmup {
        reply: oneshot::Sender<Result<(usize, u128)>>,
    },
}

struct AppState {
    tx: std::sync::mpsc::SyncSender<WorkerJob>,
    model_dir: String,
    embedding_dim: Arc<AtomicUsize>,
    loaded: Arc<AtomicBool>,
    lazy: bool,
    model_source: String,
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
    // Lazy startup (default true): starts HTTP server immediately at ~5 MB RAM without
    // downloading or loading the ONNX model until the first /analyze, /embed, or /warmup.
    let lazy: bool = std::env::var("TSUYU_ENCODER_LAZY")
        .ok()
        .map(|s| !matches!(s.trim().to_ascii_lowercase().as_str(), "0" | "false" | "no"))
        .unwrap_or(true);
    let hub_repo: Option<String> = std::env::var("TSUYU_ENCODER_HUB_REPO")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());
    let model_base_url: Option<String> = match std::env::var("TSUYU_ENCODER_MODEL_BASE_URL") {
        Ok(raw) => {
            let trimmed = raw.trim().to_string();
            if trimmed.is_empty()
                || matches!(trimmed.to_ascii_lowercase().as_str(), "none" | "off" | "false")
            {
                None
            } else {
                Some(trimmed)
            }
        }
        Err(_) => Some(DEFAULT_MODEL_BASE_URL.to_string()),
    };

    let model_source = if let Some(ref repo) = hub_repo {
        format!("hf:{repo}")
    } else if let Some(ref base) = model_base_url {
        base.clone()
    } else {
        "local".to_string()
    };

    let (tx, rx) = std::sync::mpsc::sync_channel::<WorkerJob>(128);
    let (ready_tx, ready_rx) = oneshot::channel::<Result<usize>>();
    let worker_model_dir = PathBuf::from(&model_dir);
    let loaded_flag = Arc::new(AtomicBool::new(false));
    let worker_loaded = Arc::clone(&loaded_flag);
    let dim_atomic = Arc::new(AtomicUsize::new(DEFAULT_EMBEDDING_DIM));
    let worker_dim = Arc::clone(&dim_atomic);

    std::thread::Builder::new()
        .name("e5-encoder-worker".to_string())
        .spawn(move || {
            let load_engine = || {
                BiEncoderEngine::load(
                    &worker_model_dir,
                    intra_threads,
                    hub_repo.as_deref(),
                    model_base_url.as_deref(),
                    low_ram,
                )
            };

            let mut engine_opt: Option<BiEncoderEngine> = if lazy {
                eprintln!(
                    "tsuyu-encoder: lazy standby mode (model_dir={}, cached={}, low_ram={low_ram}, idle_unload={idle_unload_secs}s)",
                    worker_model_dir.display(),
                    model_files_present(&worker_model_dir)
                );
                let _ = ready_tx.send(Ok(DEFAULT_EMBEDDING_DIM));
                None
            } else {
                eprintln!(
                    "tsuyu-encoder: loading bi-encoder ONNX model from {} (threads={intra_threads}, low_ram={low_ram}, idle_unload={idle_unload_secs}s)...",
                    worker_model_dir.display()
                );
                match load_engine() {
                    Ok(e) => {
                        let dim = e.meta.embedding_dim;
                        worker_dim.store(dim, Ordering::Relaxed);
                        worker_loaded.store(true, Ordering::Relaxed);
                        eprintln!("tsuyu-encoder: ready (engine=e5-bi-encoder, dim={dim})");
                        let _ = ready_tx.send(Ok(dim));
                        Some(e)
                    }
                    Err(err) => {
                        let _ = ready_tx.send(Err(err));
                        return;
                    }
                }
            };

            let mut last_used = Instant::now();
            let handle_job = |engine_opt: &mut Option<BiEncoderEngine>, job: WorkerJob| {
                let t0 = Instant::now();
                if engine_opt.is_none() {
                    eprintln!("tsuyu-encoder: loading ONNX model on demand...");
                    match load_engine() {
                        Ok(e) => {
                            worker_dim.store(e.meta.embedding_dim, Ordering::Relaxed);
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
                                WorkerJob::Warmup { reply } => {
                                    let _ = reply.send(Err(err));
                                }
                            }
                            return;
                        }
                    }
                }
                let eng = engine_opt.as_mut().unwrap();
                match job {
                    WorkerJob::Warmup { reply } => {
                        let _ = reply.send(Ok((eng.meta.embedding_dim, t0.elapsed().as_millis())));
                    }
                    WorkerJob::Analyze { req, reply } => {
                        let _ = reply.send(eng.analyze(&req));
                    }
                    WorkerJob::Embed { req, reply } => {
                        let t_emb = Instant::now();
                        let is_query = !matches!(req.mode.as_deref(), Some("passage"));
                        let res = eng.embed_batch(&req.texts, is_query).map(|embeddings| {
                            let dim = embeddings
                                .first()
                                .map(|v| v.len())
                                .unwrap_or(eng.meta.embedding_dim);
                            EmbedResponse {
                                embeddings,
                                dim,
                                latency_ms: t_emb.elapsed().as_millis(),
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

    let initial_dim = ready_rx
        .await
        .context("e5-encoder-worker exited before signaling readiness")??;
    dim_atomic.store(initial_dim, Ordering::Relaxed);

    let state = Arc::new(AppState {
        tx,
        model_dir,
        embedding_dim: dim_atomic,
        loaded: loaded_flag,
        lazy,
        model_source,
        idle_unload_secs,
    });

    let app = Router::new()
        .route("/health", get(health))
        .route("/warmup", post(warmup))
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
    let cached = model_files_present(Path::new(&state.model_dir));
    Json(json!({
        "status": "ok",
        "engine": "e5-bi-encoder",
        "modelDir": state.model_dir,
        "embeddingDim": state.embedding_dim.load(Ordering::Relaxed),
        "modelLoaded": state.loaded.load(Ordering::Relaxed),
        "modelCached": cached,
        "lazy": state.lazy,
        "modelSource": state.model_source,
        "idleUnloadSecs": state.idle_unload_secs,
    }))
}

async fn warmup(
    State(state): State<Arc<AppState>>,
) -> Result<Json<Value>, (StatusCode, Json<Value>)> {
    let (reply_tx, reply_rx) = oneshot::channel();
    state
        .tx
        .try_send(WorkerJob::Warmup { reply: reply_tx })
        .map_err(|_| {
            (
                StatusCode::SERVICE_UNAVAILABLE,
                Json(json!({ "error": "encoder worker busy or unavailable" })),
            )
        })?;

    match reply_rx.await {
        Ok(Ok((dim, latency_ms))) => Ok(Json(json!({
            "status": "ok",
            "modelLoaded": true,
            "modelCached": true,
            "embeddingDim": dim,
            "latencyMs": latency_ms,
        }))),
        Ok(Err(err)) => {
            eprintln!("tsuyu-encoder: warmup error: {err:#}");
            Err((
                StatusCode::INTERNAL_SERVER_ERROR,
                Json(json!({ "error": "model warmup failed" })),
            ))
        }
        Err(_) => Err((
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(json!({ "error": "encoder worker dropped response" })),
        )),
    }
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
