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
        e.waitUntil(self.registration.getNotifications({ tag: data.tag }).then(list => list
            // This can arrive after a newer reply's notification, which has to stay.
            .filter(n => !(n.data && n.data.sent > data.sent)).forEach(n => n.close())));
        return;
    }
    if (data.type === 'call') { e.waitUntil(ring(data)); return; }
    const title = data.title || 'Ari';
    const options = {
        body: data.body || '',
        icon: '/images/icon-dark.png',
        badge: '/images/icon-dark.png',
        data: { url: data.url || '/', sent: data.sent },
        tag: data.tag || 'ari-proactive',
        renotify: true,
    };
    e.waitUntil(self.registration.showNotification(title, options).then(() => data.id && fetch('/api/v1/push/shown', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ id: data.id }),
    }).catch(() => {})));
});

// Says what happened on this device. The call's own secret allows it, so it works with the phone locked and the app closed.
const reportCall = (token, state) => fetch('/api/v1/calls/state', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ token, state }),
}).then(r => r.ok, () => null);

const RING_TIMES = 3, RING_EVERY_MS = 7000;

async function ring(data) {
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    // An open window rings by itself.
    windows.forEach(w => w.postMessage({ type: 'ari-call', token: data.token, thread: new URL(data.url, self.location.origin).searchParams.get('thread') }));
    const show = () => self.registration.showNotification(data.title || 'Ari', {
        body: data.body, icon: '/images/icon-dark.png', badge: '/images/icon-dark.png', tag: data.tag, renotify: true,
        requireInteraction: true, vibrate: [600, 250, 600, 250, 600],
        data: { url: data.url, token: data.token },
        actions: [{ action: 'answer', title: 'Answer' }, { action: 'decline', title: 'Decline' }],
    });
    await show();
    // Refused means it is already over; unreachable (null) is worth ringing for anyway.
    if (await reportCall(data.token, 'shown') === false) {
        (await self.registration.getNotifications({ tag: data.tag })).forEach(n => n.close());
        await self.registration.showNotification('Missed call from ' + (data.title || 'Ari'), { icon: '/images/icon-dark.png', badge: '/images/icon-dark.png', tag: data.tag, data: { url: data.url } });
        return;
    }
    // Shown again so it buzzes more than once, until it is answered, dismissed or replaced.
    for (let i = 1; i < RING_TIMES; i++) {
        await new Promise(r => setTimeout(r, RING_EVERY_MS));
        const still = (await self.registration.getNotifications({ tag: data.tag })).some(n => n.data && n.data.token === data.token);
        if (!still || await reportCall(data.token, 'shown') === false) return;
        await show();
    }
}

// Open the chat the notification is about. Focus comes first: Android only lets a notification click focus or open a window
// straight away, and a window waking from the background can take over a second to answer, which used to spend that allowance.
// The running window is then told which chat to open; navigating it is the fallback, because some platforms (iOS, installed web
// apps) refuse to navigate an open window.
self.addEventListener('notificationclick', e => {
    e.notification.close();
    if (e.action === 'decline') { e.waitUntil(reportCall(e.notification.data.token, 'declined')); return; }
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
            try { (focused || client).postMessage({ type: 'ari-open-thread', thread, call: (e.notification.data && e.notification.data.token) || null }, [channel.port2]); } catch { clearTimeout(timer); resolve(false); }
        });
        if (!answered && 'navigate' in client) { try { await client.navigate(url); } catch { /* not allowed here */ } }
    })());
});
