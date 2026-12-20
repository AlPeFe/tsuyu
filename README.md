<div align="center">

<img src="landing/icons/matrix-3x3.svg" width="56" height="56" alt="tsuyu logo" />

# tsuyu

**Archivo personal self-hosted para enlaces, vídeos sociales, notas con imágenes y archivos.**  
Sin base de datos externa · Disco local o GitHub privado · `.NET 10` sin dependencias NuGet + encoder opcional en Rust/ONNX.

<p>
  <a href="https://tsuyuapp.alpefe.me"><img src="https://img.shields.io/badge/wiki-tsuyuapp.alpefe.me-2b7de9?style=flat-square" alt="Wiki y documentación" /></a>
  <img src="https://img.shields.io/badge/.NET-10_%C2%B7_0_NuGets-2aa36b?style=flat-square" alt=".NET 10 sin NuGets" />
  <img src="https://img.shields.io/badge/encoder-Rust_%2B_ONNX-d85c3f?style=flat-square" alt="Rust + ONNX" />
  <img src="https://img.shields.io/badge/docker-compose_ready-1c1e1a?style=flat-square" alt="Docker Compose" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-6c7066?style=flat-square" alt="MIT License" /></a>
</p>

<p>
  <a href="#inicio-rápido">Inicio rápido</a> ·
  <a href="#capturas">Capturas</a> ·
  <a href="#almacenamiento">Almacenamiento</a> ·
  <a href="#clasificación-en-cpu">Encoder ONNX</a> ·
  <a href="#arquitectura">Arquitectura</a> ·
  <a href="#api-cli-y-mcp">API y MCP</a> ·
  <a href="https://tsuyuapp.alpefe.me">Wiki ↗</a>
</p>

</div>

<p align="center">
  <a href="https://tsuyuapp.alpefe.me/#capturas">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="landing/shots/shot-moodboard.png" />
      <source media="(prefers-color-scheme: light)" srcset="landing/shots/shot-cards.png" />
      <img src="landing/shots/shot-cards.png" alt="Interfaz de tsuyu" width="100%" />
    </picture>
  </a>
</p>

---

## Qué hace

| | |
| :--- | :--- |
| **Sin base de datos** | Toda tu bóveda vive como ficheros JSON, Markdown, miniaturas y adjuntos en `/data/vault` o sincronizada con un repositorio privado de GitHub. |
| **Respuesta inmediata** | Guardar, mover o editar responde en milisegundos desde memoria; la descarga de metadatos, portadas, clasificación y commits corren en una cola FIFO en segundo plano con refresco por SSE. |
| **Notas con imágenes pegadas** | Crea notas Markdown desde la barra superior y pega capturas (`Ctrl+V`), arrastra archivos o adjunta fotos (hasta 8 MB). La primera imagen se asigna automáticamente como portada. |
| **Captura social y PWA móvil** | Extrae título, autor y portada de YouTube, X/Twitter, TikTok e Instagram. Instalable como PWA en Android/iOS para recibir enlaces desde el menú *Compartir*. |
| **Clasificación en CPU sin LLM** | Sidecar opcional `tsuyu-encoder` (Rust + ONNX Runtime + GLiNER2) que propone colección en ~20–40 ms en CPU sin servidor Python ni APIs externas. |
| **Extensión Firefox, app Android, CLI y MCP** | Extensión Firefox MV3 (`Alt+Shift+S`, menú contextual y notas con imágenes pegadas), app Android nativa con receptor *Compartir → tsuyu* (enlaces, fotos y archivos) + WebView, CLI y servidor MCP. |

---

## Inicio rápido

No necesitas configurar `.env` ni crear tokens antes de empezar.

```bash
git clone https://github.com/AlPeFe/tsuyu.git
cd tsuyu
docker compose up -d --build
```

