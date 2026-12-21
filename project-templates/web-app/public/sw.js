// Startup substitutes the release identifier and declared public shell paths.
const cacheName = 'web-app-shell-' + (/* RELEASE */ 'development');
const offlineFiles = /* OFFLINE_FILES */ [];

self.addEventListener('install', event => {
  event.waitUntil(caches.open(cacheName).then(cache => cache.addAll(offlineFiles)));
});

self.addEventListener('activate', event => {
  event.waitUntil(caches.keys().then(keys => Promise.all(keys
    .filter(key => key.startsWith('web-app-shell-') && key !== cacheName)
    .map(key => caches.delete(key)))));
});

self.addEventListener('fetch', event => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || url.origin !== self.location.origin || !offlineFiles.includes(url.pathname) || url.search) return;
  event.respondWith(caches.open(cacheName).then(async cache => {
    return await cache.match(event.request) ?? fetch(event.request);
  }));
});
