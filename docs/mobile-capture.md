# Captura móvil en Tsuyu

Tsuyu puede recibir enlaces y notas rápidas directamente desde la hoja de compartir del móvil tanto en **Android** (PWA instalable) como en **iOS** (Atajo de Apple).

---

## Android — PWA con Share Target nativo

La interfaz web incluye `manifest.webmanifest` con `share_target` apuntando a `/?share=1` y un Service Worker mínimo (`sw.js`) que nunca cachea `/api/*`.

### Instalación

1. Abre `https://<tu-dns>` en **Chrome** (o Edge / Brave) en Android.
2. Si el servidor usa autenticación, pulsa **clave** e introduce tu `TSUYU_API_KEY` (se guarda solo en el navegador).
3. Abre el menú del navegador (`⋮`) y pulsa **Añadir a pantalla de inicio** / **Instalar aplicación**.

### Uso desde otras apps

1. Desde **Instagram**, **TikTok**, **X (Twitter)**, **YouTube** o el navegador, pulsa **Compartir** y elige **tsuyu**.
2. Tsuyu detecta automáticamente la primera URL (`https://...`) aunque Android la mezcle con el texto de la publicación en el parámetro `text`.
3. El texto restante se coloca como extracto/nota. Si compartes solo texto sin enlace, el formulario permite guardarlo directamente como **nota rápida** (URL vacía).
4. Revisa colección o etiquetas y pulsa **guardar en github**.

---

## iOS — Atajo de Apple (3 pasos)

Safari en iOS no implementa Web Share Target para PWAs, pero puedes usar un **Atajo (Shortcut)** conectado a la API REST de Tsuyu:

1. **Entrada del atajo**
   - Abre la app **Atajos**, crea un atajo nuevo llamado `Guardar en Tsuyu`.
   - En ajustes del atajo (`i`), activa **Mostrar en la hoja de compartir**.
   - Configura la entrada para recibir **URL y Texto** de la Hoja de compartir.

2. **Enviar a Tsuyu (`POST /api/bookmarks`)**
   - Añade la acción **Obtener contenido de URL**.
   - URL: `https://<tu-dns>/api/bookmarks`
   - Método: `POST`
   - Cabeceras:
     - `Authorization`: `Bearer <TSUYU_API_KEY>` *(omítela si el servidor no exige clave)*
     - `Content-Type`: `application/json`
   - Cuerpo de solicitud (`JSON`):
     ```json
     {
       "url": "<Entrada del atajo>",
       "note": "",
       "fetchMetadata": true,
       "autoOrganize": true,
       "saveSnapshot": true,
       "source": "ios-shortcut"
     }
     ```

3. **Confirmación**
   - Añade la acción **Mostrar notificación** con el texto `Guardado en Tsuyu`.

### Notas útiles

- Si el enlace compartido es de **X/Twitter**, **TikTok**, **YouTube** o **Instagram** (con `yt-dlp` instalado en el contenedor), el servidor extrae título, autor, portada, hashtags sugeridos y copia Markdown automáticamente.
- Para probar desde terminal que el endpoint responde:
  ```bash
  curl -X POST "https://<tu-dns>/api/bookmarks" \
    -H "Authorization: Bearer <TSUYU_API_KEY>" \
    -H "Content-Type: application/json" \
    -d '{"url":"https://x.com/usuario/status/1234567890","fetchMetadata":true,"autoOrganize":true,"saveSnapshot":true,"source":"ios-shortcut"}'
  ```
