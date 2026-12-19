# tsuyu — Esquema del repositorio privado de GitHub

`tsuyu` almacena el 100 % de los marcadores, colecciones, etiquetas, highlights, copias Markdown y configuración dentro de un repositorio **privado** de GitHub (`private: true`).

```text
<owner>/<repo>/
├── .tsuyu/
│   ├── schema-version.json   # Versión del esquema y verificación private:true
│   ├── config.json           # Configuración compartida (UI, DNS extensión, agente, LLM, reglas)
│   ├── collections.json      # Colecciones jerárquicas con micro-pills AlPeFe
│   ├── tags.json             # Metadatos de etiquetas
│   └── filters.json          # Filtros inteligentes
├── bookmarks/
│   ├── index.json            # Índice ligero para búsquedas y listado rápido
│   └── items/
│       └── <id>.json         # Marcador completo (nota Markdown, highlights, metadatos agénticos)
├── snapshots/
│   └── <id>.md               # Copia permanente en Markdown
└── README.md
```

Todas las escrituras se realizan en un único commit atómico mediante la GitHub Git Data API tras verificar `repo.private === true`.

## Campos aditivos (Fase 1)

Compatibles hacia atrás con bóvedas existentes (los campos ausentes se deserializan con sus valores por defecto):

- `type`: además de `link`, `article`, `image`, `video`, `document` y `audio`, admite `note` (notas puras sin URL) y `file` (archivos locales o adjuntos).
- `source` (en `Bookmark` y `BookmarkIndexEntry`, por defecto `"web"`): plataforma de origen inferida automáticamente (`web`, `instagram`, `tiktok`, `x`, `youtube`, `reddit`, `github`, `note`, `file`).
- `fileKind` (opcional, en `Bookmark` y `BookmarkIndexEntry`): etiqueta de tipo de archivo detectada (p. ej. `pdf`, `markdown`, `python`, `png`).
- `agent.contentKind` (opcional): categoría de contenido inferida o clasificada (`tutorial`, `herramienta`, `receta`, `articulo`, `video`, `referencia`, `nota`, `lugar`).
- `agent.extracted` (opcional): objeto JSON flexible con datos estructurados extraídos del marcador o nota (`hashtags`, `mentions`, `price`/`prices`, `date`/`dates`, `author`, `entities`, `tools`, `location`).

## Sidecar opcional de IA local (`tsuyu-ai`)

`docker-compose.yml` incluye un servicio opcional bajo `profiles: ["ai"]` basado en `ghcr.io/ggml-org/llama.cpp:server` (solo red interna en el puerto `8080`). Para activarlo sin modificar `.tsuyu/config.json`:

```bash
# .env
TSUYU_LLM_PROVIDER=openai_compatible
TSUYU_LLM_BASE_URL=http://tsuyu-ai:8080/v1
TSUYU_LLM_MODEL=nuextract-tiny
TSUYU_AI_MODEL_FILE=NuExtract-tiny-v1.5-Q4_K_M.gguf

docker compose --profile ai up -d
```

Cuando `TSUYU_LLM_BASE_URL` apunta a un host local o interno de Docker (`tsuyu-ai`, `localhost`, `127.0.0.1`), no se exige `TSUYU_LLM_API_KEY`.
