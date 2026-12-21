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

  // The subscription the server knows, kept for the service worker (its old one when the push service replaces it)
  // and for the next visit (which reports a replacement the service worker could not).
  async function remember(endpoint, publicKey) {
    if (!("caches" in window)) return;
    const cache = await caches.open("fm-push");
    if (endpoint) await cache.put("/push/current", new Response(JSON.stringify({ endpoint, key: publicKey })));
    else await cache.delete("/push/current");
  }

  async function remembered() {
    if (!("caches" in window)) return null;
    const response = await (await caches.open("fm-push")).match("/push/current");
    return response ? response.json().catch(() => null) : null;
  }

  // iPadOS reports itself as a Mac; a Mac with a touch screen is an iPad.
  const userAgent = () =>
    /Macintosh/.test(navigator.userAgent) && navigator.maxTouchPoints > 1 ? navigator.userAgent.replace("Macintosh", "iPad") : navigator.userAgent;

  function describe(subscription, permission, previousEndpoint = null) {
    return { supported: true, standalone: standalone(), permission, userAgent: userAgent(), subscription: subscription?.toJSON() ?? null, previousEndpoint };
  }

  async function subscribeNow(publicKey) {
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
    return describe(subscription, permission);
  }

  // Safari asks for the permission only within the user's tap, not when the server asks later over the circuit: the
  // button (data-fm-push-key) starts it right in the click, the server then picks up the result with subscribe().
  let pending = null;
  document.addEventListener(
    "click",
    (event) => {
      const button = event.target.closest?.("[data-fm-push-key]");
      if (button && !button.disabled && supported()) pending = subscribeNow(button.dataset.fmPushKey);
    },
    true,
  );

  return {
    // A subscription for another server key (made before the database was new) cannot receive anything: none.
    async state(publicKey) {
      if (!supported()) return { supported: false, standalone: standalone(), permission: null, userAgent: navigator.userAgent, subscription: null };
      const subscription = await (await registration()).pushManager.getSubscription();
      const key = subscription?.options?.applicationServerKey;
      const usable = Notification.permission === "granted" && !(key && toBase64Url(key) !== publicKey);
      if (!usable || !subscription) return describe(null, Notification.permission);
      // Replaced by the push service since the server last confirmed it, and the service worker's report did not
      // get through (e.g. Access session expired): the page reports it.
      const known = await remembered();
      const previous = known && known.key === publicKey && known.endpoint !== subscription.endpoint ? known.endpoint : null;
      return describe(subscription, Notification.permission, previous);
    },

    // The subscription the click on the button started, else (no such button) one started now.
    subscribe(publicKey) {
      const result = pending ?? subscribeNow(publicKey);
      pending = null;
      return result;
    },

    remember,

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

// Chart tooltips: any element with data-tip (lines separated by "\n"; a line starting with "#1 " or "#2 " gets a key
// in that series' color). Shown on hover and keyboard focus; text is set with textContent only.
(() => {
  let tip = null;

  function show(el, x, y) {
    const viz = el.closest(".fm-viz");
    if (!viz) return;
    if (!tip) {
      tip = document.createElement("div");
      tip.id = "fm-tip";
      tip.setAttribute("role", "tooltip");
    }
    if (tip.parentElement !== viz) viz.appendChild(tip); // inherits the chart's light or dark colors
    tip.replaceChildren(
      ...el.dataset.tip.split("\n").map((line) => {
        const row = document.createElement("div");
        row.className = "fm-tip-row";
        const key = /^#([12]) /.exec(line);
        if (key) {
          const stroke = document.createElement("span");
          stroke.className = "fm-tip-key";
          stroke.style.background = `var(--series-${key[1]})`;
          row.appendChild(stroke);
          line = line.slice(3);
        }
        row.appendChild(document.createTextNode(line));
        return row;
      }),
    );
    tip.style.display = "block";
    const box = tip.getBoundingClientRect();
    const left = Math.min(Math.max(8, x + 12), window.innerWidth - box.width - 8);
    const top = y - box.height - 12 < 8 ? y + 16 : y - box.height - 12;
    tip.style.left = `${left}px`;
    tip.style.top = `${top}px`;
  }

  function hide() {
    if (tip) tip.style.display = "none";
  }

  document.addEventListener("pointermove", (e) => {
    const el = e.target.closest?.("[data-tip]");
    if (el) show(el, e.clientX, e.clientY);
    else hide();
  });
  // Leaving the window (pointerleave does not reach document itself), and a click: the chart may re-render with
  // other data under the pointer.
  document.documentElement.addEventListener("pointerleave", hide);
  document.addEventListener("pointerdown", hide);
  document.addEventListener("focusin", (e) => {
    const el = e.target.closest?.("[data-tip]");
    if (!el) return hide();
    const r = el.getBoundingClientRect();
    show(el, r.left + r.width / 2, r.top);
  });
  document.addEventListener("focusout", hide);
})();
