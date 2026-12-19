use std::collections::{BTreeMap, HashMap, HashSet};

use gliner2_rs::{SchemaTask, SpanOutput};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

pub const DEFAULT_CONTENT_KINDS: &[&str] = &[
    "receta",
    "tutorial",
    "herramienta",
    "lugar",
    "articulo",
    "video",
    "referencia",
    "nota",
    "compra",
];

pub const DEFAULT_ENTITY_LABELS: &[&str] = &[
    "plato",
    "ingrediente",
    "tiempo",
    "lugar",
    "ciudad",
    "precio",
    "herramienta",
    "tecnologia",
    "marca",
    "autor",
    "persona",
    "libro",
    "fecha",
];

pub const TASK_COLLECTION: &str = "collection";
pub const TASK_CONTENT_KIND: &str = "content_kind";
pub const TASK_TAGS: &str = "tags";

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
    pub entity_labels: Option<Vec<String>>,
    #[serde(default)]
    pub content_kinds: Option<Vec<String>>,
    #[serde(default)]
    pub max_tags: Option<usize>,
    #[serde(default)]
    pub collection_threshold: Option<f32>,
    #[serde(default)]
    pub tag_threshold: Option<f32>,
    #[serde(default)]
    pub entity_threshold: Option<f32>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExtractedEntityDto {
    pub text: String,
    pub label: String,
    pub score: f32,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AnalyzeResponse {
    pub collection_id: String,
    pub collection_score: f32,
    pub content_kind: Option<String>,
    pub tags: Vec<String>,
    pub extracted: Map<String, Value>,
    pub entities: Vec<ExtractedEntityDto>,
    pub latency_ms: u128,
    pub engine: String,
}

/// Maps human-readable collection prompt labels back to Tsuyu collection IDs.
pub struct BuiltSchema {
    pub tasks: Vec<SchemaTask>,
    pub collection_label_to_id: HashMap<String, String>,
}

pub fn build_collection_label(col: &CollectionSpec) -> String {
    let title = col.title.trim();
    let desc = col.description.trim();
    if title.is_empty() {
        return col.id.trim().to_string();
    }
    if desc.is_empty() {
        return title.to_string();
    }
    let short_desc: String = desc.chars().take(72).collect();
    format!("{title}: {short_desc}")
}

pub fn normalize_tag(raw: &str) -> String {
    let trimmed = raw.trim().trim_start_matches('#').to_lowercase();
    let mut out = String::with_capacity(trimmed.len());
    let mut prev_dash = false;
    for ch in trimmed.chars() {
        if ch.is_alphanumeric() {
            out.push(ch);
            prev_dash = false;
        } else if (ch.is_whitespace() || ch == '-' || ch == '_' || ch == '/') && !prev_dash && !out.is_empty() {
            out.push('-');
            prev_dash = true;
        }
    }
    while out.ends_with('-') {
        out.pop();
    }
    out
}

pub fn build_schema_tasks(req: &AnalyzeRequest) -> BuiltSchema {
    let mut tasks = Vec::new();
    let mut collection_label_to_id = HashMap::new();

    if !req.collections.is_empty() {
        let mut labels = Vec::with_capacity(req.collections.len());
        for col in &req.collections {
            if col.id.eq_ignore_ascii_case("unsorted") {
                continue;
            }
            let label = build_collection_label(col);
            if !label.is_empty() && !collection_label_to_id.contains_key(&label) {
                collection_label_to_id.insert(label.clone(), col.id.clone());
                labels.push(label);
            }
        }
        if !labels.is_empty() {
            // Independent sigmoids per collection so unrelated content stays in `unsorted`
            // instead of softmax forcing a false winner among existing collections.
            tasks.push(SchemaTask::multi_label_classification(TASK_COLLECTION, labels));
        }
    }

    let content_kinds: Vec<String> = req
        .content_kinds
        .as_ref()
        .filter(|v| !v.is_empty())
        .cloned()
        .unwrap_or_else(|| DEFAULT_CONTENT_KINDS.iter().map(|s| (*s).to_string()).collect());
    if !content_kinds.is_empty() {
        tasks.push(SchemaTask::classification(TASK_CONTENT_KIND, content_kinds));
    }

    let candidate_tags: Vec<String> = req
        .existing_tags
        .iter()
        .map(|t| normalize_tag(t))
        .filter(|t| t.len() >= 2)
        .collect::<HashSet<_>>()
        .into_iter()
        .take(40)
        .collect();
    if !candidate_tags.is_empty() {
        tasks.push(SchemaTask::multi_label_classification(TASK_TAGS, candidate_tags));
    }

    let entity_labels: Vec<String> = req
        .entity_labels
        .as_ref()
        .filter(|v| !v.is_empty())
        .cloned()
        .unwrap_or_else(|| DEFAULT_ENTITY_LABELS.iter().map(|s| (*s).to_string()).collect());
    if !entity_labels.is_empty() {
        // Split entity families into two groups so unrelated labels don't compete for spans.
        if entity_labels.len() > 8 {
            let mid = entity_labels.len() / 2;
            tasks.push(SchemaTask::Entities(entity_labels[..mid].to_vec()));
            tasks.push(SchemaTask::Entities(entity_labels[mid..].to_vec()));
        } else {
            tasks.push(SchemaTask::Entities(entity_labels));
        }
    }

    BuiltSchema {
        tasks,
        collection_label_to_id,
    }
}

pub fn map_span_output(
    out: &SpanOutput,
    built: &BuiltSchema,
    req: &AnalyzeRequest,
    latency_ms: u128,
) -> AnalyzeResponse {
    let col_threshold = req.collection_threshold.unwrap_or(0.50);
    let tag_threshold = req.tag_threshold.unwrap_or(0.35);
    let entity_threshold = req.entity_threshold.unwrap_or(0.45);
    let max_tags = req.max_tags.unwrap_or(5).clamp(1, 20);

    // 1. Best collection above threshold (else "unsorted")
    let best_col = out
        .classifications
        .iter()
        .filter(|c| c.task == TASK_COLLECTION)
        .max_by(|a, b| a.score.total_cmp(&b.score));

    let (collection_id, collection_score) = match best_col {
        Some(c) if c.score >= col_threshold => {
            let mapped = built
                .collection_label_to_id
                .get(&c.label)
                .cloned()
                .unwrap_or_else(|| "unsorted".to_string());
            (mapped, c.score)
        }
        Some(c) => ("unsorted".to_string(), c.score),
        None => ("unsorted".to_string(), 0.0),
    };

    // 2. Best content_kind
    let content_kind = out
        .classifications
        .iter()
        .filter(|c| c.task == TASK_CONTENT_KIND && c.score >= 0.30)
        .max_by(|a, b| a.score.total_cmp(&b.score))
        .map(|c| c.label.to_lowercase());

    // 3. Multi-label tags sorted by confidence
    let mut ranked_tags: Vec<(String, f32)> = out
        .classifications
        .iter()
        .filter(|c| c.task == TASK_TAGS && c.score >= tag_threshold)
        .map(|c| (normalize_tag(&c.label), c.score))
        .filter(|(t, _)| !t.is_empty())
        .collect();
    ranked_tags.sort_by(|a, b| b.1.total_cmp(&a.1));

    // 4. Extracted entities grouped cleanly into structured JSON
    let mut entity_dtos = Vec::new();
    let mut grouped: BTreeMap<String, Vec<String>> = BTreeMap::new();
    let mut sorted_entities = out.entities.clone();
    sorted_entities.sort_by(|a, b| b.score.total_cmp(&a.score));

    for ent in sorted_entities {
        if ent.score < entity_threshold {
            continue;
        }
        let clean_text = ent.text.trim();
        let clean_label = ent.label.trim().to_lowercase();
        if clean_text.is_empty() || clean_label.is_empty() {
            continue;
        }
        entity_dtos.push(ExtractedEntityDto {
            text: clean_text.to_string(),
            label: clean_label.clone(),
            score: ent.score,
        });

        let bucket = grouped.entry(clean_label.clone()).or_default();
        if !bucket.iter().any(|v| v.eq_ignore_ascii_case(clean_text)) {
            bucket.push(clean_text.to_string());
        }

        // Promote concise, high-confidence entity values into candidate tags for searchability
        if ent.score >= 0.55 && clean_text.len() <= 24 && !matches!(clean_label.as_str(), "precio" | "fecha" | "tiempo") {
            let slug = normalize_tag(clean_text);
            if slug.len() >= 2 && slug.len() <= 24 {
                ranked_tags.push((slug, ent.score * 0.9));
            }
        }
    }

    if let Some(ref ck) = content_kind {
        let slug = normalize_tag(ck);
        if !slug.is_empty() {
            ranked_tags.push((slug, 0.50));
        }
    }

    ranked_tags.sort_by(|a, b| b.1.total_cmp(&a.1));
    let mut tags = Vec::new();
    let mut seen_tags = HashSet::new();
    for (tag, _) in ranked_tags {
        if seen_tags.insert(tag.clone()) {
            tags.push(tag);
            if tags.len() >= max_tags {
                break;
            }
        }
    }

    let mut extracted = Map::new();
    for (k, vals) in grouped {
        if vals.len() == 1 {
            extracted.insert(k, Value::String(vals.into_iter().next().unwrap()));
        } else if vals.len() > 1 {
            extracted.insert(k, Value::Array(vals.into_iter().map(Value::String).collect()));
        }
    }

    AnalyzeResponse {
        collection_id,
        collection_score,
        content_kind,
        tags,
        extracted,
        entities: entity_dtos,
        latency_ms,
        engine: "gliner2-rs".to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use gliner2_rs::{Classification, Entity};

    fn sample_collections() -> Vec<CollectionSpec> {
        vec![
            CollectionSpec {
                id: "recetas".into(),
                title: "Recetas".into(),
                description: "Cocina, platos, ingredientes y cenas".into(),
            },
            CollectionSpec {
                id: "dev".into(),
                title: "Desarrollo".into(),
                description: "Código, Rust, .NET, Docker".into(),
            },
            CollectionSpec {
                id: "unsorted".into(),
                title: "Sin ordenar".into(),
                description: "".into(),
            },
        ]
    }

    #[test]
    fn build_schema_skips_unsorted_and_builds_tasks() {
        let req = AnalyzeRequest {
            text: "Pasta cremosa de champiñones en 15 minutos".into(),
            collections: sample_collections(),
            existing_tags: vec!["#Cocina".into(), "rust".into(), "pasta".into()],
            entity_labels: None,
            content_kinds: None,
            max_tags: Some(5),
            collection_threshold: None,
            tag_threshold: None,
            entity_threshold: None,
        };
        let built = build_schema_tasks(&req);
        assert_eq!(built.collection_label_to_id.len(), 2);
        assert!(built.collection_label_to_id.values().any(|v| v == "recetas"));
        assert!(built.collection_label_to_id.values().any(|v| v == "dev"));
        // collection + content_kind + tags + 2 split entity groups = 5 tasks
        assert_eq!(built.tasks.len(), 5);
    }

    #[test]
    fn map_span_output_classifies_recipe_and_groups_entities() {
        let req = AnalyzeRequest {
            text: "Pasta cremosa de champiñones en 15 minutos con parmesano".into(),
            collections: sample_collections(),
            existing_tags: vec!["cocina".into(), "cena".into(), "docker".into()],
            entity_labels: None,
            content_kinds: None,
            max_tags: Some(5),
            collection_threshold: Some(0.35),
            tag_threshold: Some(0.35),
            entity_threshold: Some(0.45),
        };
        let built = build_schema_tasks(&req);
        let recetas_label = build_collection_label(&req.collections[0]);
        let dev_label = build_collection_label(&req.collections[1]);

        let output = SpanOutput {
            classifications: vec![
                Classification {
                    task: TASK_COLLECTION.into(),
                    label: recetas_label,
                    score: 0.94,
                },
                Classification {
                    task: TASK_COLLECTION.into(),
                    label: dev_label,
                    score: 0.03,
                },
                Classification {
                    task: TASK_CONTENT_KIND.into(),
                    label: "receta".into(),
                    score: 0.91,
                },
                Classification {
                    task: TASK_TAGS.into(),
                    label: "cocina".into(),
                    score: 0.88,
                },
                Classification {
                    task: TASK_TAGS.into(),
                    label: "cena".into(),
                    score: 0.62,
                },
                Classification {
                    task: TASK_TAGS.into(),
                    label: "docker".into(),
                    score: 0.05,
                },
            ],
            entities: vec![
                Entity {
                    text: "Pasta cremosa".into(),
                    label: "plato".into(),
                    score: 0.85,
                    char_start: 0,
                    char_end: 13,
                    word_start: 0,
                    word_end: 1,
                    slot: 0,
                    task: "entities".into(),
                },
                Entity {
                    text: "champiñones".into(),
                    label: "ingrediente".into(),
                    score: 0.82,
                    char_start: 17,
                    char_end: 29,
                    word_start: 3,
                    word_end: 3,
                    slot: 0,
                    task: "entities".into(),
                },
                Entity {
                    text: "parmesano".into(),
                    label: "ingrediente".into(),
                    score: 0.79,
                    char_start: 48,
                    char_end: 57,
                    word_start: 8,
                    word_end: 8,
                    slot: 1,
                    task: "entities".into(),
                },
                Entity {
                    text: "15 minutos".into(),
                    label: "tiempo".into(),
                    score: 0.90,
                    char_start: 33,
                    char_end: 43,
                    word_start: 5,
                    word_end: 6,
                    slot: 0,
                    task: "entities".into(),
                },
            ],
        };

        let resp = map_span_output(&output, &built, &req, 28);
        assert_eq!(resp.collection_id, "recetas");
        assert!((resp.collection_score - 0.94).abs() < 1e-4);
        assert_eq!(resp.content_kind.as_deref(), Some("receta"));
        assert!(resp.tags.contains(&"cocina".to_string()));
        assert!(resp.tags.contains(&"cena".to_string()));
        assert!(!resp.tags.contains(&"docker".to_string()));
        assert!(!resp.tags.contains(&"15-minutos".to_string()));
        assert_eq!(resp.extracted.get("plato").and_then(|v| v.as_str()), Some("Pasta cremosa"));
        assert_eq!(resp.extracted.get("tiempo").and_then(|v| v.as_str()), Some("15 minutos"));
        let ingredients = resp.extracted.get("ingrediente").and_then(|v| v.as_array()).unwrap();
        assert_eq!(ingredients.len(), 2);
    }

    #[test]
    fn low_confidence_collection_falls_back_to_unsorted() {
        let req = AnalyzeRequest {
            text: "Hola que tal".into(),
            collections: sample_collections(),
            existing_tags: vec![],
            entity_labels: None,
            content_kinds: None,
            max_tags: Some(5),
            collection_threshold: Some(0.50),
            tag_threshold: None,
            entity_threshold: None,
        };
        let built = build_schema_tasks(&req);
        let recetas_label = build_collection_label(&req.collections[0]);

        let output = SpanOutput {
            classifications: vec![Classification {
                task: TASK_COLLECTION.into(),
                label: recetas_label,
                score: 0.22,
            }],
            entities: vec![],
        };

        let resp = map_span_output(&output, &built, &req, 12);
        assert_eq!(resp.collection_id, "unsorted");
    }

    #[test]
    fn normalize_tag_handles_accents_spaces_and_hashes() {
        assert_eq!(normalize_tag(" #Pasta Cremosa! "), "pasta-cremosa");
        assert_eq!(normalize_tag("C++/Rust"), "c-rust");
        assert_eq!(normalize_tag("champiñones"), "champiñones");
    }
}
