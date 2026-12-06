// Service worker - pozwala zainstalować FinTeczkę jako aplikację (PWA). Dane zawsze z sieci (bez cache danych finansowych).
// Nowa wersja przy każdej zmianie logo albo ikon - stara pamięć podręczna jest usuwana przy aktywacji.
const CACHE = "finteczka-static-v7";
const ASSETS = ["img/logo.svg", "img/icon-192.png", "img/icon-512.png", "img/icon-maskable-512.png", "manifest.webmanifest"];

self.addEventListener("install", e => { e.waitUntil(caches.open(CACHE).then(c => c.addAll(ASSETS))); self.skipWaiting(); });
self.addEventListener("activate", e => {
    e.waitUntil(caches.keys().then(keys => Promise.all(keys.filter(k => k !== CACHE).map(k => caches.delete(k)))));
    self.clients.claim();
});
self.addEventListener("fetch", e => {
    const url = new URL(e.request.url);
    if (e.request.method !== "GET" || url.origin !== location.origin) return;
    if (ASSETS.some(a => url.pathname.endsWith(a))) {
        e.respondWith(caches.match(e.request).then(r => r || fetch(e.request)));
    }
});
