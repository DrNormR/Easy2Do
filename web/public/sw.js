// Easy2Do service worker: keeps the app's own files on the device so it opens
// without a connection. Notes are not cached here (the app keeps them itself),
// and requests to Supabase or any other site are never touched.

const CACHE = "easy2do-app-v1";
const STATIC = ["/manifest.webmanifest", "/icon.png"];
// Servers may add "Vary: Origin/Accept-Encoding"; script requests carry headers the
// saved copies were not fetched with, so lookups must ignore Vary or they always miss.
const MATCH = { ignoreVary: true };

/** The /assets/… files (hashed JS and CSS) that a copy of index.html loads. */
function assetsIn(html) {
  return [...new Set([...html.matchAll(/["'](\/assets\/[^"']+)["']/g)].map((m) => m[1]))];
}

/** Caches the page plus the exact asset files it uses, and drops assets from older builds. */
async function storePage(cache, response) {
  const html = await response.clone().text();
  const assets = assetsIn(html);
  await cache.put("/", response);
  await Promise.all(
    assets.map(async (a) => {
      if (!(await cache.match(a, MATCH))) await cache.add(a);
    }),
  );
  for (const req of await cache.keys()) {
    const path = new URL(req.url).pathname;
    if (path.startsWith("/assets/") && !assets.includes(path)) await cache.delete(req);
  }
}

self.addEventListener("install", (event) => {
  event.waitUntil(
    (async () => {
      const cache = await caches.open(CACHE);
      await cache.addAll(STATIC);
      const page = await fetch("/", { cache: "no-store" });
      if (page.ok) await storePage(cache, page);
      await self.skipWaiting();
    })(),
  );
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    (async () => {
      for (const k of await caches.keys()) if (k !== CACHE) await caches.delete(k);
      await self.clients.claim();
    })(),
  );
});

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return; // Supabase etc. go straight to the network

  if (req.mode === "navigate") {
    // Always try for the newest app first; fall back to the saved copy offline.
    event.respondWith(
      (async () => {
        const cache = await caches.open(CACHE);
        try {
          const res = await fetch(req);
          if (res.ok) event.waitUntil(storePage(cache, res.clone()).catch(() => {}));
          return res;
        } catch {
          return (await cache.match("/", MATCH)) || Response.error();
        }
      })(),
    );
    return;
  }

  if (url.pathname.startsWith("/assets/")) {
    // Hashed file names never change content, so the saved copy is always right.
    event.respondWith(
      (async () => {
        const cache = await caches.open(CACHE);
        const hit = await cache.match(req, MATCH);
        if (hit) return hit;
        const res = await fetch(req);
        if (res.ok) cache.put(req, res.clone());
        return res;
      })(),
    );
    return;
  }

  if (STATIC.includes(url.pathname)) {
    // Saved copy right away, refreshed in the background.
    event.respondWith(
      (async () => {
        const cache = await caches.open(CACHE);
        const hit = await cache.match(req, MATCH);
        const fresh = fetch(req)
          .then((res) => {
            if (res.ok) cache.put(req, res.clone());
            return res;
          })
          .catch(() => hit);
        return hit || fresh;
      })(),
    );
  }
});
