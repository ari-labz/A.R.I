
function urlBase64ToUint8Array(base64: string): Uint8Array<ArrayBuffer> {
    const padding = "=".repeat((4 - (base64.length % 4)) % 4)
    const b64 = (base64 + padding).replace(/-/g, "+").replace(/_/g, "/")
    const raw = atob(b64)
    const out = new Uint8Array(new ArrayBuffer(raw.length))
    for (let i = 0; i < raw.length; i++) out[i] = raw.charCodeAt(i)
    return out
}

// Call before signing out, so the next user isn't sent this one's notifications.
export async function unregisterPush(): Promise<void> {
    try {
        if (!("serviceWorker" in navigator)) return
        const reg = await navigator.serviceWorker.getRegistration("/sw.js")
        const sub = await reg?.pushManager.getSubscription()
        if (!sub) return
        await fetch("/api/v1/push/subscriptions", {
            method: "DELETE",
            headers: { "Content-Type": "application/json", ...bearer() },
            body: JSON.stringify({ endpoint: sub.endpoint }),
        })
    } catch { /* best-effort */ }
}

// Requests sign in with the HttpOnly session cookie; no token is kept where scripts can read it.
function bearer(): Record<string, string> {
    return {}
}

// What someone would call this device out loud ("ring my phone"), so Ari can be asked for it by name.
function deviceName(): string {
    const ua = navigator.userAgent
    if (/iPhone/.test(ua)) return "iPhone"
    // An iPad says it is a Mac, but a Mac has no touch screen.
    if (/iPad/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1)) return "iPad"
    if (/Android/.test(ua)) return /Mobile/.test(ua) ? "Android phone" : "Android tablet"
    if (/Macintosh/.test(ua)) return "Mac"
    if (/Windows/.test(ua)) return "Windows PC"
    return "Linux PC"
}

// The server files each device under the user who registered it.
export async function initPush(): Promise<void> {
    if (!("serviceWorker" in navigator) || !("PushManager" in window) || !("Notification" in window)) return

    let reg: ServiceWorkerRegistration
    try {
        reg = await navigator.serviceWorker.register("/sw.js")
    } catch (e) {
        console.warn("[Push] service worker registration failed", e)
        return
    }

    // A denial is respected and never asked again.
    if (Notification.permission === "denied") return
    if (Notification.permission === "default") {
        const perm = await Notification.requestPermission().catch(() => "default" as NotificationPermission)
        if (perm !== "granted") return
    }

    try {
        const keyRes = await fetch("/api/v1/push/key")
        if (!keyRes.ok) return
        const { publicKey } = await keyRes.json()
        if (!publicKey) return

        const existing = await reg.pushManager.getSubscription()
        const sub = existing ?? await reg.pushManager.subscribe({
            userVisibleOnly: true,
            applicationServerKey: urlBase64ToUint8Array(publicKey),
        })

        await fetch("/api/v1/push/subscriptions", {
            method: "POST",
            headers: { "Content-Type": "application/json", ...bearer() },
            body: JSON.stringify({ ...sub.toJSON(), device: deviceName() }),
        })
    } catch (e) {
        console.warn("[Push] subscription failed", e)
    }
}
