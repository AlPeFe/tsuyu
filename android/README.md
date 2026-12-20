# tsuyu para Android

App nativa ligera en Kotlin (Android 8.0+, API 26+) para compartir contenido directamente con tu servidor **tsuyu** desde cualquier aplicación del móvil y navegar por tu archivo.

## Qué hace

- **Receptor nativo en el menú Compartir (`ACTION_SEND` / `ACTION_SEND_MULTIPLE`)**:
  - **Enlaces y redes sociales** (TikTok, Instagram, YouTube, X, Reddit, Chrome, Firefox): extrae automáticamente la URL limpia y el texto acompañante, detecta la plataforma y permite elegir colección o dejar `Automático (IA)` para que clasifique el backend.
  - **Imágenes y fotos** (una o varias a la vez desde Galería, Cámara, capturas o WhatsApp): redimensiona automáticamente fotos > 5 MB a JPEG ≤ 1920 px, las sube a `POST /api/attachments` y crea la nota con portada automática.
  - **Archivos y texto plano**: sube PDFs/documentos (hasta 8 MB) o guarda texto seleccionado como nota Markdown.
  - **Modo guardado instantáneo** (opcional en Ajustes): al pulsar *Compartir → tsuyu*, guarda en segundo plano sin abrir diálogo, muestra un aviso y te devuelve al instante a la app original.
- **Archivo integrado (`WebView`)**: abre tu instancia de tsuyu directamente con autenticación Bearer/`localStorage`, soporte de carga de archivos y botón de ajustes.
- **Sin dependencias externas**: compila únicamente sobre el SDK estándar de Android + Kotlin stdlib (APK compacto, arranque inmediato, tema `Putty Stone` / `Anodized Charcoal`).

## Compilar el APK

Requisitos: JDK 17/21 y Android SDK (API 36/37).

```bash
cd android
# Crea local.properties si no lo gestiona Android Studio:
echo "sdk.dir=$HOME/Android/Sdk" > local.properties

gradle :app:assembleDebug
# APK generado en: app/build/outputs/apk/debug/app-debug.apk
```

Para instalar por USB con `adb`:

```bash
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

## Primer uso

1. Abre **tsuyu** en el móvil.
2. Introduce la URL de tu servidor (por ejemplo `https://tsuyu.alpefe.me` o `http://192.168.1.223:8765`) y tu `TSUYU_API_KEY` si la tienes configurada.
3. Pulsa **Probar y guardar**. A partir de ese momento, **tsuyu** aparecerá en el menú **Compartir** de todo el sistema.
