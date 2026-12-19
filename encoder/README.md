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

## Endpoints

- `GET /health` → estado del motor y modo de ejecución ONNX.
- `POST /analyze` → recibe `{ text, collections, existingTags, maxTags }` y devuelve `{ collectionId, collectionScore, contentKind, tags, extracted, entities, latencyMs, engine }`.
