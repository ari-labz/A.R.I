self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', () => self.clients.claim());
// No caching — just enough for Chrome to recognise this as a PWA.
self.addEventListener('fetch', e => e.respondWith(fetch(e.request)));

// Web Push: show Ari's proactive message as a notification. Payload is JSON { title, body, url }.
self.addEventListener('push', e => {
    let data = {};
    try { data = e.data ? e.data.json() : {}; } catch { data = { body: e.data ? e.data.text() : '' }; }
    // The chat was read on another device: take its notification away instead of showing one.
    if (data.type === 'clear') {
        e.waitUntil(self.registration.getNotifications({ tag: data.tag }).then(list => list.forEach(n => n.close())));
        return;
    }
    const title = data.title || 'Ari';
    const options = {
        body: data.body || '',
        icon: '/images/icon-dark.png',
        badge: '/images/icon-dark.png',
        data: { url: data.url || '/' },
        tag: data.tag || 'ari-proactive',
        renotify: true,
    };
    e.waitUntil(self.registration.showNotification(title, options));
});

// Open the chat the notification is about. Focus comes first: Android only lets a notification click focus or open a window
// straight away, and a window waking from the background can take over a second to answer, which used to spend that allowance.
// The running window is then told which chat to open; navigating it is the fallback, because some platforms (iOS, installed web
// apps) refuse to navigate an open window.
self.addEventListener('notificationclick', e => {
    e.notification.close();
    const url = new URL((e.notification.data && e.notification.data.url) || '/', self.location.origin).href;
    const thread = new URL(url).searchParams.get('thread');
    e.waitUntil((async () => {
        const clientList = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        const client = clientList.find(c => 'focus' in c);
        if (!client) return self.clients.openWindow ? self.clients.openWindow(url) : undefined;

        let focused = client;
        try { focused = await client.focus(); } catch { /* focus refused; still try to switch the chat */ }
        if (!thread) return;
        const answered = await new Promise(resolve => {
            const channel = new MessageChannel();
            const timer = setTimeout(() => resolve(false), 3000);
            channel.port1.onmessage = () => { clearTimeout(timer); resolve(true); };
            try { (focused || client).postMessage({ type: 'ari-open-thread', thread }, [channel.port2]); } catch { clearTimeout(timer); resolve(false); }
        });
        if (!answered && 'navigate' in client) { try { await client.navigate(url); } catch { /* not allowed here */ } }
    })());
});
