// The app is Blazor Server: without the server there is no data, so the worker only makes the app installable and
// shows an offline page instead of the browser's error when a navigation fails. Everything else goes to the network.
const CACHE = "fm-offline-v1";
const PUSH_CACHE = "fm-push";
const OFFLINE_ASSETS = ["/offline.html", "/favicon.svg", "/icons/icon-192.png"];

self.addEventListener("install", (event) => {
  event.waitUntil(caches.open(CACHE).then((cache) => cache.addAll(OFFLINE_ASSETS)).then(() => self.skipWaiting()));
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches.keys()
      // fm-push holds the current push subscription (see pushsubscriptionchange), not cached files.
      .then((keys) => Promise.all(keys.filter((key) => key !== CACHE && key !== PUSH_CACHE).map((key) => caches.delete(key))))
      .then(() => self.clients.claim()),
  );
});

self.addEventListener("fetch", (event) => {
  if (event.request.mode !== "navigate") return;
  event.respondWith(fetch(event.request).catch(() => caches.match("/offline.html")));
});

// Web Push: the server sends {title, body, url, tag}, encrypted for this browser.
self.addEventListener("push", (event) => {
  let data = {};
  try {
    data = event.data ? event.data.json() : {};
  } catch {
    data = { body: event.data.text() };
  }
  event.waitUntil(
    self.registration.showNotification(data.title || "Finanzen", {
      body: data.body || "",
      icon: "/icons/icon-192.png",
      badge: "/icons/badge-96.png",
      lang: "de",
      tag: data.tag || undefined,
      // A message with the tag of one still shown replaces it, without renotify silently (a second test, a retry).
      renotify: !!data.tag,
      data: { url: data.url || "/" },
    }),
  );
});

// Opens the page the message leads to, in the app's window if one is open.
self.addEventListener("notificationclick", (event) => {
  event.notification.close();
  const url = new URL(event.notification.data?.url || "/", self.location.origin).href;
  event.waitUntil(
    (async () => {
      const windows = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
      const open = windows.find((w) => new URL(w.url).origin === self.location.origin);
      if (open) {
        try {
          await open.focus();
          await open.navigate(url);
          return;
        } catch {
          // Not controlled by this worker: open a new window instead.
        }
      }
      await self.clients.openWindow(url);
    })(),
  );
});

// The push service replaced the subscription: subscribe again if it did not, and report old and new to the server,
// which takes the new one over if it knows the old one. Without oldSubscription (Firefox) the subscription the app
// last saw stands in (fmPush in app.js keeps it in the cache fm-push).
self.addEventListener("pushsubscriptionchange", (event) => {
  event.waitUntil(
    (async () => {
      const cache = await caches.open(PUSH_CACHE);
      const saved = await cache.match("/push/current").then((r) => (r ? r.json() : null)).catch(() => null);
      const oldEndpoint = event.oldSubscription?.endpoint ?? saved?.endpoint;
      const key = event.oldSubscription?.options?.applicationServerKey ?? (saved ? fromBase64Url(saved.key) : null);
      if (!oldEndpoint || !key) return;
      const subscription = event.newSubscription ?? (await self.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key }));
      const response = await fetch("/push/resubscribe", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        credentials: "same-origin",
        body: JSON.stringify({ oldEndpoint, subscription: subscription.toJSON() }),
      });
      if (response.ok && saved) {
        await cache.put("/push/current", new Response(JSON.stringify({ endpoint: subscription.endpoint, key: saved.key })));
      }
    })(),
  );
});

function fromBase64Url(text) {
  return Uint8Array.from(atob(text.replace(/-/g, "+").replace(/_/g, "/")), (c) => c.charCodeAt(0));
}
