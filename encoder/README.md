# tsuyu-encoder (Rust + GLiNER2 ONNX)

Microservicio nativo en **Rust** (`gliner2-rs` + ONNX Runtime) para clasificar marcadores/notas en las colecciones de **tsuyu**, sugerir etiquetas multi-etiqueta y extraer entidades estructuradas (`agent.extracted`) en una sola pasada en CPU sin Python ni LLMs.

## Activación con Docker Compose

1. En `.env` añade:
   ```env
   TSUYU_ENCODER_URL=http://tsuyu-encoder:8081
   ```
2. Arranca **tsuyu** junto con el perfil `encoder`:
   ```bash
   docker compose --profile encoder up -d --build
   ```

En el primer arranque, si `./models/gliner2-multi-v1` está vacío, descarga automáticamente el export ONNX multilingüe (`jugaadsrl/gliner2-multi-v1-onnx`) y lo mantiene en caché local.

## Optimización EN+ES (~230 MB) e idle auto-unload

- **Auto-unload en reposo**: `TSUYU_ENCODER_IDLE_SECS` (por defecto `300`, 5 min) descarga las sesiones ONNX tras inactividad y libera memoria al sistema (`malloc_trim`), recargando bajo demanda en ~0,3 s. Pon `0` para mantener el modelo siempre residente.
- **Modelo compacto EN+ES (`~230 MB` en disco, `~370–500 MiB` RAM activa)**: puedes generar localmente un derivado ligero (poda de vocabulario `250k → 48k` EN+ES + embeddings `INT8` + pesos `MatMulNBits` de 8 bits con `cosine > 0.9998` respecto a FP32) con:
  ```bash
  uv run --python 3.12 --with huggingface_hub --with onnx --with onnxruntime --with onnx_ir --with numpy \
    scripts/optimize-gliner2-enes.py --out ./models/gliner2-multi-v1
  ```
  También puedes apuntar `TSUYU_ENCODER_HUB_REPO` a un repositorio Hugging Face propio que publique esa carpeta (formato `Layout::Flat`, compatible directo con `gliner2-rs`).

## Endpoints

- `GET /health` → estado del motor, modo de ejecución ONNX, `modelLoaded` e `idleUnloadSecs`.
- `POST /analyze` → recibe `{ text, collections, existingTags, maxTags }` y devuelve `{ collectionId, collectionScore, contentKind, tags, extracted, entities, latencyMs, engine }`.
