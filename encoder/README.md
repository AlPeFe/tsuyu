# tsuyu-encoder (Rust + ONNX Bi-Encoder)

Microservicio nativo en **Rust** (`ort` + `tokenizers`) sin Python, sin GPU y sin Ollama para:
- **Clasificación zero-shot en colecciones** (`POST /analyze`) en ~19 ms en CPU (Intel N100).
- **Búsqueda semántica híbrida** (`POST /embed`) en ~6 ms para español, inglés, chino y japonés.
- **Arranque perezoso (`TSUYU_ENCODER_LAZY=true`)**: arranca en ~6 MB de RAM sin descargar ni cargar nada hasta que el usuario lo activa en el asistente inicial o en **Configuración** (o llega la primera petición `/warmup`, `/analyze` o `/embed`).

## Modelo por defecto (`tsuyu-e5-small-es-en-zh-ja-int8` · 43,1 MB INT8)

1. **Descarga automática desde GitHub Releases (por defecto):**  
   Si `/models/e5-small` está vacío, descarga `model.onnx`, `tokenizer.json` y `config.json` desde `TSUYU_ENCODER_MODEL_BASE_URL` (por defecto `https://github.com/AlPeFe/tsuyu/releases/download/model-e5-small-v1`) verificando los hashes **SHA-256** fijados antes de cargar el modelo.
2. **Hugging Face (mirror oficial):**  
   Publicado en [`polaper/tsuyu-e5-small-es-en-zh-ja-int8`](https://huggingface.co/polaper/tsuyu-e5-small-es-en-zh-ja-int8). Define `TSUYU_ENCODER_HUB_REPO=polaper/tsuyu-e5-small-es-en-zh-ja-int8` para descargar desde Hugging Face Hub en lugar de GitHub Releases.
3. **Generación local (~15 s en CPU):**
   ```bash
   uv run --python 3.12 --extra-index-url https://download.pytorch.org/whl/cpu \
     --with torch --with transformers --with sentencepiece --with wordfreq \
     --with onnx --with onnxruntime --with numpy \
     scripts/optimize-e5-small-4lang.py --out ./models/e5-small
   ```

## Activación con Docker Compose

Ya viene incluido por defecto en `docker-compose.yml`:

```bash
docker compose up -d --build
```

Actívalo o desactívalo en cualquier momento desde el **asistente de primer arranque** o en **Configuración → Clasificación y búsqueda semántica (CPU)**.

## Endpoints

- `GET /health` → estado del motor (`e5-bi-encoder`), `embeddingDim`, `modelLoaded`, `modelCached`, `lazy`, `modelSource` e `idleUnloadSecs`.
- `POST /warmup` → descarga (si falta) y carga la sesión ONNX bajo demanda.
- `POST /analyze` → recibe `{ text, collections, existingTags?, maxTags?, includeEmbedding? }` y devuelve `{ collectionId, collectionScore, contentKind, tags, embedding, latencyMs, engine }`.
- `POST /embed` → recibe `{ texts, mode?: "query" | "passage" }` y devuelve `{ embeddings, dim, latencyMs, engine }`.
