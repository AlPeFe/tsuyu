use std::collections::{HashMap, HashSet};

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

pub const DEFAULT_EMBEDDING_DIM: usize = 384;
pub const DEFAULT_MODEL_BASE_URL: &str =
    "https://github.com/AlPeFe/tsuyu/releases/download/model-e5-small-v1";

/// Pinned SHA-256 checksums for the official `model-e5-small-v1` GitHub Release assets.
pub const PINNED_RELEASE_SHA256: &[(&str, &str)] = &[
    (
        "model.onnx",
        "22f9cac4f83d2b34e5e07b0bb71b7309fea7c9b5a9c23f962a7fa4731ec665bd",
    ),
    (
        "tokenizer.json",
        "6ffc5b6e8d4d7a41763bf7551ba09daa5bd3577774311ef844d34a86d50f6f05",
    ),
    (
        "config.json",
        "1b273b50e9a9f7db36e748ef704187fdd129a179783156b3b0e84d648cf523a3",
    ),
];

pub fn is_valid_hub_repo(repo: &str) -> bool {
    let mut parts = repo.split('/');
    let Some(owner) = parts.next() else {
        return false;
    };
    let Some(name) = parts.next() else {
        return false;
    };
    if parts.next().is_some()
        || owner.is_empty()
        || name.is_empty()
        || owner == "."
        || owner == ".."
        || name == "."
        || name == ".."
    {
        return false;
    }
    let valid_part = |s: &str| {
        s.len() <= 96
            && s.bytes()
                .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.'))
    };
    valid_part(owner) && valid_part(name)
}

pub fn is_valid_model_base_url(url: &str) -> bool {
    let u = url.trim().trim_end_matches('/');
    if u.len() > 512 || !u.starts_with("https://") {
        return false;
    }
    if u.chars()
        .any(|c| c.is_whitespace() || c.is_control() || matches!(c, '?' | '#' | '@' | '\\'))
    {
        return false;
    }
    let rest = &u["https://".len()..];
    let host = rest.split('/').next().unwrap_or("");
    if host.is_empty()
        || !host.contains('.')
        || host.starts_with('.')
        || host.ends_with('.')
        || !host
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b':'))
    {
        return false;
    }
    !rest.split('/').any(|seg| seg == "..")
}

pub fn parse_sha256sums(content: &str) -> HashMap<String, String> {
    let mut map = HashMap::new();
    for line in content.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with('#') {
            continue;
        }
        let mut parts = trimmed.split_whitespace();
        let Some(hash) = parts.next() else {
            continue;
        };
        let Some(raw_name) = parts.next() else {
            continue;
        };
        if hash.len() != 64 || !hash.bytes().all(|b| b.is_ascii_hexdigit()) {
            continue;
        }
        let clean_name = raw_name.trim_start_matches('*');
        if let Some(base) = clean_name.rsplit('/').next()
            && !base.is_empty()
        {
            map.insert(base.to_string(), hash.to_ascii_lowercase());
        }
    }
    map
}

