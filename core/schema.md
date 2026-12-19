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
