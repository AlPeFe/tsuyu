const CACHE_NAME = "tsuyu-shell-v15";
const SHELL_ASSETS = [
  "/",
  "/manifest.webmanifest",
  "/icons/matrix-3x3.svg",
];

self.addEventListener("install", (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME)
      .then((cache) => cache.addAll(SHELL_ASSETS).catch(() => {}))
      .then(() => self.skipWaiting())
  );
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k))))
      .then(() => self.clients.claim())
  );
});

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") return;

  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;

  // Never cache API calls.
  if (url.pathname.startsWith("/api/")) return;

  // Network-first for navigations so updated UI and share params always hit live app.
  if (req.mode === "navigate") {
    event.respondWith(
      fetch(req)
        .then((resp) => {
          if (resp.ok && !url.searchParams.has("share")) {
            const copy = resp.clone();
            caches.open(CACHE_NAME).then((cache) => cache.put("/", copy)).catch(() => {});
          }
          return resp;
        })
        .catch(() => caches.match("/").then((cached) => cached || Response.error()))
    );
  }
});
