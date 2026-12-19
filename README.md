# tsuyu

Archivo de marcadores, notas y destacados tipo Raindrop en `.NET 10` respaldado en un repositorio privado de GitHub, desplegable en Docker tras DNS con extensión de Firefox, CLI y servidor MCP agéntico.

Línea `ARC` (`Systems & Archives`) · identidad visual [`AlPeFe/brand`](https://github.com/AlPeFe/brand) (`Putty Stone` / `Anodized Charcoal`, `ArkPixel` + `OpenMono` en local, marca Matrix 3×3).

## Qué incluye

- **`src/Tsuyu`** (`.NET 10`, cero paquetes NuGet externos): un solo binario `tsuyu` que ejecuta el servidor web + API REST (`serve`), el CLI agéntico, el servidor MCP (`mcp`) y el empaquetador de la extensión (`pack-extension`).
- **`web/`**: interfaz estática sin bundlers con 4 vistas (`tarjetas`, `lista`, `titulares`, `moodboard`), colecciones jerárquicas, filtros, highlights, snapshots Markdown y agente integrado.
- **`firefox-extension/`**: Manifest V3 con popup (`Alt+Shift+S`), panel lateral nativo (`Alt+Shift+G`), web highlighter y conexión directa al servidor Docker por DNS (`https://tsuyu.alpefe.me`) mediante `TSUYU_API_KEY`.
- **`Dockerfile` y `docker-compose.yml`**: imagen multi-stage `.NET 10` con usuario no-root y `HEALTHCHECK` en `/api/health`.
- **`skill/tsuyu/SKILL.md`**: skill agéntico para CLI y MCP.

## Despliegue en Docker + DNS

1. Copia `.env.example` a `.env` y rellena `TSUYU_REPO`, `TSUYU_GITHUB_TOKEN` y `TSUYU_API_KEY`:
   ```bash
   cp .env.example .env
   docker compose up -d --build
   ```
2. Expón el puerto `8765` tras tu reverse proxy / Cloudflare Tunnel / Caddy con tu DNS (por ejemplo `https://tsuyu.alpefe.me`).
3. En la extensión de Firefox (`about:debugging#/runtime/this-firefox` → `firefox-extension/manifest.json` o `dist/tsuyu-firefox-1.0.0.xpi`), abre **Opciones**, introduce `https://tsuyu.alpefe.me` y tu `TSUYU_API_KEY`, y pulsa **guardar, probar dns y sincronizar**.

## Desarrollo local y tests

```bash
dotnet build Tsuyu.sln
dotnet test Tsuyu.sln
dotnet run --project src/Tsuyu -- pack-extension
dotnet run --project src/Tsuyu -- serve --host 127.0.0.1 --port 8765
```

Instalar el binario `tsuyu` en `~/.local/bin` y el skill en `~/.agents/skills/tsuyu`:
```bash
bash scripts/install-skill.sh
```
