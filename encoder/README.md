# tsuyu-encoder (Rust + ONNX Bi-Encoder)

Microservicio nativo en **Rust** (`ort` + `tokenizers`) sin Python, sin GPU y sin Ollama para:
- **Clasificación zero-shot en colecciones** (`POST /analyze`) en ~20–50 ms en CPU.
- **Búsqueda semántica híbrida** (`POST /embed`) en español, inglés, chino y japonés.

## Modelo por defecto (`multilingual-e5-small` ES+EN+ZH+JA · ~43 MB INT8)

Genera el modelo compacto localmente (~15 s en CPU) con vocabulario podado (`250k → 52,6k`: top 32k EN+ES por frecuencia real + 100% chino CJK + 100% japonés Hiragana/Katakana) y cuantización INT8:

```bash
uv run --python 3.12 --extra-index-url https://download.pytorch.org/whl/cpu \
  --with torch --with transformers --with sentencepiece --with wordfreq \
  --with onnx --with onnxruntime --with numpy \
  scripts/optimize-e5-small-4lang.py --out ./models/e5-small
```

También puedes apuntar `TSUYU_ENCODER_HUB_REPO` a un repositorio Hugging Face que publique `model.onnx` + `tokenizer.json` + `config.json`.

## Activación con Docker Compose

1. En `.env` añade:
   ```env
   TSUYU_ENCODER_URL=http://tsuyu-encoder:8081
   ```
2. Arranca **tsuyu** junto con el perfil `encoder`:
   ```bash
   docker compose --profile encoder up -d --build
   ```

## Endpoints

- `GET /health` → estado del motor (`e5-bi-encoder`), `embeddingDim`, `modelLoaded` e `idleUnloadSecs`.
- `POST /analyze` → recibe `{ text, collections, existingTags?, maxTags?, includeEmbedding? }` y devuelve `{ collectionId, collectionScore, contentKind, tags, embedding, latencyMs, engine }`.
- `POST /embed` → recibe `{ texts, mode?: "query" | "passage" }` y devuelve `{ embeddings, dim, latencyMs, engine }`.
