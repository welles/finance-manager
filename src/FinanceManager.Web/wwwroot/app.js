if ("serviceWorker" in navigator) {
  window.addEventListener("load", () => navigator.serviceWorker.register("/service-worker.js", { scope: "/" }));
}

// Web Push for the Blazor components (NotificationsCard, PushRegistration).
window.fmPush = (() => {
  const toBase64Url = (buffer) =>
    btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  const fromBase64Url = (text) =>
    Uint8Array.from(atob(text.replace(/-/g, "+").replace(/_/g, "/")), (c) => c.charCodeAt(0));
  const supported = () => "serviceWorker" in navigator && "PushManager" in window && "Notification" in window;
  const standalone = () => window.matchMedia("(display-mode: standalone)").matches || navigator.standalone === true;

  async function registration() {
    // Never settles without a service worker (e.g. blocked): give up after a while.
    const timeout = new Promise((_, reject) => setTimeout(() => reject(new Error("Service Worker nicht aktiv")), 10000));
    return Promise.race([navigator.serviceWorker.ready, timeout]);
  }

  // For the service worker: the subscription it reports as old one when the push service replaces it.
  async function remember(subscription, publicKey) {
    if (!("caches" in window)) return;
    const cache = await caches.open("fm-push");
    if (subscription) await cache.put("/push/current", new Response(JSON.stringify({ endpoint: subscription.endpoint, key: publicKey })));
    else await cache.delete("/push/current");
  }

  function describe(subscription, permission) {
    return { supported: true, standalone: standalone(), permission, userAgent: navigator.userAgent, subscription: subscription?.toJSON() ?? null };
  }

  return {
    // A subscription for another server key (made before the database was new) cannot receive anything: none.
    async state(publicKey) {
      if (!supported()) return { supported: false, standalone: standalone(), permission: null, userAgent: navigator.userAgent, subscription: null };
      const subscription = await (await registration()).pushManager.getSubscription();
      const key = subscription?.options?.applicationServerKey;
      const usable = Notification.permission === "granted" && !(key && toBase64Url(key) !== publicKey);
      if (usable && subscription) await remember(subscription, publicKey);
      return describe(usable ? subscription : null, Notification.permission);
    },

    async subscribe(publicKey) {
      const permission = await Notification.requestPermission();
      if (permission !== "granted") return describe(null, permission);
      const push = (await registration()).pushManager;
      let subscription = await push.getSubscription();
      // Subscribed for another server key (e.g. after a new database): unusable, replace it.
      const key = subscription?.options?.applicationServerKey;
      if (subscription && key && toBase64Url(key) !== publicKey) {
        await subscription.unsubscribe();
        subscription = null;
      }
      subscription ??= await push.subscribe({ userVisibleOnly: true, applicationServerKey: fromBase64Url(publicKey) });
      await remember(subscription, publicKey);
      return describe(subscription, permission);
    },

    async unsubscribe() {
      if (!supported()) return null;
      const subscription = await (await registration()).pushManager.getSubscription();
      if (!subscription) return null;
      await remember(null);
      await subscription.unsubscribe();
      return subscription.endpoint;
    },
  };
})();
