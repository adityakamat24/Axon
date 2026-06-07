namespace Axon;

/// <summary>
/// The phone PWA's service worker — served at "/sw.js" (root scope) by the companion's Kestrel. Push only:
/// a 'push' handler (renders the notification), 'notificationclick' (focuses/opens the app at the deep-link),
/// and 'pushsubscriptionchange' (re-subscribes on Android; iOS recovery is the page-launch self-heal). NO
/// fetch/caching handler — that avoids cache complexity and iOS's 7-day script-writable-storage purge.
/// </summary>
internal static class ServiceWorkerJs
{
    public const string Source = """
self.addEventListener('install', e => self.skipWaiting());
self.addEventListener('activate', e => e.waitUntil(self.clients.claim()));

self.addEventListener('push', event => {
  let d = {};
  try { d = event.data ? event.data.json() : {}; } catch (e) { d = { title: 'Axon', body: event.data ? event.data.text() : '' }; }
  // Accept both the declarative shape ({notification:{...}}) and our classic flat fields.
  const n = d.notification || d;
  const title = n.title || 'Axon';
  const body = n.body || '';
  const url = n.navigate || d.url || '/';
  event.waitUntil(self.registration.showNotification(title, {
    body,
    icon: '/icon-192.png',
    badge: '/badge.png',
    tag: 'axon',
    renotify: true,
    data: { url }
  }));
});

self.addEventListener('notificationclick', event => {
  event.notification.close();
  const url = (event.notification.data && event.notification.data.url) || '/';
  event.waitUntil((async () => {
    const all = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    for (const c of all) { if ('focus' in c) { await c.focus(); return; } }
    if (self.clients.openWindow) await self.clients.openWindow(url);
  })());
});

// Android: the push service rotated the subscription — re-subscribe and re-tell the PC (bearer from IndexedDB).
self.addEventListener('pushsubscriptionchange', event => {
  event.waitUntil((async () => {
    try {
      const reg = self.registration;
      const vapid = await (await fetch('/api/vapid')).json();
      const key = Uint8Array.from(atob(vapid.publicKey.replace(/-/g,'+').replace(/_/g,'/')), c => c.charCodeAt(0));
      const sub = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
      const tok = await idbGet('axonToken');
      if (tok) await fetch('/api/push/resub', { method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ token: tok, sub: sub.toJSON() }) });
    } catch (e) {}
  })());
});

function idbGet(k) {
  return new Promise(res => {
    const o = indexedDB.open('axon', 1);
    o.onupgradeneeded = () => o.result.createObjectStore('kv');
    o.onsuccess = () => { try { const r = o.result.transaction('kv').objectStore('kv').get(k); r.onsuccess = () => res(r.result); r.onerror = () => res(null); } catch (e) { res(null); } };
    o.onerror = () => res(null);
  });
}
""";
}