pub const CONTENT_KIND_PROTOTYPES: &[(&str, &str)] = &[
    ("receta", "Receta de cocina, ingredientes, platos, comida casera, cocinar, recipe, cooking, ingredients, 料理, レシピ, 食谱"),
    ("tutorial", "Tutorial paso a paso, guía práctica, curso, cómo hacer, how-to guide, step-by-step documentation, チュートリアル, 教程"),
    ("herramienta", "Herramienta de software, app, librería, CLI, repositorio GitHub, framework, SDK, developer tool, ツール, 工具"),
    ("lugar", "Lugar para visitar, restaurante, cafetería, hotel, ciudad, mapa, viaje, turismo, restaurant, travel destination, 旅行, 観光, 地点"),
    ("articulo", "Artículo largo, ensayo, blog, newsletter, historia, ciencia, opinión, research essay, article, 記事, 文章"),
    ("video", "Vídeo, canal de YouTube, TikTok, reel, charla, conferencia, clip, video watch, 動画, 视频"),
    ("compra", "Producto para comprar, oferta, precio, tienda online, gadget, review de compra, shopping deal, product price, 買い物, 购物"),
    ("nota", "Nota personal rápida, recordatorio, lista de tareas, apunte suelto, personal reminder, quick note, メモ, 笔记"),
    ("referencia", "Documentación técnica, manual de referencia, especificación, cheatsheet, wiki, technical reference, ドキュメント, 参考文档"),
];

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CollectionSpec {
    pub id: String,
    pub title: String,
    #[serde(default)]
    pub description: String,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AnalyzeRequest {
    pub text: String,
    #[serde(default)]
    pub collections: Vec<CollectionSpec>,
    #[serde(default)]
    pub existing_tags: Vec<String>,
    #[serde(default)]
    pub max_tags: Option<usize>,
    #[serde(default)]
    pub collection_threshold: Option<f32>,
    #[serde(default)]
    pub include_embedding: Option<bool>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AnalyzeResponse {
    pub collection_id: String,
    pub collection_score: f32,
    pub content_kind: Option<String>,
    pub tags: Vec<String>,
    pub extracted: Map<String, Value>,
    pub entities: Vec<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub embedding: Option<Vec<f32>>,
    pub latency_ms: u128,
    pub engine: String,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct EmbedRequest {
    pub texts: Vec<String>,
    /// "query" (default for search queries) or "passage" (for stored documents/collections)
    #[serde(default)]
    pub mode: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EmbedResponse {
    pub embeddings: Vec<Vec<f32>>,
    pub dim: usize,
    pub latency_ms: u128,
    pub engine: String,
}

pub fn dot_product(a: &[f32], b: &[f32]) -> f32 {
    a.iter().zip(b.iter()).map(|(x, y)| x * y).sum()
}

pub fn format_collection_passage(col: &CollectionSpec) -> String {
    let title = col.title.trim();
    let desc = col.description.trim();
    if desc.is_empty() {
        title.to_string()
    } else {
        format!("{title}: {desc}")
    }
}

#[derive(Debug, Clone, Copy)]
pub struct ScoringThresholds {
    pub min_collection_sim: f32,
    pub min_collection_margin: f32,
    pub min_collection_median_lift: f32,
    pub min_kind_sim: f32,
    pub min_tag_sim: f32,
}

impl Default for ScoringThresholds {
    fn default() -> Self {
        Self {
            min_collection_sim: 0.785,
            min_collection_margin: 0.018,
            min_collection_median_lift: 0.025,
            min_kind_sim: 0.77,
            min_tag_sim: 0.825,
        }
    }
}

/// Selects the best collection using calibrated cosine similarity + relative separation
/// against the rest of the collections so random/unrelated notes stay in `"unsorted"`.
pub fn pick_collection(
    scored: &[(String, f32)],
    min_sim_override: Option<f32>,
) -> (String, f32) {
    pick_collection_with_thresholds(scored, ScoringThresholds::default(), min_sim_override)
}

pub fn pick_collection_with_thresholds(
    scored: &[(String, f32)],
    th: ScoringThresholds,
    min_sim_override: Option<f32>,
) -> (String, f32) {
    if scored.is_empty() {
        return ("unsorted".to_string(), 0.0);
    }

    let mut sorted: Vec<(&str, f32)> = scored.iter().map(|(id, s)| (id.as_str(), *s)).collect();
    sorted.sort_by(|a, b| b.1.total_cmp(&a.1));

    let (top_id, top_sim) = sorted[0];
    let second_sim = sorted.get(1).map(|x| x.1).unwrap_or(0.0);
    let margin = top_sim - second_sim;

    // Median score across all candidate collections measures background similarity floor
    let median_sim = if sorted.len() >= 3 {
        sorted[sorted.len() / 2].1
    } else {
        second_sim
    };
    let lift_over_median = top_sim - median_sim;

    let min_sim = min_sim_override.unwrap_or(th.min_collection_sim);
    let confident = if sorted.len() == 1 {
        top_sim >= (min_sim + 0.025)
    } else {
        top_sim >= min_sim
            && (margin >= th.min_collection_margin
                || (lift_over_median >= th.min_collection_median_lift && top_sim >= min_sim))
    };

    if confident {
        (top_id.to_string(), top_sim)
    } else {
        ("unsorted".to_string(), top_sim)
    }
}

pub fn pick_content_kind(scored: &[(&str, f32)], min_sim: f32) -> Option<String> {
    let mut best: Option<(&str, f32)> = None;
    for &(kind, sim) in scored {
        if best.is_none_or(|(_, b)| sim > b) {
            best = Some((kind, sim));
        }
    }
    best.and_then(|(k, s)| if s >= min_sim { Some(k.to_string()) } else { None })
}

pub fn pick_existing_tags(
    scored: &[(String, f32)],
    max_tags: usize,
    min_sim: f32,
) -> Vec<String> {
    if scored.is_empty() || max_tags == 0 {
        return Vec::new();
    }
    let mut sorted: Vec<(&str, f32)> = scored.iter().map(|(t, s)| (t.as_str(), *s)).collect();
    sorted.sort_by(|a, b| b.1.total_cmp(&a.1));

    let mut out = Vec::new();
    let mut seen = HashSet::new();
    for (tag, sim) in sorted {
        if sim < min_sim {
            break;
        }
        if let Some(norm) = normalize_tag(tag)
            && seen.insert(norm.clone())
        {
            out.push(norm);
            if out.len() >= max_tags {
                break;
            }
        }
    }
    out
}

pub fn normalize_tag(raw: &str) -> Option<String> {
    let trimmed = raw.trim().trim_start_matches('#').trim();
    if trimmed.len() < 2 {
        return None;
    }
    let mut out = String::with_capacity(trimmed.len());
    let mut prev_dash = false;
    for ch in trimmed.chars() {
        for lc in ch.to_lowercase() {
            if lc.is_alphanumeric() {
                out.push(lc);
                prev_dash = false;
            } else if (lc == ' ' || lc == '-' || lc == '_' || lc == '/') && !prev_dash && !out.is_empty() {
                out.push('-');
                prev_dash = true;
            }
        }
    }
    let out = out.trim_matches('-').to_string();
    if out.len() < 2 || out.len() > 32 || out.chars().all(|c| c.is_ascii_digit()) {
        None
    } else {
        Some(out)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pick_collection_routes_clear_winner_and_rejects_flat_noise() {
        // Real e5-small similarities for "ES Receta pasta"
        let recipe = vec![
            ("recetas".to_string(), 0.823),
            ("viajes".to_string(), 0.798),
            ("compras".to_string(), 0.780),
            ("diseno".to_string(), 0.765),
            ("lectura".to_string(), 0.760),
            ("desarrollo".to_string(), 0.745),
        ];
        let (col, sc) = pick_collection(&recipe, None);
        assert_eq!(col, "recetas");
        assert!((sc - 0.823).abs() < 1e-5);

        // Random note with tight flat scores across unrelated folders -> unsorted
        let noise = vec![
            ("compras".to_string(), 0.800),
            ("viajes".to_string(), 0.792),
            ("recetas".to_string(), 0.788),
            ("lectura".to_string(), 0.785),
            ("diseno".to_string(), 0.782),
        ];
        let (col2, _) = pick_collection(&noise, None);
        assert_eq!(col2, "unsorted");
    }

    #[test]
    fn pick_collection_handles_tied_relevant_folders_via_median_lift() {
        // "Restaurante El Celler de Can Roca en Girona para viaje de fin de semana":
        // recetas & viajes both way above the median (0.750)
        let tied = vec![
            ("recetas".to_string(), 0.802),
            ("viajes".to_string(), 0.801),
            ("lectura".to_string(), 0.755),
            ("compras".to_string(), 0.750),
            ("diseno".to_string(), 0.742),
            ("desarrollo".to_string(), 0.730),
        ];
        let (col, _) = pick_collection(&tied, None);
        assert_eq!(col, "recetas");
    }

    #[test]
    fn normalize_tag_supports_unicode_es_zh_ja() {
        assert_eq!(normalize_tag("#Recetas Rápidas!"), Some("recetas-rápidas".to_string()));
        assert_eq!(normalize_tag("日本料理"), Some("日本料理".to_string()));
        assert_eq!(normalize_tag("1234"), None);
    }

    #[test]
    fn dot_product_computes_unit_cosine() {
        assert!((dot_product(&[0.6, 0.8], &[0.6, 0.8]) - 1.0).abs() < 1e-6);
    }

    #[test]
    fn validates_model_base_urls_and_hub_repos() {
        assert!(is_valid_model_base_url(DEFAULT_MODEL_BASE_URL));
        assert!(is_valid_model_base_url("https://example.com/models/v1/"));
        assert!(!is_valid_model_base_url("http://example.com/models/v1"));
        assert!(!is_valid_model_base_url("file:///etc/passwd"));
        assert!(!is_valid_model_base_url("https://example.com/a/../b"));
        assert!(!is_valid_model_base_url("https://user@example.com/a"));
        assert!(!is_valid_model_base_url("https://localhost/models"));

        assert!(is_valid_hub_repo("AlPeFe/tsuyu-e5-small-es-en-zh-ja-int8"));
        assert!(!is_valid_hub_repo("../etc"));
        assert!(!is_valid_hub_repo("a/b/c"));
    }

    #[test]
    fn parses_sha256sums_manifest() {
        let manifest = "\
22f9cac4f83d2b34e5e07b0bb71b7309fea7c9b5a9c23f962a7fa4731ec665bd  model.onnx
6ffc5b6e8d4d7a41763bf7551ba09daa5bd3577774311ef844d34a86d50f6f05 *./tokenizer.json
# comment
short  ignored.bin
";
        let parsed = parse_sha256sums(manifest);
        assert_eq!(parsed.len(), 2);
        assert_eq!(
            parsed.get("model.onnx").map(String::as_str),
            Some("22f9cac4f83d2b34e5e07b0bb71b7309fea7c9b5a9c23f962a7fa4731ec665bd")
        );
        assert_eq!(
            parsed.get("tokenizer.json").map(String::as_str),
            Some("6ffc5b6e8d4d7a41763bf7551ba09daa5bd3577774311ef844d34a86d50f6f05")
        );
    }
}
