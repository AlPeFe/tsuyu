# Contribuir a Tsuyu

Gracias por dedicar tiempo a mejorar **tsuyu**. Este proyecto prioriza la simplicidad operativa, la velocidad en hardware modesto y el control total de los datos.

## Reglas de arquitectura

Antes de abrir una PR, ten presentes estas decisiones de diseño:

1. **Cero dependencias NuGet externas en `src/Tsuyu`**: el binario principal usa únicamente la BCL de `.NET 10` (`ASP.NET Core SlimBuilder`, `System.Text.Json`, `System.Threading.Channels`, `HttpClient`).
2. **Frontend sin bundlers (`web/` y `landing/`)**: HTML, CSS y JavaScript vanilla con fuentes alojadas en local (sin CDNs externos ni frameworks JS).
3. **Respuestas inmediatas**: las operaciones pesadas (fetch de metadatos, miniaturas, clasificación ONNX/LLM y commits a GitHub) deben ejecutarse en la cola FIFO en segundo plano y notificarse por SSE.
4. **Identidad visual**: la interfaz y la wiki siguen el sistema [`AlPeFe/brand`](https://github.com/AlPeFe/brand) (`Putty Stone` / `Anodized Charcoal`, `ArkPixel` + `OpenMono`).
5. **Privacidad por defecto**: las credenciales del servidor se almacenan en `/data/server-settings.json` (`0600`) y nunca dentro de la bóveda ni del repositorio de código.

## Entorno de desarrollo

```bash
# Compilar y pasar toda la suite de tests (.NET 10)
dotnet build Tsuyu.sln
dotnet test Tsuyu.sln

# Arrancar servidor local (usa ./data/vault si eliges modo local en el asistente)
dotnet run --project src/Tsuyu -- serve --host 127.0.0.1 --port 8765

# Comprobar el encoder en Rust (opcional)
cargo check --manifest-path encoder/Cargo.toml
```

## Pull Requests

- Crea una rama descriptiva (`feat/...`, `fix/...`, `docs/...`) desde `main`.
- Incluye pruebas unitarias para cualquier comportamiento nuevo o corrección en `src/Tsuyu`.
- Si modificas `web/styles.css` o `web/js/app.js`, incrementa el parámetro de versión (`?v=N`) en `web/index.html` y el nombre de caché en `web/sw.js`.
- Mantén los commits claros y concisos (`feat:`, `fix:`, `docs:`, `refactor:`).