Abre **[http://localhost:8765](http://localhost:8765)** y elige cómo guardar tu archivo en el asistente inicial:

1. **Guardar en local**: crea la bóveda en `./data/vault` dentro del volumen Docker y entra al instante.
2. **Conectar con GitHub**: autentica con código de dispositivo (*Device Flow*, sin crear OAuth Apps propias) o con un PAT, selecciona o crea tu repositorio privado y sincroniza.

> **Exponer por internet / LAN**  
> Si publicas el puerto `8765` tras Cloudflare Tunnel, Caddy o Nginx, añade `TSUYU_API_KEY` en tu entorno (o en `.env`) para exigir cabecera `Authorization: Bearer <clave>`.

---

## Capturas

<table>
  <tr>
    <td width="50%">
      <img src="landing/shots/shot-cards.png" alt="Vista tarjetas en modo claro Putty Stone" />
      <br /><sub><strong>Tarjetas (Putty Stone)</strong> · Colecciones, filtros por tipo y portadas automáticas</sub>
    </td>
    <td width="50%">
      <img src="landing/shots/shot-moodboard.png" alt="Vista moodboard en modo oscuro Anodized Charcoal" />
      <br /><sub><strong>Moodboard (Anodized Charcoal)</strong> · Cuadrícula visual de alta densidad</sub>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <img src="landing/shots/shot-detail.png" alt="Inspector lateral de nota con imagen pegada" />
      <br /><sub><strong>Inspector de nota</strong> · Markdown, imágenes pegadas y vista previa en vivo</sub>
    </td>
    <td width="50%">
      <img src="landing/shots/shot-wizard.png" alt="Asistente de primer arranque" />
      <br /><sub><strong>Primer arranque</strong> · Elige disco local o GitHub privado en el navegador</sub>
    </td>
  </tr>
</table>

---

## Almacenamiento

Puedes alternar entre ambos modos o exportar tus datos en cualquier momento: no hay formato propietario.

| Modo | Ubicación | Cuándo usarlo |
| :--- | :--- | :--- |
| **Disco local** | `./data/vault` (`/data/vault` en Docker) | Máxima velocidad, 100% offline, copias de seguridad con `rsync`, Borg o Restic. |
| **GitHub privado** | `usuario/repo` vía GitHub Contents API | Historial Git completo por cada cambio y respaldo remoto automático sin volumen persistente. |

Estructura de la bóveda:

```text
vault/
├── .tsuyu/config.json              # Colecciones, reglas y configuración del agente
├── attachments/<id>.<ext>          # Imágenes y archivos pegados o adjuntados en notas
├── bookmarks/
│   ├── index.json                  # Índice compacto cargado en RAM
│   └── items/<id>.json             # Ficha completa de cada marcador o nota
├── snapshots/<id>.md               # Texto capturado de artículos y páginas
└── thumbnails/<id>.jpg             # Miniaturas cacheadas en local
```

> Las credenciales configuradas desde el asistente web se guardan en `/data/server-settings.json` con permisos `0600` (solo lectura/escritura para el usuario del proceso) y nunca se escriben en el repositorio de la bóveda.

---

## Clasificación en CPU

Por defecto Tsuyu funciona con un único contenedor ligero. Si quieres clasificación automática en tus colecciones sin depender de un LLM en la nube, activa el perfil `encoder`:

```bash
TSUYU_ENCODER_URL=http://tsuyu-encoder:8081 \
docker compose --profile encoder up -d --build
```

- Implementado en Rust (`encoder/`) sobre ONNX Runtime (`gliner2-multi-v1`).
- Sin runtime de Python ni CUDA: corre en CPU con ~20–40 ms por elemento.
- Si prefieres un LLM local (`llama.cpp` / Ollama) o un endpoint OpenAI-compatible, consulta la sección [Clasificación en CPU](https://tsuyuapp.alpefe.me/#encoder) en la wiki o [`.env.example`](.env.example).

---

## Arquitectura

```text
tsuyu/
├── src/Tsuyu/            # Binario único .NET 10 (0 paquetes NuGet externos): web, REST, SSE, CLI y MCP
├── web/                  # Interfaz web vanilla (HTML/CSS/JS sin bundlers) + PWA share_target
├── encoder/              # Microservicio opcional en Rust + ONNX Runtime (gliner2-rs)
├── landing/              # Wiki técnica y documentación desplegada en https://tsuyuapp.alpefe.me
├── firefox-extension/    # Extensión Manifest V3: popup (Alt+Shift+S), notas con imágenes, menú contextual y sidebar
├── android/              # App Android nativa (Kotlin): receptor Compartir → tsuyu (URLs, fotos, archivos) + WebView
├── skill/tsuyu/          # Skill agéntico y referencia de comandos CLI/MCP
├── core/schema.md        # Esquema de datos de la bóveda
├── docs/                 # Guías operativas (captura móvil Android/iOS)
└── tests/Tsuyu.Tests/    # Suite de 112 pruebas unitarias e integración
```

---

## API, CLI y MCP

El mismo ejecutable `tsuyu` cubre los tres modos de uso:

```bash
# Servidor web + API REST + SSE
dotnet run --project src/Tsuyu -- serve --host 127.0.0.1 --port 8765

# Servidor MCP sobre stdio (para conectar clientes agénticos)
dotnet run --project src/Tsuyu -- mcp

# Empaquetar extensión de Firefox (.xpi en dist/)
dotnet run --project src/Tsuyu -- pack-extension
```

Endpoints principales:

| Método y ruta | Función |
| :--- | :--- |
| `GET /api/health` | Estado del servicio, modo de almacenamiento y trabajos pendientes en cola |
| `GET /api/bookmarks` / `POST /api/bookmarks` | Listado con búsqueda/filtros y alta inmediata (URL o nota) |
| `GET /api/events` | Stream SSE con actualizaciones en tiempo real (`bookmark.updated`, `job.done`, …) |
| `POST /api/attachments` | Subida de imágenes y archivos (hasta 8 MB) |
| `POST /api/import` | Importación automática (Netscape HTML, Raindrop CSV, Pocket, JSON, Markdown) |
| `GET /api/collections` / `DELETE /api/collections/{id}` | Gestión de colecciones |

Referencia completa de endpoints, variables de entorno y captura móvil en **[tsuyuapp.alpefe.me](https://tsuyuapp.alpefe.me)**.

---

## Desarrollo local y pruebas

Requisitos: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (y opcionalmente Rust 1.85+ si modificas `encoder/`).

```bash
# Compilar y ejecutar los 112 tests
dotnet build Tsuyu.sln
dotnet test Tsuyu.sln

# Instalar el binario tsuyu en ~/.local/bin y el skill en ~/.agents/skills/tsuyu
bash scripts/install-skill.sh
```

Si quieres colaborar o reportar un problema, revisa [`CONTRIBUTING.md`](CONTRIBUTING.md) y [`SECURITY.md`](SECURITY.md).

---

## Documentación y licencia

- **Wiki completa**: [tsuyuapp.alpefe.me](https://tsuyuapp.alpefe.me)
- **App Android nativa**: [`android/README.md`](android/README.md) · [Descargar APK](https://tsuyuapp.alpefe.me/downloads/tsuyu-android-1.0.0.apk)
- **Extensión Firefox (MV3)**: [`firefox-extension/`](firefox-extension/) · [Descargar `.xpi`](https://tsuyuapp.alpefe.me/downloads/tsuyu-firefox-1.1.0.xpi)
- **Esquema de la bóveda**: [`core/schema.md`](core/schema.md)
- **Captura móvil (PWA / iOS / Android)**: [`docs/mobile-capture.md`](docs/mobile-capture.md)
- **Encoder Rust + ONNX**: [`encoder/README.md`](encoder/README.md)
- **Identidad visual**: línea `ARC` (`Systems & Archives`) · [`AlPeFe/brand`](https://github.com/AlPeFe/brand)
- **Licencia**: [MIT](LICENSE) © 2026 AlPeFe
