// Riparr's service worker. It's what lets a phone install Riparr as an app, and it does one other job: when
// Riparr can't be reached (off the VPN, server down), a page load shows a small offline page instead of the
// browser's error. It caches nothing else. Riparr's pages are live (Blazor Server), so a cached copy would
// only be stale, and the framework files are fingerprinted and cached by the browser already.
//
// Browsers only run service workers on https:// pages (and localhost), so on a plain http:// LAN address this
// file is never registered and Riparr works as an ordinary page.

// Bump the version when offline.html or the icons change, so installed copies pick up the new files.
const CACHE = 'riparr-offline-v1';
const OFFLINE_URL = 'offline.html';
const PRECACHE = [OFFLINE_URL, 'icons/icon-192.png', 'favicon.svg'];

self.addEventListener('install', event => {
    event.waitUntil(caches.open(CACHE).then(cache => cache.addAll(PRECACHE)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', event => {
    event.waitUntil(
        caches.keys()
            .then(keys => Promise.all(keys.filter(k => k.startsWith('riparr-') && k !== CACHE).map(k => caches.delete(k))))
            .then(() => self.clients.claim()));
});

self.addEventListener('fetch', event => {
    const request = event.request;
    // Page loads only. Everything else (the Blazor connection, the API, images) goes straight to the network.
    if (request.mode !== 'navigate') {
        // The offline page's own icon, served from the cache when the network is gone.
        if (request.method === 'GET' && PRECACHE.some(p => new URL(p, self.registration.scope).href === request.url)) {
            event.respondWith(fetch(request).catch(() => caches.match(request)));
        }
        return;
    }
    event.respondWith(fetch(request).catch(() => caches.match(OFFLINE_URL)));
});
