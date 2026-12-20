# Política de seguridad

## Modelo de seguridad de Tsuyu

- **Contenedor sin privilegios**: la imagen Docker de `tsuyu` corre bajo usuario no-root (`tsuyu`) con datos aislados en `/data`.
- **Credenciales aisladas**: el token de GitHub y los ajustes del servidor guardados desde el asistente web se escriben en `/data/server-settings.json` con permisos `0600` y nunca se incluyen en la bóveda ni en exportaciones.
- **Protección al exponer por red**: cuando publiques Tsuyu fuera de `localhost`, configura `TSUYU_API_KEY` para proteger la API REST y los adjuntos mediante `Authorization: Bearer <clave>`.
- **Sin telemetría ni CDNs**: las fuentes y scripts de la interfaz y la wiki se sirven localmente desde el propio servidor.

## Cómo reportar una vulnerabilidad

Si encuentras un problema de seguridad (inyección, fuga de credenciales, XSS, traversal de rutas o bypass de autenticación):

1. **No abras un issue público** con detalles explotables.
2. Usa **GitHub Security Advisories** en la pestaña *Security → Report a vulnerability* de este repositorio (o contacta directamente al mantenedor a través de [alpefe.me](https://alpefe.me)).
3. Incluye pasos mínimos para reproducir el problema, versión o commit afectado y el impacto estimado.

Se responderá lo antes posible para validar el reporte y publicar una corrección antes de divulgar los detalles.
